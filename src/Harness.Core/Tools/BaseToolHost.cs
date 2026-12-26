using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Harness.Subagents;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// Runs a turn's base tools in this process: the memory and person tools for the person the turn is for,
/// <c>webfetch</c>, <c>tool_search</c> and <c>skill</c>. Build one per turn.
/// </summary>
internal sealed class BaseToolHost : IToolDispatcher
{
    private static readonly MemoryToolNames MemoryNames = new(BaseTools.Remember, BaseTools.Forget);

    private readonly string _subject;
    private readonly string _conversationId;
    private readonly RememberTools _remember;
    private readonly RecallTool _recall;
    private readonly PageFetcher _fetcher;
    private readonly WebSearchClient _search;
    private readonly SkillTools _skills;
    private readonly DeferredTools _deferred;
    private readonly HarnessOptions _options;
    private readonly Func<HarnessFrame, long> _publish;
    private readonly ImageService _images;
    private readonly IImageStore _imageStore;
    private readonly PictureReading _imageInput;
    private readonly ImageContext _imageContext;
    private readonly bool _mayDraw;
    private readonly WriteKnowledgeTool _writeKnowledge;
    private readonly bool _mayManageKnowledge;
    private readonly KeepTool? _keep;
    private readonly Past.PastTurns? _past;
    private readonly KnowledgeReader _knowledge;
    private readonly SubagentBook? _subagents;
    private readonly SubagentScope? _subagentScope;

    /// <param name="imageContext">Whose pictures the turn's image tools draw and show, and for which conversation.</param>
    /// <param name="mayDraw">Whether the plugin vouched that this person may draw pictures.</param>
    /// <param name="publish">Writes a frame to the turn's stream and returns its number, or 0 when the stream accepts no more.</param>
    /// <param name="plugin">The plugin the turn belongs to; recorded on every memory the turn writes.</param>
    /// <param name="subject">The person the turn is for; the owner of the memory the tools touch.</param>
    /// <param name="conversationId">The plugin's id for the conversation; a suite's searches are answered from recordings.</param>
    /// <param name="memorySource">The message of the person the turn answers, recorded on every memory line it writes; null on a turn nobody started.</param>
    /// <param name="profile">The profile the turn runs under, whose person fields <c>update_profile</c> writes.</param>
    /// <param name="mayManageKnowledge">Whether the person manages the agent's knowledge, which <c>write_knowledge</c> needs.</param>
    /// <param name="keep">Keeps papers in the person's memory; null where nothing keeps them.</param>
    /// <param name="past">The person's past conversations, for <c>search_conversations</c>; null where none are searched.</param>
    /// <param name="openPrivate">Asks the host to open a private memory entry for <c>recall</c>; null where the host opens none.</param>
    /// <param name="outdated">Tells which saved lines a new one makes untrue; null where nothing does.</param>
    public BaseToolHost(
        string plugin,
        PluginProfile profile,
        string subject,
        string conversationId,
        IMemoryStore memories,
        MemoryOptions memoryOptions,
        IPersonStore personStore,
        PersonKnowledge person,
        PersonOptions personLimits,
        PageFetcher fetcher,
        WebSearchClient search,
        SkillTools skills,
        DeferredTools deferred,
        HarnessOptions options,
        ImageService images,
        IImageStore imageStore,
        PictureReading imageInput,
        ImageContext imageContext,
        bool mayDraw,
        Func<HarnessFrame, long> publish,
        SubagentBook? subagents = null,
        SubagentScope? subagentScope = null,
        MemorySource? memorySource = null,
        TimeProvider? clock = null,
        TimeZoneInfo? zone = null,
        Func<string, MemoryRecord, CancellationToken, Task<MemoryOpening?>>? openPrivate = null,
        bool mayManageKnowledge = false,
        KeepTool? keep = null,
        Past.PastTurns? past = null,
        OutdatedLines? outdated = null)
    {
        _keep = keep;
        _past = past;
        _writeKnowledge = new WriteKnowledgeTool(
            new KnowledgeBook(memories, plugin, () => (clock ?? TimeProvider.System).GetUtcNow(), person.Knowledge), mayManageKnowledge,
            ConversationKeys.Of(subject, conversationId));
        _mayManageKnowledge = mayManageKnowledge;
        _knowledge = new KnowledgeReader(person.Engine, person.Knowledge, plugin);
        _subagents = subagents;
        _subagentScope = subagentScope;
        _images = images;
        _imageStore = imageStore;
        _imageInput = imageInput;
        _imageContext = imageContext;
        _mayDraw = mayDraw;
        _publish = publish;
        _search = search;
        _subject = subject;
        _conversationId = conversationId;
        _remember = new RememberTools(
            subject, new MemoryTools(memories, person.Search, memoryOptions, plugin, clock, ConversationKeys.Of(subject, conversationId)), MemoryNames, memorySource,
            // A key shaped like a note's is the person's own entry when their memory holds it.
            async (key, cancel) => await memories.GetAsync(subject, plugin, key, cancel) is null
                && await memories.GetAsync(MemoryOwners.Knowledge, plugin, key, cancel) is not null,
            key => outdated?.Saved(subject, plugin, key, zone ?? TimeZoneInfo.Utc));
        _recall = person.Recall(
            subject, plugin, zone ?? TimeZoneInfo.Utc, clock ?? TimeProvider.System, imageInput, openPrivate, memory: profile.Memory != false);
        _fetcher = fetcher;
        _skills = skills;
        _deferred = deferred;
        _options = options;
    }

