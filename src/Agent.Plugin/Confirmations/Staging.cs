using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What an action a tool staged runs under when its person confirms it.</summary>
public class StagedRun
{
    private readonly Func<string, Task> _progress;

    internal StagedRun(
        PluginPerson person, PluginPerson stager, string conversationId, string handle, bool fromNotification,
        Func<string, Task> progress, CancellationToken cancellationToken, CardSerializer? cards = null)
    {
        Cards = cards;
        Person = person;
        Stager = stager;
        ConversationId = conversationId;
        Handle = handle;
        FromNotification = fromNotification;
        _progress = progress;
        CancellationToken = cancellationToken;
    }

    /// <summary>A run that is another's, which <see cref="StagedRun{TPrincipal}"/> extends with the typed principal.</summary>
    private protected StagedRun(StagedRun from)
        : this(from.Person, from.Stager, from.ConversationId, from.Handle, from.FromNotification, from._progress, from.CancellationToken, from.Cards)
    {
    }

    /// <summary>The cards the plugin registered, which a change's payload is read back through.</summary>
    internal CardSerializer? Cards { get; }

    /// <summary>
    /// A run for a plugin's own tests: what a tool's <see cref="IChangeTool.WriteAsync"/> or
    /// <see cref="IChangeTool.ReverseAsync"/> receives when <paramref name="person"/> decides, so a test can
    /// write an edit or reverse a change from its stored payload alone, as a plugin that restarted does.
    /// Progress reports go to <paramref name="onProgress"/>, and are dropped when it is absent.
    /// </summary>
    public static StagedRun ForTesting(
        PluginPerson person, string conversationId = "test-conversation", string handle = "test-handle",
        Func<string, Task>? onProgress = null, CancellationToken cancellationToken = default, CardSerializer? cards = null) =>
        new(person, person, conversationId, handle, fromNotification: false,
            text => onProgress?.Invoke(text) ?? Task.CompletedTask, cancellationToken, cards);

    /// <summary>
    /// The person who confirmed, as the plugin resolved them at that moment, so a grant removed since
    /// the action was staged is gone here. When <see cref="FromNotification"/> is set no session was
    /// presented and this is the person as they were when the action was staged.
    /// </summary>
    public PluginPerson Person { get; }

    /// <summary>The plugin's own object for the confirming person (<see cref="PluginPerson.Principal"/>).</summary>
    public object? Principal => Person.Principal;

    /// <summary>The person who was talking to the assistant when the action was staged; the confirming person is always the same one.</summary>
    public PluginPerson Stager { get; }

    /// <summary>The plugin's id for the conversation the action was staged in.</summary>
    public string ConversationId { get; }

    /// <summary>The handle the action was proposed under.</summary>
    public string Handle { get; }

    /// <summary>Whether the person confirmed from a push notification's button, which presents no session.</summary>
    public bool FromNotification { get; }

    /// <summary>
    /// Cancelled when the plugin is shutting down. A person who leaves the page does not cancel it: an
    /// action confirmed runs to its end.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The principal as a <typeparamref name="T"/>; null when the plugin attached none or another type.</summary>
    public T? PrincipalAs<T>() where T : class => Person.Principal as T;

    /// <summary>Reports a step of the action to the person watching it run.</summary>
    public Task ReportProgressAsync(string text) => _progress(text);
}

/// <summary>
/// A <see cref="StagedRun"/> whose confirming person is known to be a <typeparamref name="TPrincipal"/>:
/// the run of a tool deriving from <see cref="AssistantTool{TArgs, TPrincipal}"/>. A person the plugin
/// could not resolve to one never reaches the action; it ends as <see cref="StagedResult.SignedOut"/>.
/// </summary>
public sealed class StagedRun<TPrincipal> : StagedRun where TPrincipal : class
{
    internal StagedRun(StagedRun run, TPrincipal principal) : base(run) => Principal = principal;

    /// <summary>The plugin's principal for the confirming person.</summary>
    public new TPrincipal Principal { get; }
}

/// <summary>What running a staged action came to.</summary>
public sealed record StagedResult
{
    /// <summary>What the person is told, and what the conversation records.</summary>
    public string Text { get; init; } = "";

    /// <summary>
    /// Whether the action may be presented as having succeeded: what it was meant to bring about was
    /// observed, or it reported success and has nothing further to observe.
    /// </summary>
    public bool Success { get; init; } = true;

    /// <summary>A structured result for the person's surface to draw; opaque JSON.</summary>
    public JsonElement? Card { get; init; }

    /// <summary>The action did what it was asked to.</summary>
    public static StagedResult Ok(string text, JsonElement? card = null) => new() { Text = text, Card = card };

    /// <summary>The action did not do what it was asked to; <paramref name="text"/> says what went wrong.</summary>
    public static StagedResult Fail(string text) => new() { Text = text, Success = false };

    /// <summary>What a confirmed, kept or undone action ends as when nobody is signed in to run it as.</summary>
    public static StagedResult SignedOut() => Fail("Nobody is signed in, so nothing was changed.");
}
