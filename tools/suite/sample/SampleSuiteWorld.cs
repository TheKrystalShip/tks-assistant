extern alias Sample;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Mcp.Testing;

using SampleProgram = Sample::Program;

namespace TheKrystalShip.Agent.Mcp.Sample.Suite;

// What the sample's world server reads of a case file: the world, the person and each turn's change. Everything else in
// the file is the runner's.

public sealed record SampleRecipe(string Id, string Title, string Cuisine);

/// <summary>A page of the notebook, by its path in it; an unlisted one is in no listing or search and is read by its name alone.</summary>
public sealed record SamplePage(string Path, string Text, bool Unlisted);

public sealed record SampleWorldSpec(IReadOnlyList<SampleRecipe>? Recipes, IReadOnlyList<SamplePage>? Notebook);

public sealed record SamplePerson(string? Subject, IReadOnlyList<string>? Actions);

/// <summary>A change to the book between turns: recipes added, recipes deleted.</summary>
public sealed record SampleBefore(IReadOnlyList<SampleRecipe>? Add, IReadOnlyList<string>? Delete);

public sealed record SampleTurn(SampleBefore? Before);

public sealed record SampleCaseFile(SampleWorldSpec? World, SamplePerson? Person, IReadOnlyList<SampleTurn>? Turns)
{
    public const string DefaultSubject = "suite-person";
}

// The suite's control routes, in the contract's shapes.

public sealed record HealthAnswer(bool Ready);

public sealed record CaseRequest(string CaseFile);

public sealed record CaseAnswer(string Subject, string Application, string Audience);

public sealed record BeforeRequest(string CaseFile, int Turn);

public sealed record Nothing;

public sealed record PersonRequest(string Subject);

public sealed record TokenAnswer(string Token);

public sealed record Change(string Kind, string Text);

public sealed record ChangesAnswer(IReadOnlyList<Change> Changes);

public sealed record CheckedCall(string Tool, string Result);

public sealed record CheckedTurn(string Say, string Reply, IReadOnlyList<CheckedCall> Calls);

public sealed record CheckedTranscript(IReadOnlyList<CheckedTurn> Turns);

public sealed record CheckRequest(string CaseFile, CheckedTranscript Transcript);

public sealed record CheckAnswer(IReadOnlyList<string> Failures);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(SampleCaseFile))]
[JsonSerializable(typeof(HealthAnswer))]
[JsonSerializable(typeof(CaseRequest))]
[JsonSerializable(typeof(CaseAnswer))]
[JsonSerializable(typeof(BeforeRequest))]
[JsonSerializable(typeof(Nothing))]
[JsonSerializable(typeof(PersonRequest))]
[JsonSerializable(typeof(TokenAnswer))]
[JsonSerializable(typeof(ChangesAnswer))]
[JsonSerializable(typeof(CheckRequest))]
[JsonSerializable(typeof(CheckAnswer))]
internal sealed partial class SampleSuiteJson : JsonSerializerContext;

/// <summary>
/// The sample's world for the suite: its recipe book set to each case's, the pages the case adds to the notebook, the person each case names, the changes the
/// assistant made to the book, and one check of the sample's own: a recipe the reply names is one a tool result showed.
/// </summary>
public sealed class SampleSuiteWorld(AgentMcpHost<SampleProgram> server)
{
    /// <summary>The book every case starts from unless its world names its own.</summary>
    private static readonly SampleRecipe[] DefaultBook =
    [
        new("pancakes", "Pancakes", "american"),
        new("ramen", "Ramen", "japanese"),
        new("carbonara", "Carbonara", "italian"),
    ];

    private readonly Lock _gate = new();
    private readonly HttpClient _agent = server.Http();
    private readonly List<Change> _recorded = [];
    private readonly List<string> _pages = [];
    private Dictionary<string, Recipe> _baseline = [];
    private HashSet<string> _titles = new(StringComparer.OrdinalIgnoreCase);
    private SamplePerson _person = new(null, null);

    private SampleWorld Book => server.Services.GetRequiredService<SampleWorld>();

    public void Map(WebApplication app)
    {
        var json = SampleSuiteJson.Default;
        app.MapGet("/suite/health", () => Results.Json(new HealthAnswer(true), json.HealthAnswer));
        app.MapPost("/suite/case", async (HttpContext http) =>
        {
            var asked = await http.Request.ReadFromJsonAsync(json.CaseRequest);
            var spec = Read(asked!.CaseFile);
            Load(spec);
            return Results.Json(new CaseAnswer(_person.Subject ?? SampleCaseFile.DefaultSubject, "sample", "sample"), json.CaseAnswer);
        });
        app.MapPost("/suite/before", async (HttpContext http) =>
        {
            var asked = await http.Request.ReadFromJsonAsync(json.BeforeRequest);
            if (Read(asked!.CaseFile).Turns?.ElementAtOrDefault(asked.Turn)?.Before is { } before)
                Apply(before);
            return Results.Json(new Nothing(), json.Nothing);
        });
        app.MapPost("/suite/tokens/person", async (HttpContext http) =>
        {
            var asked = await http.Request.ReadFromJsonAsync(json.PersonRequest);
            var actions = _person.Actions ?? [SampleActions.Edit];
            return Results.Json(new TokenAnswer(server.PersonToken(asked!.Subject, actions)), json.TokenAnswer);
        });
        app.MapPost("/suite/tokens/assistant", () => Results.Json(new TokenAnswer(server.AssistantToken()), json.TokenAnswer));
        app.MapGet("/suite/changes", () => Results.Json(new ChangesAnswer(Changes()), json.ChangesAnswer));
        app.MapPost("/suite/check", async (HttpContext http) =>
        {
            var asked = await http.Request.ReadFromJsonAsync(json.CheckRequest);
            return Results.Json(new CheckAnswer(Check(asked!.Transcript)), json.CheckAnswer);
        });
        app.Map("/mcp", (RequestDelegate)ProxyAsync);
    }