    /// <summary>The agent's reference notes on a subject, which a result of the agent's names.</summary>
    public Task<KnowledgeNotes> KnowledgeNotesAsync(string subject, string? about, CancellationToken cancellationToken) =>
        _knowledge.NotesAsync(subject, about, cancellationToken);

    /// <summary>Whether the harness runs the tool itself rather than sending the call to the plugin.</summary>
    public static bool Handles(Tool tool) =>
        tool.Name is BaseTools.Remember or BaseTools.Forget or BaseTools.Recall or BaseTools.SearchConversations or BaseTools.WebFetch
            or BaseTools.WebSearch or BaseTools.Question or BaseTools.ToolSearch
            or BaseTools.GenerateImage or BaseTools.ViewImage or WriteKnowledgeTool.Name or KeepTool.Name
        || SubagentTools.Handles(tool)
        || tool == SkillTools.Tool;

    /// <summary>The refusal of a call the person may not have made; null when they may.</summary>
    public string? RefusalFor(Tool tool) =>
        tool.Name == WriteKnowledgeTool.Name && !_mayManageKnowledge ? WriteKnowledgeTool.Refused : null;

    /// <inheritdoc cref="DeferredTools.SkillsBefore"/>
    public IReadOnlyList<string> SkillsBefore(Tool tool) => _deferred.SkillsBefore(tool.Name);

    /// <inheritdoc cref="DeferredTools.BringIn"/>
    public void BringIn(Tool tool) => _deferred.BringIn(tool.Name);

    /// <summary>
    /// The answer to a call of a tool that changes something, made before its skill: nothing ran, and the skill is loaded with
    /// the answer when one alone lists the tool (<see cref="DeferredTools.HeldBack"/>).
    /// </summary>
    public ToolOutput HeldBack(Tool tool, IReadOnlyList<string> skills)
    {
        var text = _deferred.HeldBack(tool.Name, skills);
        var loaded = LoadFor(skills);
        _deferred.BringIn(tool.Name);
        return ToolOutput.Failure(text) with { Refused = true, TurnedAway = true, Skill = loaded };
    }

    /// <summary>
    /// Loads the one skill of <paramref name="skills"/> for a call that needs it; null when there are several, it is loaded, or
    /// the call <paramref name="ran"/> without it after it gave way (<see cref="SkillTools.LoadFor"/>).
    /// </summary>
    public LoadedSkill? LoadFor(IReadOnlyList<string> skills, bool ran = false) => skills is [var one] ? _skills.LoadFor(one, ran) : null;

    /// <summary>Takes note of what the model still reads after room was made in the request's messages.</summary>
    public void RoomMade(IReadOnlyList<LlmMessage> messages)
    {
        if (_skills.RoomMade(messages) is { Count: > 0 } gone)
            _deferred.GaveWay(gone, _skills.Holds);
    }

    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        // The catalog offers a sub-agent the same tools, so its prompt prefix stays warm; these are refused when called.
        if (_subagentScope is { IsSubagent: true } && SubagentBook.RefusalInSubagent(call.Name.Name) is { } refusal)
            return ToolOutput.Failure(refusal);

