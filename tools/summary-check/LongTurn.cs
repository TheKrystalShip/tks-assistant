using System.Runtime.CompilerServices;
using System.Text;

using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>One request of a long turn or of the turns after it.</summary>
/// <param name="Turn">0 for the long turn, then the questions after it from 1.</param>
/// <param name="Accounts">How many cleared results stood in it as one line.</param>
/// <param name="Extends">Whether it begins with the whole text of the request before it.</param>
internal sealed record Step(int Turn, int Accounts, bool Extends, Served Served);

/// <summary>A question asked after the long turn.</summary>
/// <param name="Page">The page that holds its answer.</param>
/// <param name="Cleared">Whether that page's result stood as one line when it was asked.</param>
/// <param name="ReadBack">Whether the model opened a cleared result with <c>read</c>.</param>
/// <param name="FetchedAgain">Whether it fetched a page again.</param>
internal sealed record Asked(int Page, string Ask, string Said, string Verdict, string Answer, bool Cleared, bool ReadBack, bool FetchedAgain, double Seconds);

/// <summary>One long turn and the questions after it, cleared down to one mark.</summary>
internal sealed record LongRun(double Mark, int Seed, IReadOnlyList<Step> Steps, IReadOnlyList<Asked> Asked);

/// <summary>
/// Invented village pages, each about 1,200 to 3,600 characters, and the questions about eight of them. A page is the same on
/// every run, and what is asked of it stands on it alone.
/// </summary>
internal static class Villages
{
    public const int Pages = 60;

    private static readonly string[] First = ["Tor", "Mont", "Vall", "Font", "Riu", "Puig", "Coll", "Serra", "Pla", "Roca"];
    private static readonly string[] Second = ["avella", "blanca", "ferrera", "gorda", "negra", "rubia"];
    private static readonly string[] Days = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] Shops = ["bakery", "butcher", "chemist", "ironmonger", "bar", "school", "library", "garage", "post office", "inn"];

    /// <summary>The questions, by page: some from the start of the turn, which clearing takes first, and some from its end.</summary>
    public static readonly int[] AskedPages = [2, 9, 57, 16, 24, 40, 33, 50];

    public static string Name(int page) => First[page % 10] + Second[page / 10];

    public static string Url(int page) => $"https://pobles.example/{Name(page).ToLowerInvariant()}";

    public static int Bridge(int page) => 31 + (page * 7);

    public static int Mill(int page) => 1602 + (page * 5);

    public static string Text(int page)
    {
        var random = new Random(4_000 + page);
        var text = new StringBuilder($"<fetched_page url=\"{Url(page)}\" title=\"{Name(page)}\">\n{Name(page)}\n\n")
            .Append($"A village of {random.Next(180, 4_000)} people at {random.Next(20, 1_300)} metres. The market is on {Days[random.Next(Days.Length)]}s. ")
            .Append($"The stone bridge over the river is {Bridge(page)} metres long. The mill was built in {Mill(page)}.\n\nWho is open when\n");
        var length = random.Next(1_200, 3_600);
        while (text.Length < length)
            text.Append($"{Shops[random.Next(Shops.Length)]} {random.Next(1, 90)}, {Days[random.Next(Days.Length)]} to {Days[random.Next(Days.Length)]}, {random.Next(7, 11)}:{random.Next(0, 6)}0 to {random.Next(13, 21)}:{random.Next(0, 6)}0, telephone 972 {random.Next(100, 999)} {random.Next(100, 999)}\n");
        return text.Append("</fetched_page>").ToString();
    }

    public static (string Ask, string Said) Question(int page) => page % 2 == 0
        ? ($"how long is the bridge in {Name(page)}?", Bridge(page).ToString())
        : ($"in which year was the mill in {Name(page)} built?", Mill(page).ToString());
}

/// <summary>
/// The model client with a script in front of it. While the script lasts, each request goes to the server, which writes one
/// token, and the script's call is what the model is taken to have made; after it the model answers for itself.
/// </summary>
internal sealed class Scripted(ILlmClient inner) : ILlmClient
{
    public Queue<LlmToolCall> Script { get; } = new();

    /// <summary>
    /// Whether a summary's own request asks in the words of the one asked for in the conversation: what it keeps and the headings, in place
    /// of OpenCode's template and rules.
    /// </summary>
    public bool OtherWords { get; set; }

    /// <summary>Every request that streamed, oldest first.</summary>
    public List<IReadOnlyList<LlmMessage>> Sent { get; } = [];

    public Task<Result<LlmResponse>> ChatAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null, LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default) => inner.ChatAsync(OtherWords ? Reworded(messages) : messages, tools, options, cancellationToken);

    private static IReadOnlyList<LlmMessage> Reworded(IReadOnlyList<LlmMessage> messages)
    {
        if (messages[0].Content != ConversationCompactor.SummarizerPrompt)
            return messages;
        const string Theirs = ConversationCompactor.Template + "\n\n" + ConversationCompactor.Rules;
        var asked = messages[1].Content;
        if (!asked.Contains(Theirs, StringComparison.Ordinal))
            throw new InvalidOperationException("The summary's request does not hold the words it is to be asked without.");
        return [messages[0], messages[1] with { Content = asked.Replace(Theirs, ConversationCompactor.TemplateThere, StringComparison.Ordinal) }, .. messages.Skip(2)];
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null, LlmRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Sent.Add([.. messages]);
        if (!Script.TryDequeue(out var call))
        {
            await foreach (var chunk in inner.ChatStreamAsync(messages, tools, options, cancellationToken))
                yield return chunk;
            yield break;
        }

        LlmUsage? usage = null;
        await foreach (var chunk in inner.ChatStreamAsync(messages, tools, (options ?? new LlmRequestOptions()) with { MaxTokens = 1 }, cancellationToken))
            usage = chunk.Usage ?? usage;
        yield return new LlmStreamChunk(null, [call], false);
        yield return new LlmStreamChunk(null, null, true, usage);
    }
}

/// <summary>Fetches the villages' pages; everything else finds nothing.</summary>
internal sealed class VillagePages : IToolDispatcher
{
    public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        var url = call.Name.Name == BaseTools.WebFetch ? call.Arg("url") : null;
        var page = Enumerable.Range(0, Villages.Pages).FirstOrDefault(p => Villages.Url(p) == url, -1);
        return Task.FromResult(page >= 0 ? new ToolOutput(Villages.Text(page)) : ToolOutput.Failure("nothing found."));
    }
}
