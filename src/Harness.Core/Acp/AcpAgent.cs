using System.Collections.Concurrent;
using System.Reflection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Acp;

/// <summary>The agent's side of the protocol, version 2: the methods a client calls, over one person's conversations.</summary>
/// <param name="harness">The harness, as the person.</param>
/// <param name="client">The client.</param>
/// <param name="agent">The product's agent.</param>
/// <param name="folder">Where a conversation is listed that the client opened in no folder.</param>
/// <param name="host">The program or library the harness runs in, which the client is told of.</param>
internal sealed class AcpAgent(IPersonHarness harness, Connection client, string agent, string folder, AssemblyName host) : Agent(harness, client)
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    // The folder the client opened each conversation in. The harness keeps none: any other stands in the one it was given.
    private readonly ConcurrentDictionary<string, string> _folders = new();
    // The sub-agents of the open sessions, each a session of its own that only its parent opens and closes.
    private readonly ConcurrentDictionary<string, Session> _children = new();
    private readonly Lock _announcing = new();
    private bool _forms;
    private bool _used;

    /// <summary>Gives the person's events to the sessions they are of, until the connection ends.</summary>
    public override async Task FollowAsync()
    {
        await foreach (var happened in Person.FollowPersonAsync(Stopping))
            if (happened is SubagentsUpdatedEvent { ConversationId: var of } family)
            {
                if (Find(of) is { } parent)
                    ShowChildren(parent, family.Subagents);
            }
            else if (happened switch
                {
                    TurnStartedEvent started => started.ConversationId,
                    InboxUpdatedEvent updated => updated.ConversationId,
                    SwitchesChanged switched => switched.ConversationId,
                    RulesChanged ruled => ruled.ConversationId,
                    ShellUpdatedEvent commands => commands.ConversationId,
                    MonitorsUpdatedEvent monitors => monitors.ConversationId,
                    ConversationUpdatedEvent changed => changed.ConversationId,
                    ImageReadyEvent drawn => drawn.ConversationId,
                    _ => null,
                } is { } id && Find(id) is { } session)
                session.Take(happened);
    }

    private async Task FindRunningAsync()
    {
        try
        {
            foreach (var turn in await Person.RunningAsync(Stopping))
                Find(turn.ConversationId)?.Found(turn);
        }
        catch (Exception ex) when (ex is RefusedException or OperationCanceledException)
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

    private Session NewSession(string id) => new(Person, Client, id, Stopping, _forms)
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
                    _children[info.Id] = child = new Session(Person, Client, info.Id, Stopping, parent: parent);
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
            await child.Work.OpenAsync(Stopping);
        }
        catch (Exception ex) when (ex is RefusedException or OperationCanceledException)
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

    /// <summary>A refusal as a client that is no surface of ours is told it.</summary>
    public static RpcError Told(HarnessError refusal) => new(
        refusal.Error is HarnessErrors.BadRequest or HarnessErrors.AttachmentRefused ? ErrorCodes.InvalidParams : ErrorCodes.InternalError,
        refusal.Message ?? $"The assistant refused: {refusal.Error}.");

    protected override RpcError ErrorOf(HarnessError refusal) => Told(refusal);

    protected override Exception Unknown(string? conversationId) => RpcException.UnknownSession(conversationId);

    protected override void Notified(string method, byte[] line)
    {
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

    protected override void Asked(RequestId id, string method, byte[] line)
    {
        _used = true;

        switch (method)
        {
            case "session/new":
                var start = Setup(line);
                Run(id, () => NewAsync(id, start.Cwd!, Chosen(start)));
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
                Run(id, async () =>
                {
                    await EndAsync(deleted);
                    await DeleteAsync(id, deleted);
                    _folders.TryRemove(deleted, out _);
                });
                break;

            case "session/set_config_option":
                var set = Connection.Params(line, Json.IncomingSetConfigParams);
                var configured = Opened(set.SessionId);
                Run(id, async () => Client.Answer(
                    id, new ConfigResult(await configured.ChangeAsync(set, Stopping) ?? throw Settings.Refused(set)), Json.AnswerConfigResult));
                break;

            case "session/set_title":
                var named = Connection.Params(line, Json.IncomingTitleParams);
                if (_children.ContainsKey(named.SessionId ?? ""))
                    throw NotOpen(named.SessionId);
                Run(id, () => NameAsync(id, named));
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

    protected override void Initialize(RequestId id, byte[] line)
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

        Initialized = true;
        Client.Answer(
            id,
            new InitializeResult(
                Version,
                new Implementation(host.Name, agent, host.Version?.ToString(3)),
                new AgentCapabilities(new SessionCapabilities(new PromptCapabilities(new Empty(), new Empty()), new Empty(), new Empty(), new Empty()))),
            Json.AnswerInitializeResult);
    }

    private async Task OptionsAsync(RequestId id, string? sessionId)
    {
        if (sessionId is not null && (await Person.ConversationsAsync(Stopping)).All(c => c.Id != sessionId))
            throw RpcException.UnknownSession(sessionId);
        // A conversation that is not there has the settings one begins with.
        var session = new Session(Person, Client, sessionId ?? Guid.NewGuid().ToString("N"), Stopping);
        Client.Answer(id, new OptionsResult(await session.SettingsAsync(Stopping), Offered), Json.AnswerOptionsResult);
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
            options = await session.SetAsync(setting, Stopping) ?? options;

        return options;
    }

    private async Task NewAsync(RequestId id, string cwd, IReadOnlyList<SetConfigParams> settings)
    {
        // The session is known before its first event can come.
        var opened = await Person.StartConversationAsync(Stopping);
        _folders[opened.Id] = cwd;
        var session = _sessions[opened.Id] = NewSession(opened.Id);
        await session.Work.OpenAsync(Stopping);
        var options = await session.SettingsAsync(Stopping);
        options = await ApplyAsync(session, settings) ?? options;
        var commands = Offered;
        Client.Answer(id, new NewSessionResult(opened.Id, options), Json.AnswerNewSessionResult);
        session.Offer(commands);
        session.Start();
    }

    private async Task ResumeAsync(RequestId id, string sessionId, string cwd, bool replay, IReadOnlyList<SetConfigParams> settings)
    {
        if (settings.Count > 0)
        {
            // Before the history is shown, and in no conversation that is not there.
            if ((await Person.ConversationsAsync(Stopping)).All(c => c.Id != sessionId))
                throw RpcException.UnknownSession(sessionId);
            var before = new Session(Person, Client, sessionId, Stopping);
            await before.SettingsAsync(Stopping);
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
            found = await session.OpenAsync(replay, Stopping);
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
        ShowChildren(session, await Person.SubagentsAsync(sessionId, Stopping));
        _folders[sessionId] = cwd;
        var (options, commands) = (await session.SettingsAsync(Stopping), Offered);
        Client.Answer(id, new ConfigResult(options), Json.AnswerConfigResult);
        session.Offer(commands);
        session.Start();
    }

    // The harness's commands that act in a conversation. The others are the client's own, or a setting.
    private static readonly string[] Commands = ["compact", "memory"];

    private static string? CommandOf(string text) => text.StartsWith('/') ? Commands.FirstOrDefault(c => c == text[1..].Trim()) : null;

    private IReadOnlyList<AvailableCommand> Offered =>
        [.. Person.Commands.Where(c => Commands.Contains(c.Name)).Select(c => new AvailableCommand(c.Name, c.Description))];

    // The session takes its events until its work has stopped, and no message from now on.
    private async Task CloseAsync(RequestId id, string sessionId)
    {
        await EndAsync(sessionId);
        Client.Answer(id, new Empty(), Json.AnswerEmpty);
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

    private async Task StopAsync(RequestId id, Task stopped)
    {
        await stopped;
        Client.Answer(id, new Empty(), Json.AnswerEmpty);
    }

    private async Task ListAsync(RequestId id, string? within)
    {
        var sessions = (await Person.ConversationsAsync(Stopping))
            .OrderByDescending(c => c.LastActivityAt)
            .Select(c => new SessionInfo(c.Id, _folders.GetValueOrDefault(c.Id, folder), c.Title, c.LastActivityAt))
            .Where(s => within is null || s.Cwd == within);
        Client.Answer(id, new ListResult([.. sessions]), Json.AnswerListResult);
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
                case LinkBlock { Name: { } name, Uri: { } uri }: parts.Add($"[{name}]({uri})"); break;
                case ImageBlock { MimeType: not null } image: files.Add(PromptFile.Of(image)); break;
                case ResourceBlock { Resource: { } file }: files.Add(PromptFile.Of(file)); break;
                default: throw RpcException.InvalidParams("A part of the prompt holds nothing.");
            }

        var whole = string.Join("\n\n", parts);
        return string.IsNullOrWhiteSpace(whole) && files.Count == 0 ? throw RpcException.InvalidParams("The prompt is empty.") : (whole, files);
    }
}
