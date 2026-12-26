using System.Collections.Concurrent;
using System.Reflection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>The agent's side of the protocol, version 2: the methods a client calls, over one person's conversations.</summary>
internal sealed class AcpAgent(PersonHarness harness, Connection client, string agent, string folder, CancellationToken stopping) : IMessages
{
    private const int Version = 2;

    private static readonly AcpJsonContext Json = AcpJsonContext.Default;

    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    // The folder the client opened each conversation in. The harness keeps none: any other stands in the program's own.
    private readonly ConcurrentDictionary<string, string> _folders = new();
    private bool _initialized;
    private bool _used;

    /// <summary>Gives the person's events to the sessions they are of, until the program ends.</summary>
    public async Task FollowAsync()
    {
        await foreach (var frame in harness.FollowPersonAsync(() => _ = FindRunningAsync(), stopping))
            if (frame switch
                {
                    TurnStartedEvent started => started.ConversationId,
                    InboxUpdatedEvent updated => updated.ConversationId,
                    _ => null,
                } is { } id && _sessions.TryGetValue(id, out var session))
                session.Take(frame);
    }

    // Events may be missed while the harness is not followed: the turns that run are asked for.
    private async Task FindRunningAsync()
    {
        if (_sessions.IsEmpty)
            return;
        try
        {
            foreach (var turn in await harness.RunningAsync(stopping))
                if (_sessions.TryGetValue(turn.ConversationId, out var session))
                    session.Found(turn);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
        }
    }

    public void Take(Envelope message, byte[] line)
    {
        try
        {
            if (message.Id.Kind == RequestIdKind.Absent)
                Notified(message.Method!, line);
            else if (message.Id.Kind == RequestIdKind.Null)
                throw new RpcException(ErrorCodes.InvalidRequest, "A request id is a string or an integer.");
            else
                Asked(message.Id, message.Method!, line);
        }
        catch (RpcException ex)
        {
            if (message.Id.Kind != RequestIdKind.Absent)
                client.Fail(message.Id, ex.Error);
        }
    }

    public static RpcError ErrorOf(HarnessException refused) => refused.Status == 0
        ? new RpcError(ErrorCodes.InternalError, "The assistant cannot be reached.")
        : new RpcError(
            refused.Error == HarnessErrors.BadRequest ? ErrorCodes.InvalidParams : ErrorCodes.InternalError,
            refused.Detail ?? $"The assistant refused: {refused.Error}.");

    private void Notified(string method, byte[] line)
    {
        if (!_initialized)
            return;

        switch (method)
        {
            case "session/cancel":
                if (_sessions.TryGetValue(Connection.Params(line, Json.IncomingSessionParams).SessionId ?? "", out var session))
                    _ = session.CancelAsync();
                break;

            case "$/cancel_request":
                var request = Connection.Params(line, Json.IncomingCancelRequestParams).RequestId;
                _ = _sessions.Values.Any(s => s.CancelRequest(request));
                break;
        }
    }

    private void Asked(RequestId id, string method, byte[] line)
    {
        if (method == "initialize")
        {
            Initialize(id, line);
            return;
        }

        if (!_initialized)
            throw new RpcException(ErrorCodes.InvalidRequest, "The connection is not initialized.");
        _used = true;

        switch (method)
        {
            case "session/new":
                var start = Setup(line);
                Run(id, () => NewAsync(id, start.Cwd!));
                break;

            case "session/resume":
                var resume = Setup(line);
                if (resume.ReplayFrom is { Type: not "start" })
                    throw RpcException.InvalidParams("replayFrom is start, or absent.");
                Run(id, () => ResumeAsync(id, resume.SessionId ?? "", resume.Cwd!, resume.ReplayFrom is not null));
                break;

            case "session/list":
                var list = Connection.Params(line, Json.IncomingListParams);
                if (!string.IsNullOrEmpty(list.Cursor))
                    throw RpcException.InvalidParams("The cursor is not one that was given.");
                var within = list.Cwd is null ? null : Folder(list.Cwd);
                Run(id, () => ListAsync(id, within));
                break;

            case "session/close":
                var closed = Connection.Params(line, Json.IncomingSessionParams).SessionId ?? "";
                Run(id, () => CloseAsync(id, closed));
                break;

            case "session/prompt":
                var prompt = Connection.Params(line, Json.IncomingPromptParams);
                if (!_sessions.TryGetValue(prompt.SessionId ?? "", out var session))
                    throw RpcException.UnknownSession(prompt.SessionId);
                if (prompt.IdempotencyKey is { Length: 0 or > 255 })
                    throw RpcException.InvalidParams("idempotencyKey holds 1 to 255 characters.");
                if (!session.Send(id, TextOf(prompt), prompt.IdempotencyKey))
                    throw RpcException.UnknownSession(prompt.SessionId);
                break;

            default:
                throw new RpcException(ErrorCodes.MethodNotFound, $"There is no method {method}.");
        }
    }

