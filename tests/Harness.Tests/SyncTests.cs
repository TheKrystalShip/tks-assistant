using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Two harnesses of one person, the server's and a phone's, each with a database and a person of its own, exchanging
/// entries through the sync routes: what each holds after a cursor is written to the other, and each reads it as its
/// own.
/// </summary>
public class SyncTests
{
    private const string ServerPerson = "user-1";
    private const string PhonePerson = "phone-person";
    private const string Phone = "phone-test";
    private const string Plugin = "kgsm";
    private const string Call = """{"name":"terraria-1"}""";

    private static readonly IReadOnlyDictionary<string, string?> OnAPhone =
        new Dictionary<string, string?> { ["Harness:Home"] = Phone };

    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Reading(params string[] groups) => Profiles.Kgsm() with
    {
        PersonGroups = groups,
        PersonFields = [new PersonField { Key = "games", Label = "Plays", Type = PersonFieldTypes.Text }],
    };

    internal static string KeyOf(string person, string conversation) => Uri.EscapeDataString(person) + ":" + conversation;

    /// <summary>One whole sync in one direction: every store, in pages of three, written to the other side.</summary>
    internal static async Task<List<SyncWriteResult>> SyncAsync(HarnessFixture from, string fromPerson, HarnessFixture to, string toPerson)
    {
        var results = new List<SyncWriteResult>();
        using var source = from.Client();
        using var target = to.Client();

        long after = 0;
        bool more;
        do
        {
            var page = (await source.GetFromJsonAsync(HarnessRoutes.Sync(fromPerson, SyncStores.Conversations) + $"?after={after}&limit=3", Json.ConversationSyncPage))!;
            var written = await target.PostAsync(
                HarnessRoutes.Sync(toPerson, SyncStores.Conversations),
                JsonContent.Create(new ConversationSyncPush { Entries = page.Entries, Attachments = page.Attachments }, Json.ConversationSyncPush));
            written.StatusCode.Should().Be(HttpStatusCode.OK);
            results.Add((await written.Content.ReadFromJsonAsync(Json.SyncWriteResult))!);
            (after, more) = (page.Next, page.More);
        }
        while (more);

        foreach (var store in new[] { SyncStores.Memory, SyncStores.Profile })
        {
            var page = (await source.GetFromJsonAsync(HarnessRoutes.Sync(fromPerson, store) + "?after=0", Json.KeyedSyncPage))!;
            var written = await target.PostAsync(
                HarnessRoutes.Sync(toPerson, store), JsonContent.Create(new KeyedSyncPush { Entries = page.Entries }, Json.KeyedSyncPush));
            written.StatusCode.Should().Be(HttpStatusCode.OK);
            results.Add((await written.Content.ReadFromJsonAsync(Json.SyncWriteResult))!);
        }

        var approvals = (await source.GetFromJsonAsync(HarnessRoutes.Sync(fromPerson, SyncStores.Approvals) + "?after=0", Json.ApprovalSyncPage))!;
        var pushed = await target.PostAsync(
            HarnessRoutes.Sync(toPerson, SyncStores.Approvals), JsonContent.Create(new ApprovalSyncPush { Entries = approvals.Entries }, Json.ApprovalSyncPush));
        pushed.StatusCode.Should().Be(HttpStatusCode.OK);
        results.Add((await pushed.Content.ReadFromJsonAsync(Json.SyncWriteResult))!);
        return results;
    }

