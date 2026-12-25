using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A PDF a person shares: taken as a document by its bytes, its text read with PdfPig into a memory entry's body page by
/// page, and shown in a message as a text file is, its first pages while they fit.
/// </summary>
public class DocumentTests
{
    private const string Una = "user-1";

    private static byte[] Pdf(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Documents", name));

    private static readonly byte[] Accented = Pdf("two-pages-accented.pdf");

    private static readonly byte[] Scan = Pdf("scan.pdf");

    private const string FirstPage = "Póliza de seguro del coche\nCobertura: lunas y parabrisas\nFranquicia: 150 €";

    private const string SecondPage = "Página dos: año 2026, señal de tráfico\nTeléfono de asistencia: 900 123 456";

    private static async Task<AttachmentInfo> UploadAsync(HarnessFixture fx, byte[] bytes, string name)
    {
        var response = await fx.Client().PostAsync($"/people/{Una}/attachments?name={Uri.EscapeDataString(name)}", new ByteArrayContent(bytes));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!;
    }

    private static async Task<MemoryEntry> RememberAsync(HarnessFixture fx, string key, MemoryWrite write)
    {
        using var client = fx.Client();
        var response = await client.PutAsJsonAsync(HarnessRoutes.Memory(Una, key), write, AgentContractsJsonContext.Default.MemoryWrite);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.MemoryEntry))!;
    }

    [Fact]
    public void The_reader_keeps_each_page_and_its_accents_one_line_per_row()
    {
        DocumentText.Pages(Accented).Should().Equal(FirstPage, SecondPage);
        DocumentText.Pages(Scan).Should().Equal("");
        DocumentText.Pages("%PDF-1.4\nnot really"u8.ToArray()).Should().BeNull();
    }

    [Fact]
    public async Task A_pdf_is_taken_as_a_document_and_a_damaged_one_is_refused()
    {
        await using var fx = new HarnessFixture();

        var taken = await UploadAsync(fx, Accented, "poliza.pdf");
        var damaged = await fx.Client().PostAsync($"/people/{Una}/attachments?name=broken.pdf", new ByteArrayContent("%PDF-1.4\nnot really"u8.ToArray()));
        var limits = await fx.Client().GetFromJsonAsync("/attachments/limits", AgentContractsJsonContext.Default.AttachmentLimits);

        (taken.Kind, taken.MimeType, taken.Size).Should().Be(("document", "application/pdf", Accented.Length));
        damaged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await damaged.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message.Should().Contain("`broken.pdf`");
        limits!.DocumentTypes.Should().Equal("application/pdf");
        limits.MaxDocumentBytes.Should().Be(limits.MaxImageBytes);
    }

    [Fact]
    public async Task A_remembered_document_keeps_its_file_and_puts_its_text_page_by_page_after_the_body()
    {
        await using var fx = new HarnessFixture();
        var upload = await UploadAsync(fx, Accented, "poliza.pdf");

        var entry = await RememberAsync(fx, "poliza", new MemoryWrite { Summary = "Car insurance policy.", Body = "From the broker.", Always = false, Attachments = [upload.Id] });

        entry.Body.Should().Be($"From the broker.\n\n--- Page 1 ---\n{FirstPage}\n\n--- Page 2 ---\n{SecondPage}");
        entry.Files.Should().ContainSingle().Which.Kind.Should().Be("document");
        using var client = fx.Client();
        (await client.GetByteArrayAsync(HarnessRoutes.MemoryFile(Una, "poliza", entry.Files.Single().Id))).Should().Equal(Accented);
    }

    [Fact]
    public async Task A_document_whose_text_the_body_already_holds_adds_it_no_second_time()
    {
        await using var fx = new HarnessFixture();
        var first = await RememberAsync(fx, "poliza", new MemoryWrite
        {
            Summary = "Car insurance policy.", Always = false, Attachments = [(await UploadAsync(fx, Accented, "poliza.pdf")).Id],
        });

        var again = await RememberAsync(fx, "poliza", new MemoryWrite
        {
            Summary = "Car insurance policy.", Body = first.Body, Always = false, Attachments = [(await UploadAsync(fx, Accented, "poliza.pdf")).Id],
        });

        again.Body.Should().Be(first.Body);
    }

    [Fact]
    public async Task A_scan_is_kept_and_a_reading_turns_its_pages_into_text()
    {
        await using var fx = new HarnessFixture();
        var upload = await UploadAsync(fx, Scan, "scan.pdf");

        var entry = await RememberAsync(fx, "scan", new MemoryWrite { Summary = "A scanned letter.", Always = false, Attachments = [upload.Id] });

        entry.Body.Should().BeEmpty();
        entry.Files.Should().ContainSingle().Which.Kind.Should().Be("document");
        entry.Read.Should().BeFalse("its page is a picture, which nothing has read");

        fx.Scheduler.Enqueue(Steps.Say("Dear neighbour\nIt is: a letter."));
        var read = await fx.Services.GetRequiredService<LocalHarness>().ReadMemoryAsync("kgsm", Una, "scan", CancellationToken.None);
        (read.Value!.Read, read.Value.Summary, read.Value.Body).Should().Be((true, "a letter", "Dear neighbour"));
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle();
    }

    // A PDF of one page that holds nothing.
    private static readonly byte[] Blank = BlankPdf();

    private static byte[] BlankPdf()
    {
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Resources<<>>>>",
        ];
        var text = "%PDF-1.4\n";
        var table = "0000000000 65535 f \n";
        for (var i = 0; i < objects.Length; i++)
        {
            table += $"{text.Length:D10} 00000 n \n";
            text += $"{i + 1} 0 obj\n{objects[i]}\nendobj\n";
        }

        return System.Text.Encoding.ASCII.GetBytes(
            $"{text}xref\n0 4\n{table}trailer\n<</Size 4/Root 1 0 R>>\nstartxref\n{text.Length}\n%%EOF\n");
    }

    [Fact]
    public async Task A_document_with_neither_text_nor_pictures_waits_on_no_reading()
    {
        await using var fx = new HarnessFixture();
        var upload = await UploadAsync(fx, Blank, "blank.pdf");

        (await RememberAsync(fx, "blank", new MemoryWrite { Summary = "Blank.", Always = false, Attachments = [upload.Id] })).Read.Should().BeTrue();
        (await fx.Client().DeleteAsync(HarnessRoutes.Memory(Una, "blank"))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_message_shows_a_document_as_its_text_under_its_name()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var document = await UploadAsync(fx, Accented, "poliza.pdf");
        fx.Scheduler.Enqueue(Steps.Say("Yes, the windscreen is covered."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "is the windscreen covered?", shape: r => r.Attachments = [document.Id]);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content.Should().StartWith(
            $"Attached file `poliza.pdf`:\n```\n--- Page 1 ---\n{FirstPage}\n\n--- Page 2 ---\n{SecondPage}\n```\n\nis the windscreen covered?");
    }

    [Fact]
    public async Task A_message_carries_a_documents_first_pages_while_they_fit_its_replay_the_same_and_read_all_of_it()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:Attachments:MaxTextTokens"] = "40" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var document = await UploadAsync(fx, Accented, "poliza.pdf");
        fx.Scheduler.Enqueue(
            Steps.Call(("read", """{"path":"/conversation/attachments/poliza.pdf"}""")), Steps.Say("It is a car policy."), Steps.Say("Yes."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "what is it?", shape: r => r.Attachments = [document.Id]))
            await stream.ReadToEndAsync();
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "sure?"))
            await stream.ReadToEndAsync();

        var shown = fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content;
        shown.Should().Contain(FirstPage).And.NotContain("Página dos")
            .And.Contain("[Page 1 of 2 is shown; the rest did not fit in this message. All of its text is in /conversation/attachments.]");
        fx.Scheduler.Requests.ElementAt(1).Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain("Página dos: año 2026",
            "the file space holds all of its text");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content == shown,
            "a replayed turn shows the pages it showed");
    }

    [Fact]
    public async Task A_message_shows_the_pages_of_a_scan_as_pictures_and_read_shows_one_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var document = await UploadAsync(fx, Scan, "scan.pdf");
        fx.Scheduler.Enqueue(Steps.Call(("glob", """{"pattern":"**/*","path":"/conversation/attachments"}"""), ("read", """{"path":"/conversation/attachments/scan.pdf/page-1"}""")), Steps.Say("It is a letter."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "what does it say?", shape: r => r.Attachments = [document.Id]);
        await stream.ReadToEndAsync();

        var asked = fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User);
        asked.Content.Should().StartWith("[The person attached `scan.pdf`, a scan of 1 page, shown to you as a picture.]\n\nwhat does it say?");
        asked.Images.Should().ContainSingle().Which.Name.Should().Be("scan.pdf/page-1");
        var after = fx.Scheduler.Requests.Last().Messages;
        after.First(m => m.Role == LlmRole.Tool).Content.Should().Contain("scan.pdf/page-1");
        after.Skip(1).Where(m => m.Images is { Count: > 0 }).Should().HaveCount(2, "the page was read again");
    }

    [Fact]
    public async Task A_message_names_a_document_whose_pages_cannot_be_read()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var document = await UploadAsync(fx, Blank, "scan.pdf");
        fx.Scheduler.Enqueue(Steps.Say("I cannot read it."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "what does it say?", shape: r => r.Attachments = [document.Id]);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content.Should().StartWith(
            "[The person attached `scan.pdf`, a PDF of 1 page with no text in it: a scan, whose pages you cannot read.]\n\nwhat does it say?");
    }
}