    private void Initialize(RequestId id, byte[] line)
    {
        if (_used)
            throw new RpcException(ErrorCodes.InvalidRequest, "The connection is in use and is not initialized again.");

        var asked = Connection.Params(line, Json.IncomingVersionParams).ProtocolVersion;
        if (asked is not (>= 0 and <= ushort.MaxValue))
            throw RpcException.InvalidParams("protocolVersion is a whole number from 0 to 65535.");
        if (asked < Version)
            throw new RpcException(
                ErrorCodes.UnsupportedVersion, "Unsupported protocol version", new ErrorData(Requested: asked, Supported: [Version]));
        // What a later version says of the client may have another shape.
        if (asked == Version && Connection.Params(line, Json.IncomingClientParams).Info is not { Name: not null, Version: not null })
            throw RpcException.InvalidParams("info names the client and its version.");

        _initialized = true;
        client.Answer(
            id,
            new InitializeResult(
                Version,
                new Implementation("tks-acp", agent, typeof(AcpAgent).Assembly.GetName().Version!.ToString(3)),
                new AgentCapabilities(new Empty())),
            Json.AnswerInitializeResult);
    }

    private async Task NewAsync(RequestId id, string cwd)
    {
        // The session is known before its first event can come.
        var opened = await harness.StartConversationAsync(stopping);
        _folders[opened.Id] = cwd;
        var session = _sessions[opened.Id] = new Session(harness, client, opened.Id, stopping);
        client.Answer(id, new NewSessionResult(opened.Id), Json.AnswerNewSessionResult);
        session.Start();
    }

    private async Task ResumeAsync(RequestId id, string sessionId, string cwd, bool replay)
    {
        var known = _sessions.TryGetValue(sessionId, out var session);
        session ??= new Session(harness, client, sessionId, stopping);
        _sessions[sessionId] = session;
        var found = false;
        try
        {
            found = await session.OpenAsync(replay, stopping);
        }
        finally
        {
            if (!found && !known)
                _sessions.TryRemove(sessionId, out _);
            else if (!found)
                session.Start();
        }

        if (!found)
            throw RpcException.UnknownSession(sessionId);
        _folders[sessionId] = cwd;
        client.Answer(id, new Empty(), Json.AnswerEmpty);
        session.Start();
    }

    // The session takes its events until its work has stopped, and no message from now on.
    private async Task CloseAsync(RequestId id, string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            await session.CloseAsync();
            _sessions.TryRemove(sessionId, out _);
        }

        client.Answer(id, new Empty(), Json.AnswerEmpty);
    }

    private async Task ListAsync(RequestId id, string? within)
    {
        var sessions = (await harness.ConversationsAsync(stopping))
            .OrderByDescending(c => c.LastActivityAt)
            .Select(c => new SessionInfo(c.Id, _folders.GetValueOrDefault(c.Id, folder), c.Title, c.LastActivityAt))
            .Where(s => within is null || s.Cwd == within);
        client.Answer(id, new ListResult([.. sessions]), Json.AnswerListResult);
    }

    private static SetupParams Setup(byte[] line)
    {
        var setup = Connection.Params(line, Json.IncomingSetupParams);
        if (setup.McpServers is { Count: > 0 })
            throw RpcException.InvalidParams("The assistant has the tools of its product, and takes no MCP servers.");
        if (setup.SystemPrompt is not null)
            throw RpcException.InvalidParams("The assistant has the system prompt of its product, and takes none.");
        return setup with { Cwd = Folder(setup.Cwd) };
    }

    private static string Folder(string? path) => Path.IsPathFullyQualified(path ?? "")
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!))
        : throw RpcException.InvalidParams("cwd is an absolute path.");

    // The model reads words: a link stands as its address.
    private static string TextOf(PromptParams prompt)
    {
        var parts = (prompt.Prompt ?? []).Select(block => block switch
        {
            TextBlock { Text: { } text } => text,
            LinkBlock { Name: { } name, Uri: { } uri } => $"[{name}]({uri})",
            _ => throw RpcException.InvalidParams("A part of the prompt holds nothing."),
        });
        var whole = string.Join("\n\n", parts);
        return string.IsNullOrWhiteSpace(whole) ? throw RpcException.InvalidParams("The prompt is empty.") : whole;
    }

    private async void Run(RequestId id, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (RpcException ex)
        {
            client.Fail(id, ex.Error);
        }
        catch (HarnessException ex)
        {
            Log.Write($"The harness refused: {ex.Message}");
            client.Fail(id, ErrorOf(ex));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
