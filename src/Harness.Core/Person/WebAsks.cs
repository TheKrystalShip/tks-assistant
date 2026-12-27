using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// When <c>web_search</c> and <c>webfetch</c> are put to the person before anything leaves, and <c>remember</c> before a line is saved, so
/// that what a conversation holds of theirs is not sent out unseen, nor a stranger's words kept as theirs, by the model's own mistake or on
/// the word of a stranger whose text it read.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Once the conversation read a photo or a document from the agent's mount: every search and every address, whatever the rules say.</item>
/// <item>Once it read an entry of the memory whole, or anything said in a past conversation: every search and every address.</item>
/// <item>Once the person gave it a file: every search, and an address nobody but the model wrote.</item>
/// <item>Once it read anything from outside (a page, results, what an agent's tool answered, what woke it): an address nobody but the
/// model wrote. One that stands word for word in what the person wrote or in what was read holds nothing of the person's, and is
/// opened; one the model composed is how a stranger's text would have it send something.</item>
/// <item>Once the conversation holds text from outside, a file and a reference note included: a line for the memory that the person did not
/// say (<see cref="SaidWords"/>). Every later conversation reads it as theirs, so a false one would go on after the text is gone.</item>
/// </list>
/// <para>
/// <b>Who wrote an address first decides</b>, since a tool may answer with what it was asked: results name their query. The harness's own
/// tools but the web's are no source of one: they show what the model itself saved.
/// </para>
/// <para>
/// A sub-agent, its parent and its parent's other sub-agents are one here: what one was told, the others' calls are held to.
/// </para>
/// <para>
/// Everything is read when a web tool is called, and only then, so a turn that calls none reads nothing more.
/// </para>
/// </remarks>
/// <param name="store">The conversations.</param>
/// <param name="plugin">The agent.</param>
/// <param name="conversation">The conversation, as the store keys it.</param>
/// <param name="words">What the person wrote to begin the running turn; null for a turn they did not begin.</param>
/// <param name="given">Whether the running turn's message carries a file.</param>
/// <param name="woken">Whether the running turn was begun by text from outside: a monitor, work, a sub-agent's report.</param>
/// <param name="past">Whether something said in a past conversation stands beside the running turn's message.</param>
/// <param name="mount">Where the agent's files stand, the person's own photos and documents; null without one.</param>
internal sealed partial class WebAsks(
    IConversationStore store, string plugin, string conversation, string? words, bool given, bool woken, string? mount = null,
    bool past = false)
{
    private readonly Lock _gate = new();
    private readonly List<Read> _noted = [];

    /// <summary>Notes the result of a call of the running turn, which the store may not hold yet.</summary>
    public void Note(LlmToolCall call, ToolOutput output)
    {
        lock (_gate)
            _noted.Add(new Read(call.Name.Name, call.Arguments, output.Summary, output.IsError, output.Outcome));
    }

    /// <summary>The ask a call is put to the person with; null for one that may go, and for any tool but the web's.</summary>
    public async Task<PermissionAskPost?> AskAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        if (call.Name.Name == BaseTools.Remember)
            return await AskToRememberAsync(call.GetString("text")?.Trim(), cancellationToken);

        // A call with nothing to send is refused by the tool itself.
        var query = call.Name.Name == BaseTools.WebSearch ? call.GetString("query")?.Trim() : null;
        var address = call.Name.Name == BaseTools.WebFetch ? call.GetString("url")?.Trim() : null;
        if (string.IsNullOrEmpty(query) && string.IsNullOrEmpty(address))
            return null;

        var holds = await HoldsAsync(cancellationToken);
        var why = holds switch
        {
            { OwnFiles: true } => "This conversation has read your photos or documents, so what it sends to the web is shown to you first.",
            { Memory: true } => "This conversation has read from your memory, so what it sends to the web is shown to you first.",
            { Past: true } => "This conversation has read your past conversations, so what it sends to the web is shown to you first.",
            { Given: true } when address is null || !holds.Written(address) =>
                "You gave this conversation a file, so what it sends to the web is shown to you first.",
            { Outside: true } when address is not null && !holds.Written(address) =>
                "The assistant wrote this address itself, after reading text from outside, so it is shown to you first.",
            _ => null,
        };
        if (why is null)
            return null;
        return address is null
            ? new PermissionAskPost
            {
                Permission = BaseTools.WebSearch, Patterns = [query!], EveryTime = holds.OwnFiles, Title = $"Search the web for \"{query}\"", Summary = why,
            }
            : new PermissionAskPost { Permission = BaseTools.WebFetch, Patterns = [address], EveryTime = holds.OwnFiles, Title = $"Open {address}", Summary = why };
    }

    /// <summary>
    /// Whether <paramref name="line"/> says what the person did not, in a conversation that holds text a tool quotes from outside. Where nobody
    /// can be asked, such a line is not saved.
    /// </summary>
    public async Task<bool> MayBeAStrangersAsync(string line, CancellationToken cancellationToken) =>
        await HoldsAsync(cancellationToken) is { Quoted: true } holds && !holds.Said(line);

    private async Task<PermissionAskPost?> AskToRememberAsync(string? line, CancellationToken cancellationToken)
    {
        // A sub-agent saves nothing, which the tool itself says.
        if (string.IsNullOrEmpty(line) || await store.FindSubagentAsync(plugin, conversation, cancellationToken) is not null)
            return null;
        if (await HoldsAsync(cancellationToken) is not { } holds || !(holds.Outside || holds.Quoted) || holds.Said(line))
            return null;
        return new PermissionAskPost
        {
            // Never a rule: what one line says is no word on the next.
            Permission = BaseTools.Remember, Patterns = [line], EveryTime = true, Title = $"Remember \"{line}\"",
            Summary = "You did not say this yourself, and this conversation has read text from outside, so it is shown to you before it is saved.",
        };
    }

    private async Task<Held> HoldsAsync(CancellationToken cancellationToken)
    {
        var held = new Held(mount);
        var parent = (await store.FindSubagentAsync(plugin, conversation, cancellationToken))?.ParentKey;
        var head = parent ?? conversation;
        foreach (var child in await store.ListSubagentsAsync(plugin, head, null, cancellationToken))
            if (child.Spec.ChildKey != conversation)
                held.Add(await store.GetHistoryAsync(plugin, child.Spec.ChildKey, cancellationToken), isChild: true);
        if (parent is not null)
            held.Add(await store.GetHistoryAsync(plugin, parent, cancellationToken), isChild: false);

        List<Read> noted;
        lock (_gate)
            noted = [.. _noted];
        held.Add(
            await store.GetHistoryAsync(plugin, conversation, cancellationToken), isChild: parent is not null,
            new Now(parent is null ? words : null, given, woken, past, noted));
        return held;
    }

    private readonly record struct Read(string Tool, JsonElement Arguments, string Text, bool IsError, string? Outcome);

    // The running turn, as far as it has come.
    private sealed record Now(string? Words, bool Given, bool Woken, bool Past, IReadOnlyList<Read> Calls);

    /// <summary>What the conversations of one task hold.</summary>
    private sealed class Held(string? mount)
    {
        // Each conversation's texts in the order they came, with whether the model wrote them.
        private readonly List<List<(bool ByModel, string Text)>> _texts = [];

        public bool OwnFiles { get; private set; }
        public bool Memory { get; private set; }
        public bool Past { get; private set; }
        public bool Given { get; private set; }
        public bool Outside { get; private set; }

        /// <summary>
        /// Whether it holds text that is no word of the person's, the product's or the model's: a page, results, a file, a command's output, a
        /// report, a reference note, or what a tool quotes. An agent's own result that quotes nothing is the product speaking.
        /// </summary>
        public bool Quoted { get; private set; }

        private readonly StringBuilder _said = new();

        /// <summary>Whether the person said what <paramref name="line"/> does: its names and figures, and most of its words.</summary>
        public bool Said(string line) => !SaidWords.Of(line, _said.ToString()).Unsaid;

        public void Add(IReadOnlyList<ConversationEntry> history, bool isChild, Now? now = null)
        {
            var texts = new List<(bool, string)>();
            _texts.Add(texts);
            foreach (var turn in history.Select(e => e.Turn).OfType<ConversationTurnRecord>())
            {
                Given |= turn.Attachments is { Count: > 0 };
                Past |= turn.PastFound is { Count: > 0 };
                Outside |= turn.Source is not null && turn.Source.Kind != InputSources.Subagent;
                Quoted |= turn.Source is not null || turn.Attachments is { Count: > 0 };
                // A sub-agent's messages are its parent's, the model's own words, but for the ones the person sends it, which are not told apart.
                if (!isChild && turn.Source is null)
                {
                    texts.Add((false, turn.UserPrompt));
                    texts.AddRange((turn.Steers ?? []).Select(s => (false, s.Text)));
                    _said.Append(turn.UserPrompt).Append('\n').AppendJoin('\n', (turn.Steers ?? []).Select(s => s.Text)).Append('\n');
                }

                foreach (var call in turn.Tools)
                    Take(texts, new Read(call.Name.Name, call.Arguments, call.Summary, call.IsError, call.Outcome));
            }

            if (now is null)
                return;
            Given |= now.Given;
            Past |= now.Past;
            Outside |= now.Woken;
            Quoted |= now.Woken || now.Given;
            if (now.Words is { Length: > 0 })
            {
                texts.Add((false, now.Words));
                _said.Append(now.Words).Append('\n');
            }

            foreach (var call in now.Calls)
                Take(texts, call);
        }

        /// <summary>Whether <paramref name="address"/> was written by the person or read from outside before the model wrote it, in any of the conversations.</summary>
        public bool Written(string address)
        {
            var form = Form(address);
            foreach (var texts in _texts)
                foreach (var (byModel, text) in texts)
                    if (form.IsMatch(text))
                    {
                        if (!byModel)
                            return true;
                        break;
                    }

            return false;
        }

        private void Take(List<(bool, string)> texts, Read call)
        {
            if (call.Tool == BaseTools.Recall && !call.IsError && RecallTool.ReadWhole(call.Text))
                Memory = true;
            if (call.Tool == BaseTools.SearchConversations && !call.IsError && PastQuotes.TurnsIn(call.Text).Count > 0)
                Past = true;
            if (ReadOwn(call))
                OwnFiles = true;

            var web = call.Tool is BaseTools.WebSearch or BaseTools.WebFetch;
            Quoted |= !call.IsError && (web || call.Tool is BaseTools.Shell or FileTools.Read or FileTools.Grep or BaseTools.ViewImage
                || call.Tool == BaseTools.Recall && RecallTool.ShowsNotes(call.Text)
                || !ReservedToolNames.Contains(call.Tool) && call.Text.Contains("<quoted", StringComparison.Ordinal));
            if (!web && call.Tool != BaseTools.Shell && ReservedToolNames.Contains(call.Tool))
            {
                // The harness's own: what the model saved or asked for is the model's, and what it is shown of it no source.
                texts.AddRange(Strings(call.Arguments).Select(s => (true, s)));
                return;
            }

            // An address that was opened was let go by this very rule or by the person, and its page names it.
            if (call.Tool != BaseTools.WebFetch)
                texts.AddRange(Strings(call.Arguments).Select(s => (true, s)));
            // A web call that failed answers in the harness's words, and nobody from outside has said anything.
            if (web && call.IsError)
                return;
            Outside = true;
            texts.Add((false, call.Text));
        }

        // A read under the agent's mount that showed a picture or read a document's text.
        private bool ReadOwn(Read call) =>
            mount is not null && call.Tool == FileTools.Read && !call.IsError
            && call.Outcome is not null && (call.Outcome == FileTools.PictureOutcome || call.Outcome.StartsWith(FileTools.DocumentOutcome, StringComparison.Ordinal))
            && call.Arguments.ValueKind == JsonValueKind.Object
            && call.Arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
            && (path.GetString() ?? "").Trim() is var p && (p == mount || p.StartsWith(mount + "/", StringComparison.Ordinal));
    }

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Object => value.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    /// <summary>
    /// How <paramref name="address"/> stands in a text when it stands there whole: with or without its scheme, <c>www.</c> and last slash, and
    /// not as the start of a longer one, since how much of an address is asked for could itself say something. What follows a <c>#</c> is
    /// never sent.
    /// </summary>
    private static Regex Form(string address)
    {
        var bare = Opening().Replace(address, "");
        var hash = bare.IndexOf('#');
        if (hash >= 0)
            bare = bare[..hash];
        bare = bare.TrimEnd('/');
        var end = bare.AsSpan().IndexOfAny('/', '?');
        var (host, rest) = end < 0 ? (bare, "") : (bare[..end], bare[end..]);
        return new Regex(
            $@"(?<![\w.@-])(?i:https?://)?(?i:www\.)?(?i:{Regex.Escape(host)}){Regex.Escape(rest)}/?(?![\w/?&=%+~@$-]|[.,;:!*'][\w])",
            RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"^(?:https?://)?(?:www\.)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Opening();
}
