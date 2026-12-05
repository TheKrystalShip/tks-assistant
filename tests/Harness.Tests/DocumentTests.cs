using System.Net;
using System.Net.Http.Json;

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
    public async Task A_scan_is_kept_with_an_empty_body()
    {
        await using var fx = new HarnessFixture();
        var upload = await UploadAsync(fx, Scan, "scan.pdf");

        var entry = await RememberAsync(fx, "scan", new MemoryWrite { Summary = "A scanned letter.", Always = false, Attachments = [upload.Id] });

        entry.Body.Should().BeEmpty();
        entry.Files.Should().ContainSingle().Which.Kind.Should().Be("document");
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
    public async Task A_message_names_a_scan_as_one_with_no_text_to_read()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var document = await UploadAsync(fx, Scan, "scan.pdf");
        fx.Scheduler.Enqueue(Steps.Say("I cannot read it."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "what does it say?", shape: r => r.Attachments = [document.Id]);
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User).Content.Should().StartWith(
            "[The person attached `scan.pdf`, a PDF of 1 page with no text in it: a scan, whose pages you cannot read.]\n\nwhat does it say?");
    }
}
