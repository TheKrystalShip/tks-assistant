using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Files attached to a message: what a message may carry, an upload taken by what its bytes are, a turn
/// that shows them to the model, and the attachment read back by its person and by a review.
/// </summary>
public sealed class AttachmentRouteTests
{
    private const string Subject = "user-1";

    // A JPEG of 3x2 pixels in its frame header, carrying an EXIF segment and a comment.
    private static readonly byte[] JpegWithExif =
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        0xFF, 0xE1, 0x00, 0x0E, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00, (byte)'G', (byte)'P', (byte)'S', 0x01, 0x02, 0x03,
        0xFF, 0xFE, 0x00, 0x06, (byte)'h', (byte)'i', (byte)'!', (byte)'!',
        0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x02, 0x00, 0x03, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        0xFF, 0xDA, 0x00, 0x0C, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00,
        0xAA, 0xBB, 0xCC,
        0xFF, 0xD9,
    ];

    private static byte[] Png(int width = 1, int height = 1, bool withText = false)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        void Chunk(string type, byte[] data)
        {
            bytes.AddRange([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
            bytes.AddRange(Encoding.ASCII.GetBytes(type));
            bytes.AddRange(data);
            bytes.AddRange([0, 0, 0, 0]);
        }

        Chunk("IHDR", [(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
                       (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0]);
        if (withText)
            Chunk("tEXt", Encoding.ASCII.GetBytes("Author\0Somebody"));
        Chunk("IDAT", [1, 2, 3]);
        Chunk("IEND", []);
        return [.. bytes];
    }

    private static async Task<HttpResponseMessage> UploadAsync(
        HarnessFixture fx, byte[] bytes, string name, string subject = Subject, string agent = "kgsm") =>
        await fx.Client(agent).PostAsync(
            $"/people/{subject}/attachments?name={Uri.EscapeDataString(name)}", new ByteArrayContent(bytes));

    private static async Task<AttachmentInfo> UploadedAsync(HarnessFixture fx, byte[] bytes, string name)
    {
        var response = await UploadAsync(fx, bytes, name);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!;
    }

    private static async Task<HarnessError> RefusalAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!;

    // ---- limits -------------------------------------------------------------------------------

    [Fact]
    public async Task The_limits_say_what_a_message_may_carry()
    {
        await using var fx = new HarnessFixture();

        var limits = await fx.Client().GetFromJsonAsync("/attachments/limits", AgentContractsJsonContext.Default.AttachmentLimits);

        limits!.Images.Should().BeTrue();
        limits.ImageTypes.Should().Equal("image/png", "image/jpeg");
        limits.MaxImages.Should().Be(5);
        limits.ImageTokens.Should().Be(1800);
        limits.MaxTextTokens.Should().Be(8000);
    }

    [Fact]
    public async Task A_model_that_reads_no_images_is_offered_none_but_a_picture_can_still_be_kept_in_memory()
    {
        await using var fx = new HarnessFixture();
        fx.Images.Input = ImageInput.None;

        var limits = await fx.Client().GetFromJsonAsync("/attachments/limits", AgentContractsJsonContext.Default.AttachmentLimits);

        limits!.Images.Should().BeFalse();
        limits.MaxImages.Should().Be(0);
        limits.ImageTypes.Should().BeEmpty();
        var upload = await UploadedAsync(fx, Png(), "shot.png");
        var kept = await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Subject, "shot"), new MemoryWrite { Summary = "A screenshot.", Attachments = [upload.Id] },
            AgentContractsJsonContext.Default.MemoryWrite);
        kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
    }

    // ---- uploads ------------------------------------------------------------------------------

    [Fact]
    public async Task An_upload_is_taken_by_what_its_bytes_are_not_its_name()
    {
        await using var fx = new HarnessFixture();

        var picture = await UploadedAsync(fx, Png(), "notes.txt");
        var text = await UploadedAsync(fx, Encoding.UTF8.GetBytes("level-seed=42\n"), "C:\\Users\\me\\server.png");

        picture.Kind.Should().Be(TurnAttachment.Image);
        picture.MimeType.Should().Be("image/png");
        text.Kind.Should().Be(TurnAttachment.Text);
        text.MimeType.Should().Be("text/plain");
        text.Name.Should().Be("server.png");
    }

    [Fact]
    public async Task What_a_camera_writes_beside_a_picture_is_taken_out_and_the_picture_kept()
    {
        await using var fx = new HarnessFixture();

        var jpeg = await UploadedAsync(fx, JpegWithExif, "photo.jpg");
        var png = await UploadedAsync(fx, Png(withText: true), "shot.png");

        jpeg.Size.Should().Be(JpegWithExif.Length - 16 - 8);
        png.Size.Should().Be(Png().Length);
    }

    [Fact]
    public async Task A_file_that_is_neither_a_picture_nor_text_is_refused()
    {
        await using var fx = new HarnessFixture();

        var response = await UploadAsync(fx, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00], "save.zip");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var refusal = await RefusalAsync(response);
        refusal.Error.Should().Be(HarnessErrors.AttachmentRefused);
        refusal.Message.Should().Contain("`save.zip`").And.Contain("PNG or JPEG");
    }

    [Fact]
    public async Task A_text_file_too_long_for_a_message_is_refused_with_how_to_trim_it()
    {
        await using var fx = new HarnessFixture();

        var response = await UploadAsync(fx, Encoding.UTF8.GetBytes(new string('x', 60_000)), "latest.log");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RefusalAsync(response)).Message.Should().Contain("`latest.log`").And.Contain("the last lines of a log");
    }

    [Fact]
    public async Task A_picture_with_too_many_pixels_is_refused()
    {
        await using var fx = new HarnessFixture();

        var response = await UploadAsync(fx, Png(10_000, 10_000), "huge.png");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RefusalAsync(response)).Message.Should().Contain("10000x10000 pixels");
    }

    // ---- a turn ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_shows_the_model_its_files_before_the_prompt_and_its_pictures_beside_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var file = await UploadedAsync(fx, Encoding.UTF8.GetBytes("max-players=29\n"), "server.properties");
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("It allows 29 players."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "what is set?", shape: r => r.Attachments = [file.Id, picture.Id]);
        await stream.ReadToEndAsync();

        var user = fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User);
        user.Content.Should().StartWith("Attached file `server.properties`:\n```\nmax-players=29\n```\n\nwhat is set?");
        user.Images.Should().ContainSingle().Which.Name.Should().Be("console.png");
    }

    /// <summary>
    /// Runs a turn that calls a tool, which reports "running", then says a figure no text of the turn holds, and says
    /// <paramref name="sentBack"/> when the reply is sent back; answers what the person reads and how many times the model
    /// was asked.
    /// </summary>
    private static async Task<(string? Reply, int Requests)> FigureAfterACallAsync(
        HarnessFixture fx, string hash, string messageId, Action<TurnRequest>? shape = null, string? sentBack = null)
    {
        var asked = fx.Scheduler.Requests.Count;
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria-1"}""")));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: "what port is it on?", shape: shape);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        fx.Scheduler.Enqueue(Steps.Say("It is on 29718."));
        if (sentBack is not null)
            fx.Scheduler.Enqueue(Steps.Say(sentBack));
        (await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "running" }))
            .EnsureSuccessStatusCode();
        var frames = await stream.ReadToEndAsync();
        return (frames.Last().Str("text"), fx.Scheduler.Requests.Count - asked);
    }

    [Fact]
    public async Task A_figure_read_from_a_picture_the_person_attached_stands_beside_a_tools_result()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");

        var (reply, requests) = await FigureAfterACallAsync(fx, hash, "m1", r => r.Attachments = [picture.Id]);

        reply.Should().Be("It is on 29718.");
        requests.Should().Be(2, "the reply is not sent back");
    }

    [Fact]
    public async Task A_figure_read_from_a_picture_an_earlier_message_attached_stands_and_without_one_it_is_sent_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("That is a console."));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "look", shape: r => r.Attachments = [picture.Id]))
            await first.ReadToEndAsync();

        var (reply, requests) = await FigureAfterACallAsync(fx, hash, "m2");
        var (elsewhere, sentBack) = await FigureAfterACallAsync(fx, hash, "m3", r => r.ConversationId = "c2", "It is running.");

        reply.Should().Be("It is on 29718.");
        requests.Should().Be(2);
        elsewhere.Should().Be("It is running.", "a conversation with no picture holds the figure to the tool's text");
        sentBack.Should().Be(3);
    }

    [Fact]
    public async Task A_message_may_be_its_attachments_alone()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("That is a console."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "", shape: r => r.Attachments = [picture.Id]);

        stream.Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_history_lists_a_turns_attachments_and_its_person_and_a_review_read_them_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, JpegWithExif, "photo.jpg");
        fx.Scheduler.Enqueue(Steps.Say("A photo."));
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "look", shape: r => r.Attachments = [picture.Id]))
            await stream.ReadToEndAsync();

        var history = await fx.Client().GetStringAsync($"/people/{Subject}/conversations/c1");
        var listed = JsonDocument.Parse(history).RootElement.GetProperty("entries")[0].GetProperty("turn").GetProperty("attachments");
        listed.GetArrayLength().Should().Be(1);
        listed[0].GetProperty("name").GetString().Should().Be("photo.jpg");

        var own = await fx.Client().GetAsync($"/people/{Subject}/conversations/c1/attachments/{picture.Id}");
        own.StatusCode.Should().Be(HttpStatusCode.OK);
        own.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await own.Content.ReadAsByteArrayAsync()).Should().HaveCount((int)picture.Size);

        var reviewed = await fx.Client().GetAsync($"/review/people/{Subject}/conversations/c1/attachments/{picture.Id}");
        reviewed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_attachment_is_nobody_elses_to_read()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using (var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [picture.Id]))
            await stream.ReadToEndAsync();

        (await fx.Client().GetAsync($"/people/user-2/conversations/c1/attachments/{picture.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await fx.Client().GetAsync($"/people/{Subject}/conversations/c2/attachments/{picture.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await fx.Client("movies").GetAsync($"/people/{Subject}/conversations/c1/attachments/{picture.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<long> BranchFromAsync(HarnessFixture fx, string from, string id, string subject = Subject)
    {
        var history = JsonDocument.Parse(await fx.Client().GetStringAsync($"/people/{subject}/conversations/{from}")).RootElement;
        var cut = history.GetProperty("entries")[0].GetProperty("recordId").GetInt64();
        using var response = await fx.Client().PostAsJsonAsync(
            HarnessRoutes.Branches(subject, from),
            new BranchConversationRequest { ConversationId = id, ThroughRecordId = cut },
            AgentContractsJsonContext.Default.BranchConversationRequest);
        response.EnsureSuccessStatusCode();
        return cut;
    }

    [Fact]
    public async Task A_branch_turn_may_name_an_attachment_of_the_conversation_it_is_made_from_and_the_model_reads_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "look", shape: r => r.Attachments = [picture.Id]))
            await first.ReadToEndAsync();
        await BranchFromAsync(fx, "c1", "b1");
        fx.Scheduler.Enqueue(Steps.Say("still a console."));

        await using var again = await fx.OpenTurnAsync(
            hash, messageId: "m2", prompt: "look again", conversation: "b1", shape: r => r.Attachments = [picture.Id]);
        await again.ReadToEndAsync();

        again.Status.Should().Be(HttpStatusCode.OK);
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Images
            .Should().ContainSingle().Which.Name.Should().Be("console.png");
        var kept = JsonDocument.Parse(await fx.Client().GetStringAsync($"/people/{Subject}/conversations/b1")).RootElement
            .GetProperty("entries")[1].GetProperty("turn").GetProperty("attachments");
        kept[0].GetProperty("id").GetString().Should().Be(picture.Id);
        (await fx.Client().GetAsync($"/people/{Subject}/conversations/c1/attachments/{picture.Id}")).StatusCode
            .Should().Be(HttpStatusCode.OK, "it stays tied to its home");
    }

    [Fact]
    public async Task A_branch_reads_an_inherited_attachment_and_a_stranger_conversation_does_not()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("ok"), Steps.Say("ok"), Steps.Say("ok"));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "look", shape: r => r.Attachments = [picture.Id]))
            await first.ReadToEndAsync();
        await BranchFromAsync(fx, "c1", "b1");
        await BranchFromAsync(fx, "b1", "bb1");
        await using (var other = await fx.OpenTurnAsync(hash, messageId: "m9", prompt: "unrelated", conversation: "c9"))
            await other.ReadToEndAsync();

        foreach (var route in new[] { "people", "review/people" })
        {
            foreach (var id in new[] { "c1", "b1", "bb1" })
                (await fx.Client().GetAsync($"/{route}/{Subject}/conversations/{id}/attachments/{picture.Id}")).StatusCode
                    .Should().Be(HttpStatusCode.OK, $"{route} {id}");
            (await fx.Client().GetAsync($"/{route}/{Subject}/conversations/c9/attachments/{picture.Id}")).StatusCode
                .Should().Be(HttpStatusCode.NotFound, $"{route} c9");
        }

        (await fx.Client().GetAsync($"/people/user-2/conversations/b1/attachments/{picture.Id}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "the owner check stays");
    }

    [Fact]
    public async Task A_conversation_that_is_not_a_branch_of_the_attachments_home_cannot_name_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using (var first = await fx.OpenTurnAsync(hash, prompt: "look", shape: r => r.Attachments = [picture.Id]))
            await first.ReadToEndAsync();

        await using var stranger = await fx.OpenTurnAsync(
            hash, messageId: "m2", conversation: "c2", shape: r => r.Attachments = [picture.Id]);

        stranger.Status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_turn_naming_another_persons_upload_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var theirs = (await (await UploadAsync(fx, Png(), "x.png", subject: "user-2"))
            .Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo))!;

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [theirs.Id]);

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        (await stream.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!
            .Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task A_turn_carrying_more_pictures_than_a_message_may_is_refused_and_ties_none_of_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
            ids.Add((await UploadedAsync(fx, Png(), $"{i}.png")).Id);

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = ids);

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        var refusal = (await stream.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!;
        refusal.Error.Should().Be(HarnessErrors.AttachmentRefused);
        refusal.Message.Should().Contain("up to 5 pictures");

        // None was tied to c1, so another conversation may still carry them.
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var other = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2", shape: r => r.Attachments = ids[..5]);
        other.Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_turn_naming_one_upload_twice_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "a.png");

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Attachments = [picture.Id, picture.Id]);

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>A reader of its own that reads every picture as the same words and counts its readings.</summary>
    private sealed class WordsReader : TheKrystalShip.Llm.Interfaces.ILlmImageReader
    {
        public int Readings { get; private set; }

        public string? Model => "reader-model";

        public Task<string?> ReadAsync(string mimeType, byte[] bytes, string instruction, CancellationToken cancellationToken)
        {
            Readings++;
            return Task.FromResult<string?>("SERVER CONSOLE\nmax-players=29");
        }
    }

    [Fact]
    public async Task With_an_image_reader_of_its_own_a_picture_reaches_the_language_model_as_the_readers_words_read_once()
    {
        var reader = new WordsReader();
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<TheKrystalShip.Llm.Interfaces.ILlmImageReader>();
            builder.Services.AddSingleton<TheKrystalShip.Llm.Interfaces.ILlmImageReader>(reader);
        });
        fx.Images.Input = TheKrystalShip.Llm.Interfaces.ImageInput.None;
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var picture = await UploadedAsync(fx, Png(), "console.png");
        fx.Scheduler.Enqueue(Steps.Say("29 players."));
        fx.Scheduler.Enqueue(Steps.Say("Still 29."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "what is set?", shape: r => r.Attachments = [picture.Id]))
            await stream.ReadToEndAsync();
        await using (var again = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and now?"))
            await again.ReadToEndAsync();

        var first = fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User);
        first.Images.Should().BeNullOrEmpty("the language model is given the reader's words in the picture's place");
        first.Content.Should().Contain("[console.png, as the image reader read it:\nSERVER CONSOLE\nmax-players=29\n]");
        fx.Scheduler.Requests.Last().Messages.Should().NotContain(m => m.Images != null && m.Images.Count > 0);
        reader.Readings.Should().Be(1, "a picture replayed is read once");
    }
}
