using System.Net;
using System.Net.Http.Json;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Holdings;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Json = TheKrystalShip.Agent.Contracts.AgentContractsJsonContext;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What is kept of a person, and that it is gone, from every table and from the file itself, once it is erased.</summary>
public class HoldingsTests
{
    private const string Una = "user-1";
    private const string Erasing = "Assistant:Agents:kgsm:EraseDeleted";

    // Words that stand nowhere but in what the tests give: a chat's, a file's, a memory's, its file's, and what is beside them.
    private const string Said = "zanzibarquartz", InFile = "mangroveopal", Kept = "tortuguerojade", InKept = "patagoniaruby", Beside = "svalbardonyx";

    private static HarnessFixture Harness(string? limit = null, bool erases = true) => new(new Dictionary<string, string?>
    {
        [Erasing] = erases ? "true" : "false",
        ["Assistant:Agents:kgsm:PersonBytes"] = limit,
    });

    private static async Task<AttachmentInfo> UploadAsync(HarnessFixture fx, string text, string name = "note.txt")
    {
        using var sent = await fx.Client().PostAsync($"/people/{Una}/attachments?name={name}", new ByteArrayContent(Encoding.UTF8.GetBytes(text)));
        sent.StatusCode.Should().Be(HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        return (await sent.Content.ReadFromJsonAsync(Json.Default.AttachmentInfo))!;
    }

    private static async Task SayAsync(HarnessFixture fx, string hash, string message, string prompt, string conversation = "c1", string agent = "kgsm", string subject = Una, string? file = null)
    {
        await using var stream = await fx.OpenTurnAsync(hash, message, prompt, conversation, agent, r =>
        {
            r.Person = new TurnPerson { Subject = subject, DisplayName = "Una" };
            r.Attachments = file is null ? null : [file];
        });
        await stream.ReadToEndAsync();
    }

    private static async Task<PersonHoldings> HeldAsync(HarnessFixture fx, string agent = "kgsm", string subject = Una) =>
        (await fx.Client(agent).GetFromJsonAsync(HarnessRoutes.Holdings(subject), Json.Default.PersonHoldings))!;

    // A chat with a file, a memory with a file, and one of everything else that is kept of a person.
    private static async Task FillAsync(HarnessFixture fx, string hash)
    {
        var file = await UploadAsync(fx, $"the file says {InFile}");
        await SayAsync(fx, hash, "m1", $"about {Said}", file: file.Id);
        var paper = await UploadAsync(fx, $"the paper says {InKept}", "paper.txt");
        using (var remembered = await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "boiler"), new MemoryWrite { Summary = $"The boiler is {Kept}", Attachments = [paper.Id] }, Json.Default.MemoryWrite))
            remembered.StatusCode.Should().Be(HttpStatusCode.OK, await remembered.Content.ReadAsStringAsync());

