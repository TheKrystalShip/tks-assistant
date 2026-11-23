using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// Runs a turn's base tools in this process: the memory and person tools for the person the turn is for,
/// <c>fetch_url</c>, the tool lookup and <c>use_skill</c>. Build one per turn.
/// </summary>
internal sealed class BaseToolHost : IToolDispatcher
{
    private static readonly MemoryToolNames MemoryNames = new(BaseTools.Remember, BaseTools.Forget, BaseTools.Recall);

    private readonly string _subject;
    private readonly string _conversationId;
    private readonly MemoryTools _memory;
    private readonly PageFetcher _fetcher;
    private readonly WebSearchClient _search;
    private readonly SkillTools _skills;
    private readonly DeferredTools _deferred;
    private readonly HarnessOptions _options;
    private readonly Func<HarnessFrame, long> _publish;
    private readonly ImageService _images;
    private readonly IImageStore _imageStore;
    private readonly ILlmImageInput _imageInput;
    private readonly ImageContext _imageContext;
    private readonly bool _mayDraw;
    private readonly string _plugin;
    private readonly PluginProfile _profile;
    private readonly IPersonStore _personStore;
    private readonly PersonKnowledge _person;
    private readonly PersonOptions _personLimits;

    /// <param name="imageContext">Whose pictures the turn's image tools draw and show, and for which conversation.</param>
    /// <param name="mayDraw">Whether the plugin vouched that this person may draw pictures.</param>
    /// <param name="publish">Writes a frame to the turn's stream and returns its number, or 0 when the stream accepts no more.</param>
    /// <param name="plugin">The plugin the turn belongs to; recorded on every memory the turn writes.</param>
    /// <param name="subject">The person the turn is for; the owner of the memory the tools touch.</param>
    /// <param name="conversationId">The plugin's id for the conversation; a suite's searches are answered from recordings.</param>
    /// <param name="profile">The profile the turn runs under, whose person fields <c>update_profile</c> writes.</param>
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
        ILlmImageInput imageInput,
        ImageContext imageContext,
        bool mayDraw,
        Func<HarnessFrame, long> publish)
    {
        _plugin = plugin;
        _profile = profile;
        _personStore = personStore;
        _person = person;
        _personLimits = personLimits;
        _images = images;
        _imageStore = imageStore;
        _imageInput = imageInput;
        _imageContext = imageContext;
        _mayDraw = mayDraw;
        _publish = publish;
        _search = search;
        _subject = subject;
        _conversationId = conversationId;
        _memory = new MemoryTools(memories, memoryOptions, plugin);
        _fetcher = fetcher;
        _skills = skills;
        _deferred = deferred;
        _options = options;
    }

    /// <summary>Whether the harness runs the tool itself rather than sending the call to the plugin.</summary>
    public static bool Handles(Tool tool) =>
        tool.Name is BaseTools.Remember or BaseTools.Forget or BaseTools.Recall or BaseTools.FetchUrl
            or BaseTools.UpdateProfile or BaseTools.NoteSituation
            or BaseTools.WebSearch or BaseTools.AskQuestion or BaseTools.ToolSearch or BaseTools.ToolDescribe
            or BaseTools.GenerateImage or BaseTools.ViewImage
        || tool == SkillTools.Tool;

    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        switch (call.Name.Name)
        {
            case BaseTools.Remember or BaseTools.Forget or BaseTools.Recall:
                // The owner is the turn's person, set here and never taken from the model's arguments.
                using (MemoryOwner.BeginTurn(_subject))
                    return call.Name.Name switch
                    {
                        BaseTools.Remember => await _memory.RememberAsync(call, MemoryNames, cancellationToken),
                        BaseTools.Forget => await _memory.ForgetAsync(call, MemoryNames, cancellationToken),
                        _ => await _memory.RecallAsync(call, MemoryNames, cancellationToken),
                    };

            // The person is the turn's, as for the memory tools, never taken from the model's arguments.
            case BaseTools.UpdateProfile:
                return await PersonTools.UpdateAsync(
                    call, _profile, _plugin, _subject, _conversationId, _personStore, _personLimits, cancellationToken);

            case BaseTools.NoteSituation:
                return await PersonTools.NoteAsync(
                    call, _plugin, _subject, _conversationId, _personStore, _person, _personLimits, cancellationToken);

            case BaseTools.FetchUrl:
                return await FetchAsync(call.GetString("url"), cancellationToken);

            case BaseTools.WebSearch:
                return await SearchAsync(call.GetString("query"), cancellationToken);

            case BaseTools.AskQuestion:
                return QuestionTool.Ask(
                    call, asked => _publish(new QuestionFrame { CallId = call.Id ?? "", Questions = asked }) > 0);

            case BaseTools.GenerateImage:
                return await ImageTools.GenerateAsync(
                    call, _images, _imageContext, _mayDraw, frame => _publish(frame), cancellationToken);

            case BaseTools.ViewImage:
                return await ImageTools.ViewAsync(call, _imageStore, _imageInput, _imageContext, cancellationToken);

            case BaseTools.ToolSearch:
                return _deferred.Search(call.GetString("query"), _options.ToolSearchResults);

            case BaseTools.ToolDescribe:
                return _deferred.Describe(call.GetString("name"));

            default:
                return await _skills.ExecuteAsync(call, cancellationToken);
        }
    }

    private async Task<ToolOutput> SearchAsync(string? query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ToolOutput.Failure("web_search needs a query: what to search for.");

        query = query.Trim();
        var searched = await _search.SearchAsync(query, _conversationId, cancellationToken);
        if (searched.IsFailure)
            return ToolOutput.Failure(searched.Error == WebSearchClient.BudgetSpent
                ? "Search is unavailable until tomorrow: today's searches are spent."
                : $"Search failed: {searched.Error}.");

        var hits = searched.Value!;
        var quoted = query.Replace("\"", "'", StringComparison.Ordinal);
        if (hits.Count == 0)
            return new ToolOutput($"<search_results query=\"{quoted}\">\nNo results.\n</search_results>", Outcome: "no results");

        var snippetChars = _search.SnippetChars;
        var body = string.Join("\n\n", hits.Select((hit, i) =>
            $"{i + 1}. {Inline(hit.Title)}\n   {hit.Url}\n   {Inline(Truncate(hit.Snippet, snippetChars))}"));
        return new ToolOutput(
            $"<search_results query=\"{quoted}\">\n{body}\n</search_results>",
            Outcome: hits.Count == 1 ? "1 result" : $"{hits.Count} results");
    }

    private static string Truncate(string text, int chars) =>
        text.Length <= chars ? text : text[..chars].TrimEnd() + "...";

    /// <summary>One line, with a closing tag defused so a result cannot end the element it sits in.</summary>
    private static string Inline(string text) =>
        text.ReplaceLineEndings(" ").Replace("</search_results", "<\\/search_results", StringComparison.OrdinalIgnoreCase);

    private async Task<ToolOutput> FetchAsync(string? url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
            return ToolOutput.Failure("fetch_url needs a url: the full address of the page.");

        var fetched = await _fetcher.FetchAsync(url, cancellationToken);
        if (fetched.IsFailure)
            return ToolOutput.Failure($"Could not fetch {url.Trim()}: {fetched.Error}.");

        var page = fetched.Value!;
        var text = PageText.HeadAndTail(page.Text, _options.FetchResultChars);
        var note = page.Capped
            ? $"\n[The page is longer than the {_options.FetchMaxBytes} bytes the harness reads; the end of it is not here.]"
            : "";
        var title = page.Title is { } t ? $" title=\"{t.Replace("\"", "'", StringComparison.Ordinal)}\"" : "";
        return new ToolOutput(
            $"<fetched_page url=\"{page.Url}\"{title}>\n{text}{note}\n</fetched_page>",
            Outcome: page.Title);
    }
}
