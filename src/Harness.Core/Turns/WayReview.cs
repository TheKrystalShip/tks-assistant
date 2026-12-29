using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The way review: after a turn that took many calls to do what the person asked, whoever answered it is asked in the background for the
/// shortest way there, which is saved as a line of the person's memory. The next time the same is asked the line stands before the model.
/// </summary>
/// <remarks>
/// <para>
/// Only an agent that says from how many calls on (<see cref="PluginProfile.LearnsAfter"/>) is reviewed so. It is asked of the
/// <see cref="ITurnRunner"/>, so another company's agent is asked as the local model is, on the turn's own prompt and tools. Nothing of
/// it is written to the conversation (<see cref="AgentTurn.Ephemeral"/>).
/// </para>
/// <para>
/// <b>Only <c>remember</c> and <c>forget</c> run,</b> and a line is saved only when the turn bears it out (<see cref="WayLine"/>).
/// </para>
/// <para>
/// <b>The person goes first:</b> a turn of the same conversation stops the review before it asks anything (<see cref="StopAsync"/>), since
/// another company's agent holds a conversation in one session.
/// </para>
/// </remarks>
internal sealed class WayReview(
    ITurnRunner runner,
    IConversationStore store,
    IMemoryStore memories,
    IMemoryFinder finder,
    ProfileRegistry profiles,
    IOptions<MemoryOptions> memoryOptions,
    TimeProvider clock,
    ILogger<WayReview> logger) : IDisposable
{
    /// <summary>The most requests a review makes to the model: a line that is refused may be put right.</summary>
    public const int MaxModelCalls = 5;

    private static readonly MemoryToolNames Names = new(BaseTools.Remember, BaseTools.Forget);

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Conversation), (CancellationTokenSource Stop, Task Run)> _running = [];
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// Starts the review of the turn that ended, if its agent wants one and it took that many calls. It is registered before this returns. The answer
    /// completes when it ends, at once when none started: a line it saves changes what the next request begins with.
    /// </summary>
    /// <param name="basis">What the turn asked with; the review asks with the same prompt and tools.</param>
    public Task Start(HarnessTurn turn, AgentTurn basis)
    {
        if (profiles.LearnsAfter(turn.Plugin) is not { } least || !turn.Attended || turn.Source is not null || turn.Outcome != TurnEndOutcomes.Ok || !runner.Ready)
            return Task.CompletedTask;

        var key = (turn.Plugin, turn.ConversationKey);
        lock (_gate)
        {
            if (_running.ContainsKey(key) || _shutdown.IsCancellationRequested)
                return Task.CompletedTask;
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var token = stop.Token;
            var run = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(turn, basis, least, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The way of a turn of {Plugin} was not asked for", turn.Plugin);
                }
                finally
                {
                    lock (_gate)
                        _running.Remove(key);
                    stop.Dispose();
                }
            });
            _running[key] = (stop, run);
            return run;
        }
    }

    /// <summary>Stops the reviews of the plugin's conversations whose key <paramref name="which"/> takes, and completes once they have.</summary>
    public Task StopAsync(string plugin, Func<string, bool> which)
    {
        List<Task> stopping = [];
        lock (_gate)
            foreach (var (key, review) in _running)
                if (key.Plugin == plugin && which(key.Conversation))
                {
                    review.Stop.Cancel();
                    stopping.Add(review.Run);
                }
        return Task.WhenAll(stopping);
    }

    /// <summary>Completes when no review is running.</summary>
    public Task IdleAsync()
    {
        lock (_gate)
            return Task.WhenAll(_running.Values.Select(r => r.Run));
    }

    private async Task RunAsync(HarnessTurn turn, AgentTurn basis, int least, CancellationToken token)
    {
        if (await store.FindSubagentAsync(turn.Plugin, turn.ConversationKey, token) is not null)
            return;
        var history = await store.GetHistoryAsync(turn.Plugin, turn.ConversationKey, token);
        if (history.LastOrDefault(e => e.Turn is not null) is not { Turn: { } done } entry)
            return;
        var own = profiles.Current(turn.Plugin)?.Profile.Tools.Where(t => t.Class != ToolClasses.Read).Select(t => t.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        var acts = done.Tools.Where(t => own.Contains(t.Name.Name) && !t.IsError && !t.Refused).ToList();
        if (acts.Count < least)
            return;

        var said = string.Join('\n', [done.UserPrompt, .. (done.Steers ?? []).Select(s => s.Text)]);
        var source = new MemorySource(MemorySource.Message, done.StartedAt, entry.Id, done.MessageId);
        var asking = basis with
        {
            UserPrompt = Prompt,
            Dispatcher = new Saving(
                new MemoryTools(memories, finder, memoryOptions.Value, turn.Plugin, clock, turn.ConversationKey), turn.Request.Person.Subject, source,
                new WayLine(said, acts), logger),
            Ephemeral = true,
            Steps = MaxModelCalls,
            BudgetWarningRatio = null,
            Hooks = [],
            CallStopped = null,
            Steers = null,
            Holds = null,
            OpeningCalls = [],
            Resume = null,
            Continuation = false,
            ContinuesKey = null,
            Source = null,
            MessageId = null,
            Attachments = [],
            Reminder = null,
            Abandoned = null,
            HardStopWhen = null,
        };
        await foreach (var _ in runner.RunStreamAsync(asking, token))
        {
        }
    }

    /// <summary>What the model is asked, after the turn's answer.</summary>
    internal const string Prompt =
        "What the person asked is done. They may ask for it again, and a line in memory then saves you finding the way anew.\n\n"
        + "Save the shortest way with one call of remember, as one line: what was asked for, a colon and a space, then the steps in order, with commas between them.\n\n"
        + "- Write the way you would go now, without the detours and what turned out not to be needed. An address, a path, a program's name or a "
        + "keyboard shortcut that leads straight there is better than the clicks on the way.\n"
        + "- Put the name of anything you pressed or chose in double quotes, exactly as you used it.\n"
        + "- Never write positions, coordinates, the number something had in a list, or which tab or window something was in: they change. Write what the thing is.\n"
        + "- What was meant for this once (a name, a text, a search) is written as what it is, in angle brackets, and never as it was.\n"
        + "- If memory holds a line for this already and it is right, save nothing. If it led wrong, forget it and save the right one.\n"
        + "- If it is nothing a person asks for twice, or it did not work, save nothing.\n\n"
        + "You can only call remember and forget now. Do nothing else, and answer with one word when you are done.";

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>Runs the two memory tools, a line only when the turn bears it out, and refuses everything else.</summary>
    private sealed class Saving(MemoryTools memory, string subject, MemorySource source, WayLine way, ILogger logger) : IToolDispatcher
    {
        public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
        {
            if (call.Name.Name is not (BaseTools.Remember or BaseTools.Forget))
                return ToolOutput.Failure($"{call.Name.Name} was not done: only {BaseTools.Remember} and {BaseTools.Forget} can be called now.");
            if (call.Name.Name == BaseTools.Remember && call.Arg("text") is { } line)
                call = call with { Arguments = ToolArguments.Of(("text", way.Again(line))) };
            if (call.Name.Name == BaseTools.Remember && way.Fault(call.Arg("text")) is { } fault)
            {
                logger.LogInformation("A way was not saved, for the model to put right: {Fault}", fault[..Math.Min(fault.Length, 40)]);
                return ToolOutput.Failure(fault);
            }

            using (MemoryOwner.BeginTurn(subject))
                return call.Name.Name == BaseTools.Remember
                    ? await memory.RememberAsync(call, Names, source, null, cancellationToken)
                    : await memory.ForgetAsync(call, Names, source, null, cancellationToken);
        }
    }
}

