using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Commands;

namespace TheKrystalShip.Agent.Service.Commands;

/// <summary>One run of one command, with everything the route has already settled.</summary>
/// <param name="Command">The command, as the catalog declares it.</param>
/// <param name="Caller">Who is running it.</param>
/// <param name="Held">The actions the caller holds, evaluated for this request.</param>
/// <param name="Conversation">The conversation it acts on, resolved exactly as a turn resolves it.</param>
/// <param name="Requested">A switch's requested state: true or false, or null to toggle.</param>
/// <param name="Origin">The event stream the asking surface named itself with, if any.</param>
/// <param name="Http">The request, for its services.</param>
public sealed record CommandInvocation(
    ChatCommand Command,
    AssistantCaller Caller,
    Func<string, bool> Held,
    AssistantConversation Conversation,
    bool? Requested,
    string? Origin,
    HttpContext Http);

/// <summary>What a command does when it runs.</summary>
public delegate Task<IResult> AssistantCommandHandler(CommandInvocation invocation, CancellationToken ct);

/// <summary>
/// A deployment's commands: the catalog it offers, and the body behind each one.
/// </summary>
/// <remarks>
/// The assistant runs every command it lists — nothing in the catalog is a client-side convention the
/// assistant is unaware of, which is what lets a surface treat <c>GET /commands</c> as authoritative
/// rather than advisory. A listed command with no body is a fault in the host's composition, and the
/// command route says so rather than claiming the command does not exist.
/// </remarks>
public sealed class AssistantCommands
{
    private readonly IReadOnlyDictionary<string, AssistantCommandHandler> _handlers;

    public AssistantCommands(ChatCommandCatalog catalog, IReadOnlyDictionary<string, AssistantCommandHandler> handlers)
    {
        Catalog = catalog;
        _handlers = new Dictionary<string, AssistantCommandHandler>(handlers, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The commands this deployment offers.</summary>
    public ChatCommandCatalog Catalog { get; }

    /// <summary>The body behind <paramref name="command"/>, or null when the host gave it none.</summary>
    public AssistantCommandHandler? HandlerFor(ChatCommand command) =>
        _handlers.GetValueOrDefault(command.Name);
}

/// <summary>Composes the bodies behind a deployment's commands.</summary>
public sealed class AssistantCommandsBuilder
{
    internal Dictionary<string, AssistantCommandHandler> Handlers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The library's bodies for <see cref="BaselineCommands"/>. <paramref name="clearSharedAction"/> is the
    /// host's action for clearing a conversation several people share, which <c>/new</c> needs there on
    /// top of the command's own.
    /// </summary>
    public AssistantCommandsBuilder AddBaseline(string clearSharedAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clearSharedAction);
        Handlers[BaselineCommands.Help] = BaselineCommandHandlers.Help;
        Handlers[BaselineCommands.Tools] = BaselineCommandHandlers.Tools;
        Handlers[BaselineCommands.Compact] = BaselineCommandHandlers.Compact;
        Handlers[BaselineCommands.New] = (invocation, ct) =>
            BaselineCommandHandlers.New(invocation, clearSharedAction, ct);
        Handlers[BaselineCommands.Memory] = BaselineCommandHandlers.Memory;
        Handlers[BaselineCommands.Think] = BaselineCommandHandlers.Think;
        return this;
    }

    /// <summary>The body behind the host's own command <paramref name="name"/>, or one replacing a baseline body.</summary>
    public AssistantCommandsBuilder Handle(string name, AssistantCommandHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        Handlers[name] = handler;
        return this;
    }
}

/// <summary>
/// The tools a caller is offered, as the host's own offer decides it — what <c>GET /tools</c> lists and
/// <c>/tools</c> answers.
/// </summary>
public interface IAssistantToolOffer
{
    /// <summary>The tools a turn for <paramref name="caller"/> would be offered.</summary>
    Task<IReadOnlyList<ToolDto>> OfferedAsync(AssistantCaller caller, CancellationToken ct);
}

/// <summary>
/// How the host tells a caller's other open surfaces that a command changed a conversation, and how it
/// names a conversation it lists.
/// </summary>
/// <remarks>
/// Optional. A host with no event stream registers nothing, and a surface re-reads what it needs.
/// </remarks>
public interface IAssistantConversationEvents
{
    /// <summary>
    /// <paramref name="conversation"/> was started by <c>/new</c>. Returns the row the host's
    /// conversation listing states it as, which the command hands back, or null.
    /// </summary>
    Task<object?> StartedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct);

    /// <summary>The transcript of <paramref name="conversation"/> changed, as compaction changes it.</summary>
    void Changed(AssistantCaller caller, AssistantConversation conversation, string? origin);

    /// <summary>The switches standing on <paramref name="conversation"/> changed.</summary>
    Task SwitchesChangedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct);
}

/// <summary>A host with no event stream: nothing is announced, and a started conversation has no row.</summary>
internal sealed class NoConversationEvents : IAssistantConversationEvents
{
    public Task<object?> StartedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct) =>
        Task.FromResult<object?>(null);

    public void Changed(AssistantCaller caller, AssistantConversation conversation, string? origin) { }

    public Task SwitchesChangedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct) =>
        Task.CompletedTask;
}
