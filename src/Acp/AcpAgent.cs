using System.Collections.Concurrent;
using System.Reflection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>The agent's side of the protocol, version 2: the methods a client calls, over one person's conversations.</summary>
internal sealed class AcpAgent(PersonHarness harness, Connection client, string agent, string folder, CancellationToken stopping) : IMessages
{
    private const int Version = 2;

    private static readonly AssemblyName Program = typeof(AcpAgent).Assembly.GetName();

    private static readonly AcpJsonContext Json = AcpJsonContext.Default;

    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    // The folder the client opened each conversation in. The harness keeps none: any other stands in the program's own.
    private readonly ConcurrentDictionary<string, string> _folders = new();
    private IReadOnlyList<AvailableCommand>? _commands;
    // The sub-agents of the open sessions, each a session of its own that only its parent opens and closes.
    private readonly ConcurrentDictionary<string, Session> _children = new();
    private readonly Lock _announcing = new();
    private bool _forms;
    private bool _files;
    private bool _initialized;
    private bool _used;

    /// <summary>Gives the person's events to the sessions they are of, until the program ends.</summary>
    public async Task FollowAsync()
    {
        await foreach (var frame in harness.FollowPersonAsync(() => _ = FindRunningAsync(), stopping))
            if (frame is SubagentsUpdatedEvent { ConversationId: var of } family)
            {
                if (Find(of) is { } parent)
                    ShowChildren(parent, family.Subagents);
            }
            else if (frame switch
                {
                    TurnStartedEvent started => started.ConversationId,
                    InboxUpdatedEvent updated => updated.ConversationId,
                    ConversationSwitchesEvent switched => switched.ConversationId,
                    ConversationRulesEvent ruled => ruled.ConversationId,
                    ShellUpdatedEvent commands => commands.ConversationId,
                    MonitorsUpdatedEvent monitors => monitors.ConversationId,
                    ConversationUpdatedEvent changed => changed.ConversationId,
                    ImageReadyFrame drawn => drawn.ConversationId,
                    _ => null,
                } is { } id && Find(id) is { } session)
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
                Find(turn.ConversationId)?.Found(turn);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
        }
    }

    private Session? Find(string? id) =>
        _sessions.TryGetValue(id ?? "", out var session) || _children.TryGetValue(id ?? "", out session) ? session : null;

    // The session a request is of, which only one that was opened takes.
    private Session Opened(string? id) =>
        _sessions.TryGetValue(id ?? "", out var session) ? session : throw NotOpen(id);

    private RpcException NotOpen(string? id) => _children.ContainsKey(id ?? "")
        ? RpcException.InvalidParams("The session is a sub-agent's. Its parent's assistant gives it its work.")
        : RpcException.UnknownSession(id);

    private Session NewSession(string id) => new(harness, client, id, stopping, _forms, _files)
    {
        ChildStarted = child =>
        {
            if (Find(child.ParentId) is { } parent)
                ShowChildren(parent, [child]);
        },
    };

    // ---- sub-agents ---------------------------------------------------------------------------

    private void ShowChildren(Session parent, IReadOnlyList<SubagentInfo> infos)
    {
        lock (_announcing)
            foreach (var info in infos)
            {
                if (!_children.TryGetValue(info.Id, out var child))
                {
                    parent.Announce(info);
                    _children[info.Id] = child = new Session(harness, client, info.Id, stopping, files: _files, parent: parent);
                    child.Start();
                    _ = BeginAsync(child);
                }

                if (info.State is not (SubagentStates.Working or SubagentStates.Waiting))
                    child.Settle(info);
            }
    }

    // Its turn may have begun before it was known here.
    private async Task BeginAsync(Session child)
    {
        try
        {
            await child.Work.OpenAsync(stopping);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
        }

        await FindRunningAsync();
    }

    private List<Session> TakeChildren(string parentId)
    {
        lock (_announcing)
        {
            var children = _children.Values.Where(c => c.Parent!.Id == parentId).ToList();
            foreach (var child in children)
                _children.TryRemove(child.Id, out _);
            return children;
        }
    }

    // ---- messages -----------------------------------------------------------------------------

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
            refused.Error is HarnessErrors.BadRequest or HarnessErrors.AttachmentRefused ? ErrorCodes.InvalidParams : ErrorCodes.InternalError,
            refused.Detail ?? $"The assistant refused: {refused.Error}.");

    private void Notified(string method, byte[] line)
    {
        if (!_initialized)
            return;

        switch (method)
        {
            case "session/cancel":
                _ = Find(Connection.Params(line, Json.IncomingSessionParams).SessionId)?.CancelAsync();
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
                Run(id, () => NewAsync(id, start.Meta?.SessionId, start.Cwd!, Chosen(start)));
                break;

            case "session/options":
                var before = Setup(line).SessionId;
                Run(id, () => OptionsAsync(id, before));
                break;

            case "session/resume":
                var resume = Setup(line);
                if (resume.ReplayFrom is { Type: not "start" })
                    throw RpcException.InvalidParams("replayFrom is start, or absent.");
                Run(id, () => ResumeAsync(id, resume.SessionId ?? "", resume.Cwd!, resume.ReplayFrom is not null, Chosen(resume)));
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
                var session = Opened(prompt.SessionId);
                if (prompt.IdempotencyKey is { Length: 0 or > 255 })
                    throw RpcException.InvalidParams("idempotencyKey holds 1 to 255 characters.");
                var (text, files) = MessageOf(prompt);
                if (!(files.Count == 0 && CommandOf(text) is { } command
                        ? session.Run(id, command)
                        : session.Send(id, text, files, prompt.IdempotencyKey)))
                    throw RpcException.UnknownSession(prompt.SessionId);
                break;

            case "session/delete":
                var deleted = Connection.Params(line, Json.IncomingSessionParams).SessionId ?? "";
                Run(id, () => DeleteAsync(id, deleted));
                break;

            case "session/set_config_option":
                var set = Connection.Params(line, Json.IncomingSetConfigParams);
                var configured = Opened(set.SessionId);
                if (set is not { ConfigId: { } config, Value.On: { } value })
                    throw RpcException.InvalidParams("A setting is named by configId and is true or false.");
                Run(id, async () => client.Answer(
                    id,
                    new ConfigResult(await configured.ChangeAsync(config, value, stopping) ?? throw RpcException.InvalidParams($"There is no setting {config}.")),
                    Json.AnswerConfigResult));
                break;

            case "session/set_title":
                var named = Connection.Params(line, Json.IncomingTitleParams);
                Run(id, () => NameAsync(id, named.SessionId ?? "", named.Title?.Trim() ?? ""));
                break;

            case "terminal/cancel":
                var terminal = Connection.Params(line, Json.IncomingCancelItemParams);
                var runs = Find(terminal.SessionId) ?? throw RpcException.UnknownSession(terminal.SessionId);
                Run(id, () => StopAsync(id, runs.Work.StopCommandAsync(terminal.TerminalId)));
                break;

            case "tool_call/cancel":
                var call = Connection.Params(line, Json.IncomingCancelItemParams);
                var watches = Find(call.SessionId) ?? throw RpcException.UnknownSession(call.SessionId);
                Run(id, () => StopAsync(id, watches.Work.StopWatchAsync(call.ToolCallId)));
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
        var about = asked == Version ? Connection.Params(line, Json.IncomingClientParams) : null;
        if (about is { Info: not { Name: not null, Version: not null } })
            throw RpcException.InvalidParams("info names the client and its version.");
        _forms = about?.Capabilities?.Elicitation?.Form is not null;
        _files = about?.Meta?.Files == true;

        _initialized = true;
        client.Answer(
            id,
            new InitializeResult(
                Version,
                new Implementation(Program.Name!, agent, Program.Version!.ToString(3)),
                new AgentCapabilities(new SessionCapabilities(new PromptCapabilities(new Empty(), new Empty()), new Empty(), new Empty(), new Empty()))),
            Json.AnswerInitializeResult);
    }

    private async Task OptionsAsync(RequestId id, string? sessionId)
    {
        if (sessionId is not null && (await harness.ConversationsAsync(stopping)).All(c => c.Id != sessionId))
            throw RpcException.UnknownSession(sessionId);
        // A conversation that is not there has the settings one begins with.
        var session = new Session(harness, client, sessionId ?? Guid.NewGuid().ToString("N"), stopping);
        client.Answer(id, new OptionsResult(await session.SettingsAsync(stopping), await CommandsAsync()), Json.AnswerOptionsResult);
    }

    private static IReadOnlyList<SetConfigParams> Chosen(SetupParams setup)
    {
        var settings = setup.ConfigOptions ?? [];
        if (settings.Any(s => s is not ({ ConfigId: not null, Type: "boolean", Value.On: not null } or { ConfigId: not null, Type: "id", Value.Choice: not null })))
            throw RpcException.InvalidParams("An entry of configOptions has a configId, the type boolean or id, and a value of that type.");
        return settings.DistinctBy(s => s.ConfigId).Count() == settings.Count
            ? settings
            : throw RpcException.InvalidParams("configOptions names a setting twice.");
    }

    // What this agent has no such setting for is passed over, as the protocol says.
    private async Task<IReadOnlyList<ConfigOption>?> ApplyAsync(Session session, IReadOnlyList<SetConfigParams> settings)
    {
        IReadOnlyList<ConfigOption>? options = null;
        foreach (var setting in settings)
        {
            if (setting is { ConfigId: { } config, Value.On: { } value })
                options = await session.SetAsync(config, value, stopping) ?? options;
        }

        return options;
    }

    private async Task NewAsync(RequestId id, string? named, string cwd, IReadOnlyList<SetConfigParams> settings)
    {
        if (Find(named) is not null)
            throw RpcException.InvalidParams("A session of that id is open.");
        // The session is known before its first event can come.
        var opened = await harness.StartConversationAsync(named, stopping);
        _folders[opened.Id] = cwd;
        var session = _sessions[opened.Id] = NewSession(opened.Id);
        await session.Work.OpenAsync(stopping);
        var options = await session.SettingsAsync(stopping);
        options = await ApplyAsync(session, settings) ?? options;
        var commands = await CommandsAsync();
        client.Answer(id, new NewSessionResult(opened.Id, options), Json.AnswerNewSessionResult);
        session.Offer(commands);
        session.Start();
    }

    private async Task ResumeAsync(RequestId id, string sessionId, string cwd, bool replay, IReadOnlyList<SetConfigParams> settings)
    {
        if (settings.Count > 0)
        {
            // Before the history is shown, and in no conversation that is not there.
            if ((await harness.ConversationsAsync(stopping)).All(c => c.Id != sessionId))
                throw RpcException.UnknownSession(sessionId);
            var before = new Session(harness, client, sessionId, stopping);
            await before.SettingsAsync(stopping);
            await ApplyAsync(before, settings);
        }

        if (_children.ContainsKey(sessionId))
            throw NotOpen(sessionId);
        var known = _sessions.TryGetValue(sessionId, out var session);
        foreach (var child in TakeChildren(sessionId))
            await child.DetachAsync();
        session ??= NewSession(sessionId);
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
        ShowChildren(session, await harness.SubagentsAsync(sessionId, stopping));
        _folders[sessionId] = cwd;
        var (options, commands) = (await session.SettingsAsync(stopping), await CommandsAsync());
        client.Answer(id, new ConfigResult(options), Json.AnswerConfigResult);
        session.Offer(commands);
        session.Start();
    }

    // The harness's commands that act in a conversation. The others are the client's own, or a setting.
    private static readonly string[] Commands = ["compact", "memory"];

    private static string? CommandOf(string text) => text.StartsWith('/') ? Commands.FirstOrDefault(c => c == text[1..].Trim()) : null;

    private async Task<IReadOnlyList<AvailableCommand>> CommandsAsync() =>
        _commands ??= [.. (await harness.CommandsAsync(stopping)).Where(c => Commands.Contains(c.Name)).Select(c => new AvailableCommand(c.Name, c.Description))];

    private async Task DeleteAsync(RequestId id, string sessionId)
    {
        await EndAsync(sessionId);
        await harness.DeleteConversationAsync(sessionId, stopping);
        _folders.TryRemove(sessionId, out _);
        client.Answer(id, new Empty(), Json.AnswerEmpty);
    }

    // The session takes its events until its work has stopped, and no message from now on.
    private async Task CloseAsync(RequestId id, string sessionId)
    {
        await EndAsync(sessionId);
        client.Answer(id, new Empty(), Json.AnswerEmpty);
    }

    // Its assistant stops, and those it gave work to. Its commands and watches are the conversation's, and go on.
    private async Task EndAsync(string sessionId)
    {
        if (_children.ContainsKey(sessionId))
            throw NotOpen(sessionId);
        if (!_sessions.TryGetValue(sessionId, out var session))
            return;
        await Task.WhenAll([session.CloseAsync(), .. TakeChildren(sessionId).Select(c => c.CloseAsync())]);
        _sessions.TryRemove(sessionId, out _);
    }

    private async Task NameAsync(RequestId id, string sessionId, string title)
    {
        if (_children.ContainsKey(sessionId))
            throw NotOpen(sessionId);
        if (title.Length == 0)
            throw RpcException.InvalidParams("A title holds something.");
        if (!await harness.NameConversationAsync(sessionId, title, stopping))
            throw RpcException.UnknownSession(sessionId);
        // The name as it is kept, which may be shorter than the one asked for.
        var kept = (await harness.ConversationsAsync(stopping)).FirstOrDefault(c => c.Id == sessionId)?.Title;
        client.Answer(id, new TitleResult(kept is { Length: > 0 } ? kept : title), Json.AnswerTitleResult);
    }

    private async Task StopAsync(RequestId id, Task stopped)
    {
        await stopped;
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

    // A message as its words and its files. The model reads words: a link stands as its address.
    private static (string Text, IReadOnlyList<PromptFile> Files) MessageOf(PromptParams prompt)
    {
        var parts = new List<string>();
        var files = new List<PromptFile>();
        foreach (var block in prompt.Prompt ?? [])
            switch (block)
            {
                case TextBlock { Text: { } text }: parts.Add(text); break;
                case LinkBlock { Name: not null, Uri: not null } link when PromptFile.Of(link) is { } kept: files.Add(kept); break;
                case LinkBlock { Name: { } name, Uri: { } uri }: parts.Add($"[{name}]({uri})"); break;
                case ImageBlock { MimeType: not null } image: files.Add(PromptFile.Of(image)); break;
                case ResourceBlock { Resource: { } file }: files.Add(PromptFile.Of(file)); break;
                default: throw RpcException.InvalidParams("A part of the prompt holds nothing.");
            }

        var whole = string.Join("\n\n", parts);
        return string.IsNullOrWhiteSpace(whole) && files.Count == 0 ? throw RpcException.InvalidParams("The prompt is empty.") : (whole, files);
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