        switch (call.Name.Name)
        {
            // The person is the turn's, set when the host is built and never taken from the model's arguments.
            case BaseTools.Remember:
                return await _remember.RememberAsync(call, cancellationToken);

            case BaseTools.Forget:
                return await _remember.ForgetAsync(call, cancellationToken);

            case BaseTools.Recall:
                return await _recall.RecallAsync(call, cancellationToken);

            case BaseTools.SearchConversations:
                return _past is null ? ToolOutput.Failure("This assistant searches no past conversations.") : await _past.RunAsync(call, cancellationToken);

            case BaseTools.WebFetch:
                return await FetchAsync(call.GetString("url"), cancellationToken);

            case BaseTools.WebSearch:
                return await SearchAsync(call.GetString("query"), call.GetInt("page") ?? 1, cancellationToken);

            case BaseTools.Question:
                return QuestionTool.Ask(
                    call, asked => _publish(new QuestionFrame { CallId = call.Id ?? "", Questions = asked }) > 0);

            case BaseTools.GenerateImage:
                return await ImageTools.GenerateAsync(
                    call, _images, _imageContext, _mayDraw, frame => _publish(frame), cancellationToken);

            case BaseTools.ViewImage:
                return await ImageTools.ViewAsync(call, _imageStore, _imageInput, _imageContext, cancellationToken);

            case WriteKnowledgeTool.Name:
                return await _writeKnowledge.RunAsync(call, cancellationToken);

            case KeepTool.Name:
                return _keep is null ? ToolOutput.Failure("Nothing can be kept here.") : await _keep.RunAsync(call, cancellationToken);

            case BaseTools.ToolSearch:
                return _deferred.Search(call.GetString("query"), _options.ToolSearchResults);

            case SubagentTools.Name:
                return _subagents is null || _subagentScope is null
                    ? ToolOutput.Failure("This assistant starts no subagents.")
                    : await _subagents.RunAsync(call, _subagentScope, cancellationToken);

            default:
                return await _skills.ExecuteAsync(call, cancellationToken);
        }
    }

    private async Task<ToolOutput> SearchAsync(string? query, int page, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ToolOutput.Failure("web_search needs a query: what to search for.");
        if (page < 1)
            return ToolOutput.Failure("web_search's page is 1 or more: 1 is the first results, 2 the next.");

        query = query.Trim();
        var searched = await _search.SearchAsync(query, _conversationId, cancellationToken);
        if (searched.IsFailure)
            return ToolOutput.Failure(searched.Error == WebSearchClient.BudgetSpent
                ? "Search is unavailable until tomorrow: today's searches are spent."
                : $"Search failed: {searched.Error}. Other words will not help now: answer from what you have, and say the search failed.");

        var hits = searched.Value!;
        var quoted = query.Replace("\"", "'", StringComparison.Ordinal);
        if (hits.Count == 0)
            return new ToolOutput($"<search_results query=\"{quoted}\">\nNo results.\n</search_results>", Outcome: "no results");

        var size = _search.PageSize;
        var pages = (hits.Count + size - 1) / size;
        if (page > pages)
            return new ToolOutput(
                $"There is no page {page} of the results for \"{quoted}\": its {hits.Count} results end on page {pages}. "
                + "Search again with other words for more.",
                Outcome: "past the last page");

        var first = (page - 1) * size;
        var shown = hits.Skip(first).Take(size).ToList();
        var snippetChars = _search.SnippetChars;
        var body = string.Join("\n\n", shown.Select((hit, i) =>
            $"{first + i + 1}. {Inline(hit.Title)}\n   {hit.Url}\n   {Inline(Truncate(hit.Snippet, snippetChars))}"));
        var last = first + shown.Count;
        var more = page < pages
            ? $"Results {first + 1}-{last} of {hits.Count}. " + UnreadResults.PointerFor(quoted, page + 1, Math.Min(size, hits.Count - last))
            : $"Results {first + 1}-{last} of {hits.Count}: that is all of them.";
        if (_options.FetchEnabled)
            more += $" To read one of these pages whole, call {BaseTools.WebFetch} with its address.";
        return new ToolOutput(
            $"{UnreadResults.Opening(quoted, page)}\n{body}\n</search_results>\n{more}",
            Outcome: shown.Count == 1 ? "1 result" : $"{shown.Count} results");
    }

    private static string Truncate(string text, int chars) =>
        text.Length <= chars ? text : text[..chars].TrimEnd() + "...";

    /// <summary>One line, with a closing tag defused so a result cannot end the element it sits in.</summary>
    private static string Inline(string text) =>
        Enclosed.In("search_results", text.ReplaceLineEndings(" "));

    private async Task<ToolOutput> FetchAsync(string? url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
            return ToolOutput.Failure("webfetch needs a url: the full address of the page.");

        var fetched = _search.RecordedPage(url, _conversationId) is { } recorded
            ? Result.Success(_fetcher.Read(recorded.Url, recorded.Html))
            : await _fetcher.FetchAsync(url, cancellationToken);
        if (fetched.IsFailure)
            return ToolOutput.Failure($"Could not fetch {url.Trim()}: {fetched.Error}.");

        var page = fetched.Value!;
        // The result is held whole and the loop cuts what the model is shown, so read and grep reach the rest of a long page.
        var text = page.Text.Length <= PageText.MaxChars ? page.Text : page.Text[..PageText.MaxChars];
        var note = string.IsNullOrWhiteSpace(text) ? "[The page holds no readable text; it may be drawn by a script.]"
            : page.Capped || text.Length < page.Text.Length ? "\n[The page is longer than the harness reads; the end of it is not here.]"
            : "";
        return new ToolOutput(Fetched(page.Url, page.Title, text, note), Outcome: page.Title);
    }

    /// <summary>The page as the model reads it: text from outside, which cannot end the element it stands in.</summary>
    internal static string Fetched(string url, string? title, string text, string note)
    {
        var named = title is null ? "" : $" title=\"{Enclosed.In("fetched_page", title.ReplaceLineEndings(" ").Replace('"', '\''))}\"";
        return $"<fetched_page url=\"{url}\"{named}>\n{Enclosed.In("fetched_page", text)}{note}\n</fetched_page>";
    }
}
