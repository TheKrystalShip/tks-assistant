using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Fetch;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// Runs a turn's base tools in this process: the memory tools for the person the turn is for,
/// <c>fetch_url</c>, the tool lookup and <c>use_skill</c>. Build one per turn.
/// </summary>
internal sealed class BaseToolHost : IToolDispatcher
{
    private static readonly MemoryToolNames MemoryNames = new(BaseTools.Remember, BaseTools.Forget, BaseTools.Recall);

    private readonly string _subject;
    private readonly MemoryTools _memory;
    private readonly PageFetcher _fetcher;
    private readonly SkillTools _skills;
    private readonly DeferredTools _deferred;
    private readonly HarnessOptions _options;

    /// <param name="plugin">The plugin the turn belongs to; recorded on every memory the turn writes.</param>
    /// <param name="subject">The person the turn is for; the owner of the memory the tools touch.</param>
    public BaseToolHost(
        string plugin,
        string subject,
        IMemoryStore memories,
        MemoryOptions memoryOptions,
        PageFetcher fetcher,
        SkillTools skills,
        DeferredTools deferred,
        HarnessOptions options)
    {
        _subject = subject;
        _memory = new MemoryTools(memories, memoryOptions, plugin);
        _fetcher = fetcher;
        _skills = skills;
        _deferred = deferred;
        _options = options;
    }

    /// <summary>Whether the harness runs the tool itself rather than sending the call to the plugin.</summary>
    public static bool Handles(Tool tool) =>
        tool.Name is BaseTools.Remember or BaseTools.Forget or BaseTools.Recall or BaseTools.FetchUrl
            or BaseTools.ToolSearch or BaseTools.ToolDescribe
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

            case BaseTools.FetchUrl:
                return await FetchAsync(call.GetString("url"), cancellationToken);

            case BaseTools.ToolSearch:
                return _deferred.Search(call.GetString("query"), _options.ToolSearchResults);

            case BaseTools.ToolDescribe:
                return _deferred.Describe(call.GetString("name"));

            default:
                return await _skills.ExecuteAsync(call, cancellationToken);
        }
    }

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
        return $"<fetched_page url=\"{page.Url}\"{title}>\n{text}{note}\n</fetched_page>";
    }
}