        var now = fx.Clock.GetUtcNow();
        await fx.Services.GetRequiredService<IApprovalStore>().SaveAsync("kgsm", Una, "web_search", Beside, Beside, now);
        await fx.Services.GetRequiredService<IImageStore>().SaveAsync("kgsm", Una, $"{Una}:c1", "i1", "{}", "image/png", Encoding.UTF8.GetBytes(Beside), now);
        await fx.Services.GetRequiredService<IMonitorStore>().SaveAsync(new MonitorRecord
        {
            Id = "m_1", Plugin = "kgsm", Subject = Una, ConversationId = "c1", Zone = "UTC", Description = Beside, Prompt = Beside, Source = MonitorSources.Clock,
            Arguments = Profiles.Schema(), CreatedAt = now, ClockKind = ClockKinds.Once, ClockAt = now.AddDays(3), NextAt = now.AddDays(3),
        });
        fx.Services.GetRequiredService<NoticeStore>().Add(
            new Notice { Id = "n_1", Agent = "kgsm", Subject = Una, Kind = "monitor", ConversationId = "c1", TurnId = "t", Outcome = Beside, CreatedAt = now }, announced: true).Should().BeTrue();
    }

    // Every byte of the database, its write-ahead log included.
    private static string FileOf(HarnessFixture fx)
    {
        var bytes = new StringBuilder();
        foreach (var path in Directory.GetFiles(fx.Root, "state.db*"))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var read = new StreamReader(file, Encoding.Latin1);
            bytes.Append(read.ReadToEnd());
        }

        return bytes.ToString();
    }

    [Fact]
    public async Task Every_table_there_is_has_been_decided()
    {
        await using var fx = Harness();
        await FillAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()));

        using var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = command.ExecuteReader();
        var undecided = new List<string>();
        while (reader.Read())
            if (reader.GetString(0) is var table && !HoldingsList.All.Any(h => h.Table.EndsWith('*') ? table.StartsWith(h.Table[..^1], StringComparison.Ordinal) : h.Table == table))
                undecided.Add(table);

        undecided.Should().BeEmpty("HoldingsList says of every table what becomes of it when a person's things are erased");
        HoldingsList.All.Where(h => h.Person is null || h.Conversation is null).Should().OnlyContain(h => !string.IsNullOrEmpty(h.Why));
    }

    [Fact]
    public async Task What_is_kept_is_counted_and_all_of_it_goes_and_nobody_elses()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var other = await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" });
        await FillAsync(fx, hash);
        await SayAsync(fx, hash, "x1", "somebody else's words", subject: "user-10");
        await SayAsync(fx, other, "x2", "the same person elsewhere", agent: "movies");
        using (var called = await fx.Client().PutAsJsonAsync(HarnessRoutes.PersonFact(Una, "name"), new PersonFactWrite { Value = "Una" }, Json.Default.PersonFactWrite))
            called.StatusCode.Should().Be(HttpStatusCode.OK, await called.Content.ReadAsStringAsync());

        // A saved line that waits to be held against the others, as a host with Harness:MemoryChanges writes it.
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")}"))
        {
            connection.Open();
            using var waits = connection.CreateCommand();
            waits.CommandText = $"INSERT INTO memory_changes (person, plugin, memory_key, zone, saved_at) VALUES ('{Una}', 'kgsm', '{Beside}', 'UTC', 0)";
            waits.ExecuteNonQuery();
        }

        var held = await HeldAsync(fx);
        held.Should().BeEquivalentTo(new PersonHoldings { Conversations = 1, Attachments = 2, Memories = 1, MemoryFiles = 1, Monitors = 1 }, o => o.Excluding(h => h.Bytes));
        held.Bytes.Should().BeGreaterThan(0);
        FileOf(fx).Should().ContainAll(Said, InFile, Kept, InKept, Beside);

        using var erased = await fx.Client().DeleteAsync(HarnessRoutes.Holdings(Una));

        (await erased.Content.ReadFromJsonAsync(Json.Default.PersonHoldings)).Should().Be(new PersonHoldings());
        FileOf(fx).Should().NotContainAny(Said, InFile, Kept, InKept, Beside);
        (await HeldAsync(fx, subject: "user-10")).Conversations.Should().Be(1);
        (await HeldAsync(fx, agent: "movies")).Conversations.Should().Be(1);
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Person(Una), Json.Default.PersonProfile))!.Facts.Should().ContainSingle(f => f.Key == "name", "other agents read it");
    }

    [Fact]
    public async Task A_chat_deleted_is_gone_with_its_own_and_what_was_remembered_stays()
    {
        await using var fx = Harness();
        await FillAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()));

        await fx.DeleteConversationAsync(Una, "c1");

        (await HeldAsync(fx)).Should().BeEquivalentTo(new PersonHoldings { Memories = 1, MemoryFiles = 1 }, o => o.Excluding(h => h.Bytes));
        // The upload the paper was kept from was in no chat, and goes a while after by itself.
        FileOf(fx).Should().NotContainAny(Said, InFile).And.ContainAll(Kept, InKept);
        (await fx.Services.GetRequiredService<IApprovalStore>().ListAsync("kgsm", Una)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_chat_deleted_where_nothing_is_erased_stays_for_review()
    {
        await using var fx = Harness(erases: false);
        await SayAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), "m1", $"about {Said}");

        await fx.DeleteConversationAsync(Una, "c1");

        (await HeldAsync(fx)).Conversations.Should().Be(0);
        FileOf(fx).Should().Contain(Said);
    }

    [Fact]
    public async Task A_fork_keeps_the_turns_it_holds_and_the_last_fork_to_go_takes_them()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"first {Said}");
        var through = (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.Default.ConversationHistory))!.Entries[^1].RecordId;
        await SayAsync(fx, hash, "m2", $"after it {Beside}");
        using (var forked = await fx.Client().PostAsJsonAsync(
            HarnessRoutes.Branches(Una, "c1"), new BranchConversationRequest { ConversationId = "b1", ThroughRecordId = through }, Json.Default.BranchConversationRequest))
            forked.EnsureSuccessStatusCode();
        await SayAsync(fx, hash, "m3", "said in the fork", conversation: "b1");

        await fx.DeleteConversationAsync(Una, "c1");

        FileOf(fx).Should().Contain(Said).And.NotContain(Beside, "no fork holds what came after the cut");
        (await HeldAsync(fx)).Conversations.Should().Be(1);
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation(Una, "b1"), Json.Default.ConversationHistory))!.Entries.Should().HaveCount(2);

        await fx.DeleteConversationAsync(Una, "b1");

        FileOf(fx).Should().NotContain(Said);
    }

    [Fact]
    public async Task A_fork_nothing_was_said_in_keeps_nothing_of_a_deleted_chat()
    {
        await using var fx = Harness();
        await SayAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), "m1", $"first {Said}");
        var through = (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.Default.ConversationHistory))!.Entries[^1].RecordId;
        await fx.Client().PostAsJsonAsync(
            HarnessRoutes.Branches(Una, "c1"), new BranchConversationRequest { ConversationId = "b1", ThroughRecordId = through }, Json.Default.BranchConversationRequest);

        await fx.DeleteConversationAsync(Una, "c1");

        FileOf(fx).Should().NotContain(Said);
    }

    [Fact]
    public async Task An_answer_on_its_way_is_stopped_and_writes_nothing_after()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        TaskCompletionSource cancelled = new();
        fx.Scheduler.Enqueue(Steps.Hang(cancelled));
        await using var stream = await fx.OpenTurnAsync(hash, prompt: $"about {Said}");
        await fx.Scheduler.WaitForRequestsAsync(1);

        using var erased = await fx.Client().DeleteAsync(HarnessRoutes.Holdings(Una));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (await erased.Content.ReadFromJsonAsync(Json.Default.PersonHoldings)).Should().Be(new PersonHoldings());
        await fx.Services.GetRequiredService<LocalHarness>().TurnsIdleAsync();
        FileOf(fx).Should().NotContain(Said);
    }

    [Fact]
    public async Task Files_past_the_limit_are_turned_away_and_say_why()
    {
        await using var fx = Harness(limit: "40");
        await UploadAsync(fx, new string('a', 30));

        using var more = await fx.Client().PostAsync($"/people/{Una}/attachments?name=more.txt", new ByteArrayContent(Encoding.UTF8.GetBytes(new string('b', 30))));

        more.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await more.Content.ReadFromJsonAsync(Json.Default.HarnessError))!.Error.Should().Be(HarnessErrors.StorageFull);
        (await HeldAsync(fx)).LimitBytes.Should().Be(40);
    }
}
