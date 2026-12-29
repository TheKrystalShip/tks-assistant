using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Memory;

using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The folders a person gave the assistant on their own computer: what stands beside a message, what recall finds, and who begins the indexing.</summary>
public sealed class PersonFilesTests : IDisposable
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "person-files-" + Guid.NewGuid().ToString("N"));

    public PersonFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    // Places a text by the topics it names, and can be away as a model that is not loaded is.
    private sealed class Topics(params string[] topics) : ITextEmbedder
    {
        public volatile bool Away;
        public int Documents;

        public string? Model => "embeddinggemma-2-topics";

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            if (Away)
                return Task.FromResult<IReadOnlyList<float[]>?>(null);
            if (priority == EmbeddingPriority.Document)
                Interlocked.Add(ref Documents, texts.Count);
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(Vector)]);
        }

        private float[] Vector(string text)
        {
            var vector = new float[768];
            for (var i = 0; i < topics.Length; i++)
                vector[i] = text.Contains(topics[i], StringComparison.OrdinalIgnoreCase) ? 1f : 0f;
            if (vector.All(v => v == 0f))
                vector[topics.Length] = 1f;
            var norm = MathF.Sqrt(vector.Sum(v => v * v));
            return [.. vector.Select(v => v / norm)];
        }
    }

    private static HarnessFixture Harness(Topics topics, int atOnce = 50) => new(
        new Dictionary<string, string?> { ["Harness:PersonFiles"] = "true", ["Harness:PersonFilesAtOnce"] = $"{atOnce}", ["Harness:KnowledgeMatchFloor"] = "0.72" },
        configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(topics);
        });

    private async Task GiveAsync(HarnessFixture fx)
    {
        using var client = fx.OperatorClient();
        (await client.PostAsJsonAsync(HarnessRoutes.KnowledgeDirectories, new KnowledgeDirectoryAdd { Path = _folder }, Json.KnowledgeDirectoryAdd)).EnsureSuccessStatusCode();
        await fx.RunKnowledgeAsync();
    }

    private static async Task<KnowledgeFiles> StandingAsync(HarnessFixture fx)
    {
        using var client = fx.OperatorClient();
        return (await client.GetFromJsonAsync(HarnessRoutes.KnowledgeFilesPath, Json.KnowledgeFiles))!;
    }

    private static async Task<(string Prompt, AcpToldTurn Turn)> AskAsync(HarnessFixture fx, string prompt, params ModelStep[] steps)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        if (steps.Length > 0)
            fx.Scheduler.Enqueue(steps);
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await fx.OpenTurnAsync(hash, messageId: id, prompt: prompt, conversation: "c-" + id);
        var told = await stream.EndedAsync();
        return (string.Join('\n', fx.Scheduler.Requests.Last().Messages.Select(m => m.Content)), told);
    }

    [Fact]
    public async Task A_passage_stands_beside_the_message_it_fits_under_the_path_the_system_knows_and_beside_no_other()
    {
        var topics = new Topics("insurance", "bread");
        await using var fx = Harness(topics);
        var policy = Write("scan_0043.txt", "Your car insurance ends on 2 March 2027.");
        Write("insurance.jpg", "a photo, which a message that has its name in it is not shown");
        await GiveAsync(fx);

        var (asked, _) = await AskAsync(fx, "When does my insurance end?");
        var (other, _) = await AskAsync(fx, "Pause the music");

        asked.Should().Contain($"({policy})").And.Contain("2 March 2027").And.Contain("the person's own files");
        asked.Should().NotContain("/knowledge/").And.NotContain("insurance.jpg");
        other.Should().NotContain(policy).And.NotContain("own files");
    }

    [Fact]
    public async Task How_near_a_passage_has_to_come_is_set_while_the_harness_runs()
    {
        await using var fx = Harness(new Topics("insurance", "car", "bread"));
        var policy = Write("scan_0043.txt", "Your car insurance ends on 2 March 2027.");
        await GiveAsync(fx);
        using var client = fx.OperatorClient();

        // One of the passage's two topics is asked for, which is a likeness of 0.707.
        var (before, _) = await AskAsync(fx, "When does my insurance end?");
        var set = await client.PutAsJsonAsync(HarnessRoutes.KnowledgeMatchPath, new KnowledgeMatch { Floor = 0.6 }, Json.KnowledgeMatch);
        var (after, _) = await AskAsync(fx, "When does my insurance end?");
        var refused = await client.PutAsJsonAsync(HarnessRoutes.KnowledgeMatchPath, new KnowledgeMatch { Floor = 7 }, Json.KnowledgeMatch);

        before.Should().NotContain(policy);
        set.StatusCode.Should().Be(HttpStatusCode.NoContent);
        after.Should().Contain(policy);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Recall_names_the_files_that_may_fit_by_their_paths_a_photo_by_its_name_and_read_takes_such_a_path()
    {
        await using var fx = Harness(new Topics("insurance", "bread"));
        var policy = Write("scan_0043.txt", "Your car insurance ends on 2 March 2027.");
        var photo = Write("lighthouse.jpg", "no text");
        await GiveAsync(fx);

        var (found, _) = await AskAsync(fx, "x", Steps.Call(("recall", """{"query":"car insurance"}""")), Steps.Say("Done."));
        var (named, _) = await AskAsync(fx, "x", Steps.Call(("recall", """{"query":"the lighthouse"}""")), Steps.Say("Done."));
        var (read, _) = await AskAsync(fx, "x", Steps.Call(("read", $$"""{"path":"{{policy}}"}""")), Steps.Say("Done."));

        found.Should().Contain($"- {policy} (changed ").And.Contain("2 March 2027");
        named.Should().Contain($"- {photo} (changed ");
        read.Should().Contain("2 March 2027").And.NotContain("/knowledge/dir-");
    }

    [Fact]
    public async Task A_few_passages_get_their_vectors_by_themselves_and_more_wait_until_the_person_asks()
    {
        var topics = new Topics("insurance") { Away = true };
        await using var fx = Harness(topics, atOnce: 2);
        for (var i = 0; i < 4; i++)
            Write($"{i}.txt", $"text {i}");
        Write("locked.docx", "broken");
        await GiveAsync(fx);
        topics.Away = false;
        await fx.RunKnowledgeAsync();
        var before = await StandingAsync(fx);

        using var client = fx.OperatorClient();
        (await client.PostAsync(HarnessRoutes.KnowledgeIndexPath, null)).EnsureSuccessStatusCode();
        KnowledgeFiles after;
        do
            after = await StandingAsync(fx);
        while (after.Index!.Running);
        Write("5.txt", "one more");
        await fx.RunKnowledgeAsync();
        var then = await StandingAsync(fx);

        (before.Files, before.WithText, before.Waiting, before.WaitingPassages, before.Index).Should().Be((5, 4, 4, 4, null));
        before.Unread.Should().ContainSingle().Which.Should().Be(new KnowledgeFilesUnread { Path = Path.Combine(_folder, "locked.docx"), Why = "damaged" });
        before.Folders.Should().ContainSingle().Which.Path.Should().Be(_folder);
        (after.Waiting, after.Index.Of, after.Index.Done, after.Index.Problem).Should().Be((0, 4, 4, null));
        (then.WithText, then.Waiting).Should().Be((5, 0));
        topics.Documents.Should().Be(5);
    }

    [Fact]
    public async Task A_run_is_stopped_with_what_it_did_kept_and_a_host_with_no_persons_files_begins_none()
    {
        var topics = new Topics("insurance") { Away = true };
        await using var fx = Harness(topics, atOnce: 0);
        Write("a.txt", "text");
        await GiveAsync(fx);
        using var client = fx.OperatorClient();

        (await client.PostAsync(HarnessRoutes.KnowledgeIndexPath, null)).EnsureSuccessStatusCode();
        var stopped = await (await client.DeleteAsync(HarnessRoutes.KnowledgeIndexPath)).Content.ReadFromJsonAsync(Json.KnowledgeFiles);
        await using var host = new HarnessFixture();
        using var operators = host.OperatorClient();
        var refused = await operators.PostAsync(HarnessRoutes.KnowledgeIndexPath, null);

        (stopped!.Index!.Running, stopped.Index.Problem, stopped.Waiting).Should().Be((false, null, 1));
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_folders_are_read_as_soon_as_their_agent_is_there()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:PersonFiles"] = "true", ["Harness:KnowledgeReadInterval"] = "0" });
        var knowledge = fx.Services.GetRequiredService<AgentKnowledge>();
        while (await knowledge.WaitAsync(TimeSpan.Zero, CancellationToken.None))
        {
        }

        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));

        (await knowledge.WaitAsync(TimeSpan.Zero, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_folder_is_watched_from_the_first_pass_until_it_is_taken_away()
    {
        await using var fx = Harness(new Topics("insurance"));
        await GiveAsync(fx);
        var knowledge = fx.Services.GetRequiredService<AgentKnowledge>();
        using var watch = new FolderWatch(fx.Services.GetRequiredService<EmbeddingEngine>(), knowledge);
        watch.Follow();
        while (await knowledge.WaitAsync(TimeSpan.Zero, CancellationToken.None))
        {
        }

        Write("new.txt", "text");
        var woken = await knowledge.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        woken.Should().BeTrue();
        KnowledgeSweep.Rest(TimeSpan.FromMilliseconds(100)).Should().Be(TimeSpan.FromSeconds(5));
        KnowledgeSweep.Rest(TimeSpan.FromSeconds(2)).Should().Be(TimeSpan.FromSeconds(20));
        KnowledgeSweep.Rest(TimeSpan.FromMinutes(5)).Should().Be(TimeSpan.FromSeconds(30));
    }
}