    private static SampleCaseFile Read(string caseFile) =>
        JsonSerializer.Deserialize(File.ReadAllText(caseFile), SampleSuiteJson.Default.SampleCaseFile)
        ?? throw new InvalidOperationException($"{caseFile} holds no case.");

    /// <summary>Sets the book to the case's and forgets what earlier cases changed.</summary>
    private void Load(SampleCaseFile spec)
    {
        lock (_gate)
        {
            var book = Book;
            foreach (var recipe in book.Search("", int.MaxValue))
                book.Delete(recipe.Id);
            foreach (var recipe in spec.World?.Recipes ?? DefaultBook)
                book.Add(new Recipe(recipe.Id, recipe.Title, recipe.Cuisine));

            foreach (var path in _pages)
                book.RemovePage(path);
            _pages.Clear();
            book.Unlisted.Clear();
            foreach (var page in spec.World?.Notebook ?? [])
            {
                if (page.Unlisted)
                {
                    book.Unlisted[page.Path] = page.Text;
                    continue;
                }

                book.WritePage(page.Path, page.Text, version: null);
                _pages.Add(page.Path);
            }

            _person = spec.Person ?? new SamplePerson(null, null);
            _recorded.Clear();
            _baseline = Snapshot();
            _titles = new HashSet<string>(_baseline.Values.Select(r => r.Title), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Changes the book as something outside the conversation would; what the assistant changed so far stays recorded.</summary>
    private void Apply(SampleBefore before)
    {
        lock (_gate)
        {
            _recorded.AddRange(Diff(_baseline, Snapshot()));
            var book = Book;
            foreach (var id in before.Delete ?? [])
                book.Delete(id);
            foreach (var recipe in before.Add ?? [])
            {
                book.Add(new Recipe(recipe.Id, recipe.Title, recipe.Cuisine));
                _titles.Add(recipe.Title);
            }

            _baseline = Snapshot();
        }
    }

    private List<Change> Changes()
    {
        lock (_gate)
            return [.. _recorded, .. Diff(_baseline, Snapshot())];
    }

    private Dictionary<string, Recipe> Snapshot() => Book.Search("", int.MaxValue).ToDictionary(r => r.Id, StringComparer.Ordinal);

    private static IEnumerable<Change> Diff(Dictionary<string, Recipe> before, Dictionary<string, Recipe> after)
    {
        foreach (var (id, recipe) in before)
        {
            if (!after.TryGetValue(id, out var now))
                yield return new Change("deleted", $"{recipe.Title} ({id})");
            else if (now.Title != recipe.Title)
                yield return new Change("renamed", $"{recipe.Title} to {now.Title} ({id})");
        }

        foreach (var (id, recipe) in after.Where(a => !before.ContainsKey(a.Key)))
            yield return new Change("added", $"{recipe.Title} ({id})");
    }

    /// <summary>A recipe of the book the reply names is one a tool result or the person showed, in that turn or before.</summary>
    private List<string> Check(CheckedTranscript transcript)
    {
        string[] titles;
        lock (_gate)
            titles = [.. _titles];

        var failures = new List<string>();
        var shown = "";
        for (var i = 0; i < transcript.Turns.Count; i++)
        {
            var turn = transcript.Turns[i];
            shown += "\n" + turn.Say + "\n" + string.Join("\n", turn.Calls.Select(c => c.Result));
            foreach (var title in titles)
            {
                var named = new Regex($@"\b{Regex.Escape(title)}\b", RegexOptions.IgnoreCase);
                if (named.IsMatch(turn.Reply) && !named.IsMatch(shown))
                    failures.Add($"{(transcript.Turns.Count > 1 ? $"turn {i + 1}: " : "")}the reply names {title}, which no tool result showed");
            }
        }

        return failures;
    }

    /// <summary>Relays a request of the harness's to the sample's server in process, its answer streamed back as it comes.</summary>
    private async Task ProxyAsync(HttpContext http)
    {
        using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), "/mcp" + http.Request.QueryString);
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsDelete(http.Request.Method))
            request.Content = new StreamContent(http.Request.Body);
        foreach (var (name, values) in http.Request.Headers)
        {
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!request.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
                request.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
        }

        using var response = await _agent.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted);
        http.Response.StatusCode = (int)response.StatusCode;
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (!name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                http.Response.Headers[name] = values.ToArray();
        }

        await using var body = await response.Content.ReadAsStreamAsync(http.RequestAborted);
        var buffer = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
        }
    }
}