    private static async Task SpeakAsync(HarnessFixture fx, string hash, string person, string conversation, string messageId, string prompt = "hello")
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId, prompt, conversation, shape: r => r.Person = new TurnPerson { Subject = person, DisplayName = "P" });
        await stream.ReadToEndAsync();
    }

    private static async Task ToolTurnAsync(HarnessFixture fx, string hash, string person, string conversation, string messageId)
    {
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId, "how is terraria", conversation, shape: r => r.Person = new TurnPerson { Subject = person, DisplayName = "P" });
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        fx.Scheduler.Enqueue(Steps.Say("It is running."));
        (await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "running" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await stream.ReadToEndAsync();
    }

    private static async Task<string> ReplayAsync(HarnessFixture fx, string person, string conversation) =>
        JsonSerializer.Serialize(await fx.Services.GetRequiredService<IConversationStore>()
            .GetModelContextAsync(Plugin, KeyOf(person, conversation)));

    [Fact]
    public async Task A_conversation_with_a_tool_step_a_checkpoint_and_a_hide_replays_the_same_on_the_phone_and_moves_there()
    {
        await using var server = new HarnessFixture();
        await using var phone = new HarnessFixture(OnAPhone);
        var serverHash = await server.RegisterAsync(Reading());
        var phoneHash = await phone.RegisterAsync(Reading());
        await ToolTurnAsync(server, serverHash, ServerPerson, "c1", "m1");
        await SpeakAsync(server, serverHash, ServerPerson, "c1", "m2", "and now?");
        var store = server.Services.GetRequiredService<IConversationStore>();
        var first = (await store.GetHistoryAsync(Plugin, KeyOf(ServerPerson, "c1"))).First(e => e.Turn is not null).Id;
        await store.AddCheckpointAsync(Plugin, KeyOf(ServerPerson, "c1"), "folded", first);

        var results = await SyncAsync(server, ServerPerson, phone, PhonePerson);

        results.Sum(r => r.Added).Should().BeGreaterThan(4);
        results.SelectMany(r => r.Missing.Concat(r.Invalid)).Should().BeEmpty();
        (await ReplayAsync(phone, PhonePerson, "c1")).Should().Be(await ReplayAsync(server, ServerPerson, "c1"));

        // The phone sees where the conversation lives, refuses a turn on it, and takes it with a move.
        using var client = phone.Client();
        var list = await client.GetFromJsonAsync(HarnessRoutes.Conversations(PhonePerson), Json.ConversationList);
        list!.Conversations.Should().ContainSingle().Which.Home.Should().Be("server");
        phone.Scheduler.Enqueue(Steps.Say("never"));
        await using (var refused = await phone.OpenTurnAsync(phoneHash, "p1", "hi", "c1", shape: r => r.Person = new TurnPerson { Subject = PhonePerson, DisplayName = "P" }))
            refused.Status.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsync(HarnessRoutes.Move(PhonePerson, "c1"), new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.OK);
        await SpeakAsync(phone, phoneHash, PhonePerson, "c1", "p2", "from the phone");

        // Back on the server, the phone's turn and the move are in the history, and the server refuses a turn.
        await SyncAsync(phone, PhonePerson, server, ServerPerson);
        using var serverClient = server.Client();
        var history = (await serverClient.GetFromJsonAsync(HarnessRoutes.Conversation(ServerPerson, "c1"), Json.ConversationHistory))!;
        history.Home.Should().Be(Phone);
        history.Entries.Select(e => e.Turn?.Prompt).Should().Contain("from the phone");
        await using (var elsewhere = await server.OpenTurnAsync(serverHash, "m3", "again", "c1"))
        {
            elsewhere.Status.Should().Be(HttpStatusCode.Conflict);
            (await elsewhere.Response.Content.ReadFromJsonAsync(Json.HarnessError))!.Home.Should().Be(Phone);
        }

        // A hide on the phone hides it on the server.
        (await client.DeleteAsync(HarnessRoutes.Conversation(PhonePerson, "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await SyncAsync(phone, PhonePerson, server, ServerPerson);
        (await serverClient.GetFromJsonAsync(HarnessRoutes.Conversations(ServerPerson), Json.ConversationList))!.Conversations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_conversation_that_never_named_a_home_is_stamped_with_the_readers_before_it_is_sent()
    {
        await using var server = new HarnessFixture();
        var store = server.Services.GetRequiredService<IConversationStore>();
        await server.RegisterAsync(Reading());
        await store.AppendTurnAsync(Plugin, new Llm.Models.ConversationTurnRecord
        {
            ConversationId = KeyOf(ServerPerson, "old"), StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "before homes", SystemPromptHash = "h", Tools = [], Iterations = 1, Outcome = Llm.Models.TurnOutcome.Ok, Think = false, Final = "yes",
        });
        (await store.GetHomeAsync(Plugin, KeyOf(ServerPerson, "old"))).Should().BeNull();

        using var client = server.Client();
        var page = (await client.GetFromJsonAsync(HarnessRoutes.Sync(ServerPerson, SyncStores.Conversations), Json.ConversationSyncPage))!;

        page.Entries.Select(e => e.Kind).Should().Contain("moved").And.Contain("turn");
        (await store.GetHomeAsync(Plugin, KeyOf(ServerPerson, "old"))).Should().Be("server");
    }

    [Fact]
    public async Task The_profile_syncs_the_base_fields_and_the_plugins_own_and_never_a_device_only_field_or_another_plugins()
    {
        await using var server = new HarnessFixture();
        await using var phone = new HarnessFixture(OnAPhone);
        await server.RegisterAsync(Reading("health"));
        await phone.RegisterAsync(Reading("health"));
        await server.RegisterAsync(new PluginProfile
        {
            Id = "movies", Version = "1", PromptAppendix = "Films.", Tools = [],
            PersonFields = [new PersonField { Key = "genre", Label = "Genre", Type = PersonFieldTypes.Text }],
        }, HarnessFixture.MoviesKey);
        foreach (var (key, value, plugin) in new[]
        {
            ("name", "Una", HarnessFixture.KgsmKey), ("diet", "vegetarian", HarnessFixture.KgsmKey),
            ("games", "Terraria", HarnessFixture.KgsmKey), ("genre", "noir", HarnessFixture.MoviesKey),
        })
        {
            using var writer = server.Client(plugin);
            (await writer.PutAsJsonAsync(HarnessRoutes.PersonFact(ServerPerson, key), new PersonFactWrite { Value = value }, Json.PersonFactWrite))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var source = server.Client();
        var page = (await source.GetFromJsonAsync(HarnessRoutes.Sync(ServerPerson, SyncStores.Profile), Json.KeyedSyncPage))!;
        page.Entries.Select(e => e.Key).Should().BeEquivalentTo("name", "kgsm.games");

        var results = await SyncAsync(server, ServerPerson, phone, PhonePerson);
        results.Sum(r => r.Rejected).Should().Be(0);
        using var target = phone.Client();
        var read = (await target.GetFromJsonAsync(HarnessRoutes.Person(PhonePerson), Json.PersonProfile))!;
        read.Facts.Select(f => f.Key).Should().BeEquivalentTo("name", "games");

        // A device-only entry sent to a harness is not written, whatever its hash.
        var smuggled = new KeyedSyncPush { Entries = [page.Entries[0] with { Key = "diet" }, page.Entries[0] with { Key = "movies.genre" }] };
        var refused = await (await target.PostAsync(HarnessRoutes.Sync(PhonePerson, SyncStores.Profile), JsonContent.Create(smuggled, Json.KeyedSyncPush)))
            .Content.ReadFromJsonAsync(Json.SyncWriteResult);
        (refused!.Added, refused.Rejected).Should().Be((0, 2));
    }

    [Fact]
    public async Task Memory_written_on_each_side_converges_on_the_newest_by_the_writers_clock_and_a_resend_changes_nothing()
    {
        await using var server = new HarnessFixture();
        await using var phone = new HarnessFixture(OnAPhone);
        await server.RegisterAsync(Reading());
        await phone.RegisterAsync(Reading());
        async Task Remember(HarnessFixture fx, string person, string key, string summary)
        {
            using var client = fx.Client();
            (await client.PutAsJsonAsync(HarnessRoutes.Memory(person, key), new MemoryWrite { Summary = summary }, Json.MemoryWrite))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await Remember(server, ServerPerson, "drink", "likes tea");
        await Remember(server, ServerPerson, "pet", "has a cat");
        await Task.Delay(5);
        await Remember(phone, PhonePerson, "drink", "likes coffee");
        await Remember(phone, PhonePerson, "car", "drives a van");

        await SyncAsync(server, ServerPerson, phone, PhonePerson);
        await SyncAsync(phone, PhonePerson, server, ServerPerson);

        foreach (var (fx, person) in new[] { (server, ServerPerson), (phone, PhonePerson) })
        {
            using var client = fx.Client();
            var memories = (await client.GetFromJsonAsync(HarnessRoutes.Memories(person), Json.MemoryList))!.Memories;
            memories.ToDictionary(m => m.Key, m => m.Summary).Should().BeEquivalentTo(
                new Dictionary<string, string> { ["drink"] = "likes coffee", ["pet"] = "has a cat", ["car"] = "drives a van" });
        }

        var again = await SyncAsync(server, ServerPerson, phone, PhonePerson);
        again.Sum(r => r.Added).Should().Be(0);
    }

    [Fact]
    public async Task An_approval_granted_on_one_side_and_removed_on_the_other_is_removed_on_both()
    {
        await using var server = new HarnessFixture();
        await using var phone = new HarnessFixture(OnAPhone);
        await server.RegisterAsync(Reading());
        await phone.RegisterAsync(Reading());
        var approvals = server.Services.GetRequiredService<IApprovalStore>();
        var granted = await approvals.SaveAsync(Plugin, ServerPerson, "restart_server", "terraria-1", "Restart terraria", DateTimeOffset.UtcNow);

        await SyncAsync(server, ServerPerson, phone, PhonePerson);
        using var phoneClient = phone.Client();
        (await phoneClient.GetFromJsonAsync(HarnessRoutes.Permissions(PhonePerson), Json.PermissionList))!.Approvals
            .Should().ContainSingle().Which.Id.Should().Be(granted.Id);

        (await phoneClient.DeleteAsync(HarnessRoutes.Approval(PhonePerson, granted.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await SyncAsync(phone, PhonePerson, server, ServerPerson);

        using var serverClient = server.Client();
        (await serverClient.GetFromJsonAsync(HarnessRoutes.Permissions(ServerPerson), Json.PermissionList))!.Approvals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_read_after_a_negative_cursor_is_refused()
    {
        await using var server = new HarnessFixture();
        using var client = server.Client();

        var response = await client.GetAsync(HarnessRoutes.Sync(ServerPerson, SyncStores.Memory) + "?after=-1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
