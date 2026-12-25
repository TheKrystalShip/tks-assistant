using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Notices;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The pages of a person's memory: what <c>keep</c> puts on one and refuses, what a reading adds to it, and what is told of a cover that
/// ends. The clock stands at 2026-10-09 14:03 UTC.
/// </summary>
public class PageTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static readonly PluginProfile Keeping = Profiles.Kgsm() with
    {
        Skills = [new ProfileSkill { Name = "papers", Description = "Keep a paper.", Body = "Keep it.", AllowedTools = ["keep"] }],
    };

    private static readonly PageScope Here = new("kgsm", Una, "c1", TimeZoneInfo.Utc, null);

    private static PageAddition Add(string text = "Bought at MediaMarkt on 2025-03-14 for 549.00 EUR.", string? title = "Bosch dishwasher",
        string? attachment = null, string? to = null, string? covered = null) => new(title, text, attachment, to, covered);

    private static ConversationFile File(string name, byte[]? bytes = null, string kind = TurnAttachment.Image, bool now = true) => new(
        name,
        new StoredAttachment(
            new TurnAttachment { Id = "a_" + name, Kind = kind, Name = name, MimeType = "image/png", Size = bytes?.Length ?? 3 }, Una, "c1",
            bytes ?? [1, 2, (byte)name.Length, .. System.Text.Encoding.UTF8.GetBytes(name)]),
        now);

    private static PageBook Book(HarnessFixture fx) => fx.Services.GetRequiredService<PageBook>();

    // The call names the one file given, as the model does.
    private static PageAddition Naming(PageAddition what, ConversationFile[] files) =>
        what.Attachment is null && files is [var one] ? what with { Attachment = one.Name } : what;

    private static async Task<MemoryRecord> KeepAsync(HarnessFixture fx, PageAddition what, params ConversationFile[] files)
    {
        var kept = await Book(fx).KeepAsync(Here, Naming(what, files), files, CancellationToken.None);
        kept.Refusal.Should().BeNull();
        return kept.Value!.Page;
    }

    private static async Task<string> RefusedAsync(HarnessFixture fx, PageAddition what, params ConversationFile[] files)
    {
        var kept = await Book(fx).KeepAsync(Here, Naming(what, files), files, CancellationToken.None);
        kept.Value.Should().BeNull();
        return kept.Refusal!.Message!;
    }

    private static Task<IReadOnlyList<MemoryRecord>> ListAsync(HarnessFixture fx) =>
        fx.Services.GetRequiredService<IMemoryStore>().ListAsync(Una, "kgsm");

    [Fact]
    public async Task The_model_keeps_an_attached_paper_through_the_skill_that_lists_the_tool()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping);
        using var client = fx.Client();
        var uploaded = await client.PostAsync($"/people/{Una}/attachments?name=receipt.png", new ByteArrayContent(Png));
        var id = (await uploaded.Content.ReadFromJsonAsync(Json.AttachmentInfo))!.Id;
        const string Kept = """{"title":"Bosch dishwasher","text":"Total 549.00 EUR","attachment":"/conversation/attachments/receipt.png","covered_until":"3 years after 2025-03-14"}""";
        fx.Scheduler.Enqueue(
            Steps.LoadSkill("papers"), Steps.Call(("keep", Kept)),
            Steps.Say("TOTAL 549,00\nIt is: a receipt."), Steps.Say("Total: 549,00"), Steps.Say("Total: 549,00"), Steps.Say("Total: 549,00"),
            Steps.Say("Kept."));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [id]);
        var frames = await stream.ReadToEndAsync();

        var card = frames.Single(f => f.Type == "tool.success" && f.Data.TryGetProperty("card", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object)
            .Data.GetProperty("card");
        (card.GetProperty("kind").GetString(), card.GetProperty("action").GetString(), card.GetProperty("summary").GetString())
            .Should().Be(("memory", "remembered", "Bosch dishwasher"));
        var page = (await ListAsync(fx)).Should().ContainSingle().Subject;
        page.Page.Should().BeTrue();
        page.Always.Should().BeFalse("a page is found when it is needed, not read on every turn");
        page.Body.Should().Be(
            "Added on 2026-10-09:\nTotal 549.00 EUR\nCovered until 2028-03-14 (3 years after 2025-03-14).\nKept with it: receipt.png.\n\n"
            + "Read from receipt.png:\na receipt.\nTOTAL 549,00");
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().NotContain("UNSURE");
        page.Until.Should().BeNull("the end of a cover is not the end of the page");
        (await fx.Services.GetRequiredService<IMemoryStore>().ReadFileAsync(Una, "kgsm", page.Key, page.Files!.Single().Id)).Should().Equal(Png);
    }

    [Fact]
    public async Task A_paper_said_to_be_kept_with_nothing_called_is_sent_back_to_be_kept()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping with { Tools = [] });
        fx.Scheduler.Enqueue(
            Steps.Say("I've saved the receipt for your Bosch dishwasher."),
            Steps.LoadSkill("papers"), Steps.Call(("keep", """{"title":"Bosch dishwasher","text":"Total 549.00 EUR"}""")), Steps.Say("Kept now."));

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        (await ListAsync(fx)).Should().ContainSingle(m => m.Summary == "Bosch dishwasher");
    }

    [Fact]
    public async Task An_agent_with_no_skill_that_lists_it_is_not_offered_it()
    {
        await using var fx = new HarnessFixture();
        var plain = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hi."));
        await using (var stream = await fx.OpenTurnAsync(plain))
            await stream.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Tools!.Select(t => t.Name).Should().NotContain("keep");

        var keeping = await fx.RegisterAsync(Keeping);
        fx.Scheduler.Enqueue(Steps.Say("Hi."));
        await using (var stream = await fx.OpenTurnAsync(keeping, messageId: "m2", conversation: "c2"))
            await stream.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Tools!.Select(t => t.Name).Should().Contain("keep");
    }

    [Fact]
    public async Task What_is_added_goes_under_what_stands_and_changes_none_of_it()
    {
        await using var fx = new HarnessFixture();
        var first = await KeepAsync(fx, Add(), File("receipt.png"));

        var second = await KeepAsync(fx, Add("Pump replaced, 85.00 EUR.", to: first.Key), File("receipt.png", [9, 9]));

        second.Key.Should().Be(first.Key);
        second.Summary.Should().Be("Bosch dishwasher");
        second.Body.Should().StartWith(first.Body + "\n\nAdded on 2026-10-09:\nPump replaced, 85.00 EUR.");
        second.Files!.Select(f => f.Name).Should().Equal("receipt.png", "receipt-2.png");
        var memories = fx.Services.GetRequiredService<IMemoryStore>();
        (await memories.ReadFileAsync(Una, "kgsm", second.Key, second.Files![1].Id)).Should().Equal([9, 9]);
        (await memories.ReadFileAsync(Una, "kgsm", second.Key, second.Files![0].Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_page_is_named_by_its_title_too_and_a_wrong_name_lists_the_pages()
    {
        await using var fx = new HarnessFixture();
        var page = await KeepAsync(fx, Add());

        (await KeepAsync(fx, Add("Descaled.", to: "bosch dishwasher"))).Key.Should().Be(page.Key);
        (await RefusedAsync(fx, Add("Descaled.", to: "m0"))).Should().Contain($"\"Bosch dishwasher\" (key {page.Key})");
    }

    [Fact]
    public async Task A_second_page_of_what_seems_the_same_thing_is_questioned_once()
    {
        await using var fx = new HarnessFixture();
        var page = await KeepAsync(fx, Add());

        (await RefusedAsync(fx, Add("Label.", title: "Bosch dishwasher SMV4"))).Should().Contain(page.Key);
        (await KeepAsync(fx, Add("Label.", title: "Bosch dishwasher SMV4"))).Key.Should().NotBe(page.Key);
        (await KeepAsync(fx, Add("Label.", title: "Bosch oven"))).Summary.Should().Be("Bosch oven");
    }

    [Fact]
    public async Task The_same_file_is_never_kept_twice_and_the_same_paper_photographed_again_is_questioned_once()
    {
        await using var fx = new HarnessFixture();
        var page = await KeepAsync(fx, Add(), File("a.png"));

        (await RefusedAsync(fx, Add(to: page.Key), File("a.png"))).Should().Contain("kept already");
        (await RefusedAsync(fx, Add(to: page.Key), File("a.png"))).Should().Contain("kept already");
        (await RefusedAsync(fx, Add("Receipt, 14/03/2025, total 549,00", to: page.Key), File("b.png"))).Should().Contain("same date and amount");
        (await KeepAsync(fx, Add("Receipt, 14/03/2025, total 549,00", to: page.Key), File("b.png"))).Files.Should().HaveCount(2);
    }

    [Fact]
    public async Task What_the_message_brought_and_was_not_kept_is_said()
    {
        await using var fx = new HarnessFixture();

        // Newest first, as the conversation gives them: the front was attached first.
        ConversationFile[] files = [File("back.png"), File("front.png"), File("old.png", now: false)];

        (await RefusedAsync(fx, Add(), files)).Should().Contain("2 files: front.png, back.png, in that order");
        var kept = await Book(fx).KeepAsync(Here, Add(attachment: "front.png"), files, CancellationToken.None);
        kept.Value!.Notes.Should().ContainSingle(n => n.StartsWith("Not kept: back.png."));
        (await RefusedAsync(fx, Add(title: "Oven", attachment: "side.png"), File("front.png"))).Should().Contain("Attached here: front.png");
    }

    [Fact]
    public async Task The_one_file_of_a_message_is_kept_though_the_model_does_not_name_it_and_only_once()
    {
        await using var fx = new HarnessFixture();
        ConversationFile[] files = [File("receipt.png"), File("old.png", now: false)];

        var page = (await Book(fx).KeepAsync(Here, Add(), files, CancellationToken.None)).Value!.Page;
        page.Files.Should().ContainSingle(f => f.Name == "receipt.png");

        var more = await Book(fx).KeepAsync(Here, Add("The pump is louder.", to: page.Key), files, CancellationToken.None);
        more.Value!.Files.Should().BeEmpty("it is on the page already");
        more.Value.Notes.Should().BeEmpty();
        (await Book(fx).KeepAsync(Here, Add("Again.", title: "Oven"), files, CancellationToken.None)).Refusal!.Message.Should().Contain("kept already");
    }

    [Fact]
    public async Task Every_file_of_a_message_goes_on_one_page_when_the_model_says_all()
    {
        await using var fx = new HarnessFixture();

        var kept = await Book(fx).KeepAsync(Here, Add(attachment: "all"), [File("back.png"), File("front.png")], CancellationToken.None);

        kept.Value!.Page.Files!.Select(f => f.Name).Should().Equal("front.png", "back.png");
        kept.Value.Page.Body.Should().EndWith("Kept with it: front.png.\nKept with it: back.png.");
    }

    [Fact]
    public async Task A_picture_hard_to_read_is_said_as_it_is_kept()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping);
        using var client = fx.Client();
        var uploaded = await client.PostAsync($"/people/{Una}/attachments?name=label.png", new ByteArrayContent(Png));
        var id = (await uploaded.Content.ReadFromJsonAsync(Json.AttachmentInfo))!.Id;
        fx.Scheduler.Enqueue(
            Steps.LoadSkill("papers"), Steps.Call(("keep", """{"title":"Oven","text":"Serial 2001241540321"}""")),
            Steps.Say("Serial 2001241548821\nIt is: a label."), Steps.Say("Serial: 2001241548821"), Steps.Say("Serial: 7001"), Steps.Say("Serial: 2001241548821"),
            Steps.Say("I could not read it."));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [id]);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain("hard to read")
            .And.Contain("its serial reads another way each time").And.NotContain("7001").And.Contain("does not show \"2001241540321\"");
    }

    [Fact]
    public async Task Each_cover_of_a_page_is_told_the_evening_before_it_ends_and_done_with_it_keeps_the_page()
    {
        await using var fx = new HarnessFixture();
        var page = await KeepAsync(fx, Add(covered: "2026-10-20"));
        await KeepAsync(fx, Add("Part replaced.", to: page.Key, covered: "2 weeks after 2026-10-09"));
        await KeepAsync(fx, Add("Part replaced, again.", to: page.Key, covered: "2026-10-23"));

        fx.Clock.Advance(new DateTimeOffset(2026, 10, 19, 18, 0, 0, TimeSpan.Zero) - fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Select(n => (n.Reminder!.Summary, n.Reminder.Day)).Should().Equal(("the cover on Bosch dishwasher ends", "2026-10-20"));
        fx.Clock.Advance(TimeSpan.FromDays(3));
        (await DueAsync(fx)).Should().HaveCount(2, "each day is told, and one day once");

        using var client = fx.Client();
        (await client.PostAsync(HarnessRoutes.Memory(Una, page.Key) + "/end", null)).EnsureSuccessStatusCode();
        (await ListAsync(fx)).Single().Until.Should().BeNull();
        (await DueAsync(fx)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("2028-03-14", "2028-03-14")]
    [InlineData("3 years after 2025-03-14", "2028-03-14")]
    [InlineData("24 months from 2024-02-29", "2026-02-28")]
    [InlineData("2-year after 2025-03-14.", "2027-03-14")]
    [InlineData("three years", null)]
    [InlineData("3 years after 14/03/2025", null)]
    public void A_cover_is_a_day_or_a_length_counted_from_one(string written, string? until) =>
        Cover.Read(written)?.Until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).Should().Be(until);

    [Fact]
    public async Task A_reading_is_added_under_the_page_with_the_numbers_the_second_ones_dispute()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Keeping);
        var page = await KeepAsync(fx, Add("Total 112.45, model SMV4HVX38E, bought 14 March 2025."), File("receipt.png"));
        fx.Scheduler.Enqueue(
            Steps.Say("PERNIAGAAN\n2025-03-14\nTOTAL 112.46\nIt is: a shop receipt."),
            Steps.Say("Date: 14/03/2025\nTotal: 112.46"), Steps.Say("Total: 112.45\nModel: "), Steps.Say("Total: RM 112.45"));

        var read = await fx.Services.GetRequiredService<LocalHarness>().ReadMemoryAsync("kgsm", Una, page.Key, CancellationToken.None);

        read.Value!.Read.Should().BeTrue();
        read.Value.Summary.Should().Be("Bosch dishwasher", "a page is named for the thing, not for one of its papers");
        read.Value.ProposedDay.Should().BeNull();
        read.Value.Body.Should().Be(
            page.Body.Replace("112.45", "112.45 [UNSURE]").Replace("SMV4HVX38E", "SMV4HVX38E [UNSURE]") + "\n\nRead from receipt.png:\na shop receipt.\nPERNIAGAAN\n2025-03-14\nTOTAL 112.46\n"
            + "UNSURE: this picture is hard to read; read again, its total is \"112.45\"; it does not show \"112.45\", \"SMV4HVX38E\", which the "
            + "words kept with it say. Look at it before relying on a number from it.");
    }

    [Fact]
    public async Task What_is_added_while_a_picture_is_read_stays()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Keeping);
        var page = await KeepAsync(fx, Add("The oven's."), File("receipt.png"));
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "HELLO\nIt is: a receipt."));

        var reading = fx.Services.GetRequiredService<LocalHarness>().ReadMemoryAsync("kgsm", Una, page.Key, CancellationToken.None);
        await KeepAsync(fx, Add("Descaled.", to: page.Key), File("label.png"));
        gate.SetResult();
        await reading;

        var stands = (await ListAsync(fx)).Single();
        stands.Body.Should().Contain("Descaled.").And.EndWith("Read from receipt.png:\na receipt.\nHELLO");
        stands.UnreadPictures.Should().ContainSingle(f => f.Name == "label.png", "the one added since is read on the next pass");
    }

    [Fact]
    public async Task An_entry_the_person_shared_becomes_a_page_with_its_reading_kept()
    {
        await using var fx = new HarnessFixture();
        var memories = fx.Services.GetRequiredService<IMemoryStore>();
        var at = fx.Clock.GetUtcNow();
        var shared = new MemoryRecord("receipt", "a receipt", "TOTAL 9.00", at, null, "kgsm", Always: false,
            Files: [new MemoryFile("f1", TurnAttachment.Image, "r.png", "image/png", 1)], ReadAt: at);
        await memories.WriteWithFilesAsync(Una, shared, new Dictionary<string, byte[]> { ["f1"] = [1] });

        var page = await KeepAsync(fx, Add("It is the fan's.", to: "receipt"));

        page.Body.Should().StartWith("TOTAL 9.00\n\nAdded on ");
        page.UnreadPictures.Should().BeEmpty();
        page.Files.Should().ContainSingle();
    }

    [Fact]
    public async Task Recall_shows_a_pages_newest_pictures_and_names_the_rest()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping);
        var page = await KeepAsync(fx, Add(), File("1.png"));
        for (var i = 2; i <= 5; i++)
            await KeepAsync(fx, Add($"Paper {i}.", to: page.Key), File($"{i}.png"));
        fx.Scheduler.Enqueue(Steps.Call(("recall", $$"""{"query":"{{page.Key}} pictures"}""")), Steps.Say("Here."));

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var result = fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;
        result.Should().Contain("Not shown, their words are above: 1.png, 2.png.").And.Contain("Its 3 pictures are attached");
    }

    [Fact]
    public async Task A_page_whose_pictures_are_read_is_recalled_as_text_with_how_to_see_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping);
        var page = await KeepAsync(fx, Add(), File("1.png"));
        await Book(fx).AddReadingAsync("kgsm", Una, page.Key, page.Files![0].Id, "A receipt.", [], CancellationToken.None);
        fx.Scheduler.Enqueue(Steps.Call(("recall", $$"""{"query":"{{page.Key}}"}""")), Steps.Say("Here."));

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        var after = fx.Scheduler.Requests.Last().Messages;
        after.Last(m => m.Role == LlmRole.Tool).Content.Should().EndWith($"with \"{page.Key} pictures\".");
        after.Should().NotContain(m => m.Images != null && m.Images.Count > 0);
    }

    [Fact]
    public async Task Words_that_mean_one_page_read_it_whole_and_say_what_on_it_is_unsure()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Keeping);
        var page = await KeepAsync(fx, Add("Serial 2001241540321."), File("label.png"));
        await Book(fx).AddReadingAsync("kgsm", Una, page.Key, page.Files![0].Id, "A label.", [new Doubt("serial", "7001")], CancellationToken.None);
        await KeepAsync(fx, Add("The other dishwasher's hose.", title: "Hose"));
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"Bosch dishwasher"}""")), Steps.Say("Not sure."));

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content
            .Should().StartWith($"key {page.Key}: Bosch dishwasher (saved Friday 2026-10-09; some of its numbers are UNSURE")
            .And.Contain("Serial 2001241540321.").And.Contain("Other entries that match: Hose");
    }

    [Fact]
    public async Task A_paper_that_came_with_a_question_is_kept_only_when_asked_for_again()
    {
        await using var fx = new HarnessFixture();
        ConversationFile[] files = [File("receipt.png")];
        var asking = Here with { Asked = "What did I pay for this?" };

        (await Book(fx).KeepAsync(asking, Add(), files, CancellationToken.None)).Refusal!.Message.Should().Contain("asked a question about it");
        (await Book(fx).KeepAsync(asking, Add(), files, CancellationToken.None)).Refusal.Should().BeNull();

        (await Book(fx).KeepAsync(asking with { Asked = "Can you keep this?" }, Add("Fan.", title: "Fan"), [File("fan.png")], CancellationToken.None))
            .Refusal.Should().BeNull();
    }

    [Fact]
    public async Task What_a_person_corrects_on_a_page_leaves_it_a_page()
    {
        await using var fx = new HarnessFixture();
        var page = await KeepAsync(fx, Add(), File("receipt.png"));
        using var client = fx.Client();

        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, page.Key), new MemoryWrite { Summary = "Dishwasher", Body = "Total 540.00", Always = false }, Json.MemoryWrite))
            .EnsureSuccessStatusCode();

        var stands = (await ListAsync(fx)).Single();
        (stands.Page, stands.Summary, stands.Body, stands.Files!.Count).Should().Be((true, "Dishwasher", "Total 540.00", 1));
    }

    [Theory]
    [InlineData("Model: 1LG4 206-2AA60-2", "Type 1LG4 206-2A60-2", 1)]
    [InlineData("- Serial: A 1102652", "SERIAL NO. A1102652", 0)]
    [InlineData("Date: 14/03/2025", "Bought 14 March 2025", 0)]
    [InlineData("Total: none", "nothing 9.00", 0)]
    [InlineData("Shop: 12345", "nothing", 0)]
    public void A_doubt_is_a_number_asked_for_that_the_reading_does_not_hold(string answer, string reading, int doubts) =>
        Doubt.In(answer, reading).Should().HaveCount(doubts);

    private static async Task<IReadOnlyList<Notice>> DueAsync(HarnessFixture fx)
    {
        fx.Services.GetRequiredService<NoticeBook>().PublishDue(fx.Clock.GetUtcNow());
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), Json.NoticeList))!.Notices;
    }

    // A PNG of one pixel, enough for the upload to take it as a picture.
    private static readonly byte[] Png =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 3, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 0, 0, 0, 0,
        0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0, 0, 0, 0,
    ];
}