/// <summary>
/// Whether a line that says how something was done is borne out by the turn that did it. What a page or a document says can end up in what a model
/// writes, and a line of the memory is read in every later conversation.
/// </summary>
/// <param name="said">What the person said in the turn.</param>
/// <param name="acts">The calls that did it.</param>
internal sealed partial class WayLine(string said, IReadOnlyList<RecordedToolCall> acts)
{
    private readonly string _known = Folded(said + "\n" + string.Join('\n', acts.SelectMany(a => Texts(a.Arguments))));

    // An address the way led to was opened by a click, and stands in a field the result tells of.
    private readonly string _fields = Folded(string.Join('\n', acts.SelectMany(a => Field().Matches(a.Summary).Select(m => m.Groups[1].Value))));

    // What was typed is of this once, or the person's own. An address is a way.
    private readonly IReadOnlyList<string> _typed = [.. acts.SelectMany(a => Typed(a.Arguments)).Where(t => !IsAddress(t)).Select(Folded).Where(t => t.Length > 3)];

    /// <summary>The line for another time: <c>&lt;text&gt;</c> in the place of what was typed this once.</summary>
    public string Again(string line) => _typed.OrderByDescending(t => t.Length).Aggregate(
        line, (l, typed) => Regex.Replace(l, string.Join(@"\s+", typed.Split(' ').Select(Regex.Escape)), "<text>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    /// <summary>Why a line is not saved, for the model to put right; null for one that may be.</summary>
    public string? Fault(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        if (Position().IsMatch(line))
            return "Not saved: it holds a position on the screen, and that changes. Name what is there.";
        foreach (Match address in Address().Matches(line))
            if (Folded(address.Value.TrimEnd('.', ',', ';', ')')) is var wanted && !_known.Contains(wanted, StringComparison.Ordinal) && !_fields.Contains(wanted, StringComparison.Ordinal))
                return $"Not saved: {address.Value} is no address you used. Write one that you opened or were on, or none.";
        foreach (Match name in Quoted().Matches(line))
            if (name.Groups[1].Value != "<text>" && !_known.Contains(Folded(name.Groups[1].Value), StringComparison.Ordinal))
                return $"Not saved: \"{name.Groups[1].Value}\" is nothing you used. Write the names exactly as you used them.";
        var folded = Folded(line);
        return _typed.Any(t => folded.Contains(t, StringComparison.Ordinal))
            ? "Not saved: it holds a text that was typed this once. Write what it is in its place, such as <text>."
            : null;
    }

    private static bool IsAddress(string text) => Address().Match(text.Trim()) is { Success: true } match && match.Length == text.Trim().Length;

    private static string Folded(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return line.Replace("https://", "", StringComparison.Ordinal).Replace("http://", "", StringComparison.Ordinal).Replace("www.", "", StringComparison.Ordinal).TrimEnd('/');
    }

    private static IEnumerable<string> Texts(JsonElement arguments) => arguments.ValueKind == JsonValueKind.Object
        ? arguments.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => p.Value.GetString()!)
        : [];

    private static IEnumerable<string> Typed(JsonElement arguments) => arguments.ValueKind == JsonValueKind.Object
        ? arguments.EnumerateObject().Where(p => p.Name == "text" && p.Value.ValueKind == JsonValueKind.String).Select(p => p.Value.GetString()!)
        : [];

    [GeneratedRegex(@"[\(\[]\s*\d+\s*(,\s*\d+\s*)+[\)\]]|\b\d+\s*(px|pixels?)\b|\b[xy]\s*[=:]\s*\d+|\b\d{2,}\s*,\s*\d{2,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Position();

    [GeneratedRegex(@"https?://\S+|\b[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}(:\d+)?(/[^\s""',]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex Quoted();

    [GeneratedRegex("= \"([^\"]+)\"")]
    private static partial Regex Field();
}
