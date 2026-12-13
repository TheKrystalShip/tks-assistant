extern alias Sample;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The index of an agent's indexed mount: the mount asked what changed, the quick pass and the slow one, the files that
/// stand beside a message, grep over what the index read, and the person's calls. The mount is the sample's notebook, served
/// over MCP and reached as the person.
/// </summary>
public sealed class FileIndexTests
{
    private const string Agent = "sample";
    private const string Una = McpWorld.Subject;

    /// <summary>
    /// An embedder that places a text by the topics its words name and a picture by the topic its first byte after the PNG
    /// signature names: one topic scores 1 against itself and 0 against another, and a text of none lies nowhere. It can be not ready, and
    /// can lack the picture call.
    /// </summary>
    private sealed class TopicEmbedder : ITextEmbedder
    {
        private static readonly string[][] Topics =
        [
            ["boarding", "flight", "gate", "ba"],
            ["dog", "beach", "luna"],
            ["receipt", "total", "supermarket"],
            ["policy", "insurance", "windscreen", "cover"],
        ];

        public string? Model => "embeddinggemma-2-topics";

        public bool EmbedsPictures { get; set; } = true;

        public bool Ready { get; set; } = true;

        /// <summary>Whether a picture is embedded now: an app's GPU may be held by its language model.</summary>
        public bool PicturesNow { get; set; } = true;

        public List<string> Pictures { get; } = [];

        public List<string> Texts { get; } = [];

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            if (!Ready)
                return Task.FromResult<IReadOnlyList<float[]>?>(null);
            Texts.AddRange(texts);
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(text =>
            {
                var words = text.ToLowerInvariant().Split(
                    [' ', ',', '.', '?', '!', ':', '|', '\n', '/', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
                return Of([.. Topics.Select(t => (float)words.Count(t.Contains))]);
            })]);
        }

        public Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken)
        {
            if (!Ready || !EmbedsPictures || !PicturesNow)
                return Task.FromResult<float[]?>(null);
            Pictures.Add(Convert.ToHexString(bytes));
            return Task.FromResult<float[]?>(Of([.. Topics.Select((_, i) => i == bytes[4] ? 1f : 0f)]));
        }

        // A text of no topic lies nowhere: no text is near it.
        private static float[] Of(float[] topics)
        {
            var norm = (float)Math.Sqrt(topics.Sum(v => v * v));
            return norm == 0 ? topics : [.. topics.Select(v => v / norm)];
        }
    }

    // A picture of a topic: the PNG signature, then the topic's number.
    private static byte[] Picture(int topic, byte version = 1) => [0x89, 0x50, 0x4E, 0x47, (byte)topic, version];

    private static McpWorld World(TopicEmbedder embedder, Action<HarnessOptions>? options = null) => new(
        harnessServices: services =>
        {
            services.RemoveAll<ITextEmbedder>();
            services.AddSingleton<ITextEmbedder>(embedder);
            if (options is not null)
                services.Configure(options);
        });

    private static LocalHarness HarnessOf(McpWorld world) => world.Harness.Services.GetRequiredService<LocalHarness>();

    private static async Task<IReadOnlyList<string>> PathsAsync(McpWorld world, string kind) =>
        [.. (await HarnessOf(world).ListFileIndexAsync(Agent, Una, kind, 0, 0, CancellationToken.None)).Value!.Rows.Select(r => r.Path)];

    private static void Stock(McpWorld world)
    {
        world.Recipes.Media["Camera/boarding.png"] = (FileKinds.Picture, "image/png", Picture(0));
        world.Recipes.Media["Camera/luna.png"] = (FileKinds.Picture, "image/png", Picture(1));
        world.Recipes.Media["Documents/policy.pdf"] = (FileKinds.Document, "application/pdf",
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Documents", "two-pages-accented.pdf")));
        world.Recipes.Media["Camera/clip.mp4"] = (FileKinds.Video, "video/mp4", new byte[64]);
    }

    private static async Task<(McpWorld World, string Hash)> ReadyAsync(TopicEmbedder embedder, Action<HarnessOptions>? options = null)
    {
        var world = World(embedder, options);
        var hash = await world.ReadyAsync();
        Stock(world);
        return (world, hash);
    }

    [Fact]
    public async Task Asking_the_mount_what_changed_gives_every_file_a_row_and_a_later_ask_follows_the_mount()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);

        var first = await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        var same = await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        world.Recipes.Media.Remove("Camera/clip.mp4");
        world.Recipes.Media["Camera/luna.png"] = (FileKinds.Picture, "image/png", Picture(1, version: 2));
        world.Recipes.Media["Camera/new.png"] = (FileKinds.Picture, "image/png", Picture(2));
        var later = await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        first.Value.Should().BeEquivalentTo(new FileIndexSync { Changed = 7, Total = 7 });
        same.Value.Should().BeEquivalentTo(new FileIndexSync { Changed = 0, Total = 7 }, "no file changed");
        later.Value.Should().BeEquivalentTo(new FileIndexSync { Changed = 2, Removed = 1, Total = 7 });
        var row = (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/boarding.png", CancellationToken.None)).Value!;
        (row.Kind, row.MimeType, row.Day, row.Place, row.Size).Should().Be((FileKinds.Picture, "image/png", "2026-11-20", "Girona", 6L));
    }

    [Fact]
    public async Task A_mount_that_answers_in_pages_is_asked_again_until_it_is_done_and_a_pass_that_stops_takes_up_where_it_did()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder(), o => o.FileChangesPage = 2);
        await using var _ = world;

        var synced = await HarnessOf(world).SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        synced.Value!.Total.Should().Be(7);
        world.Tap.Bodies.Count(b => b.Contains("files_changes")).Should().Be(4, "seven files in pages of two");
    }

    [Fact]
    public async Task The_quick_pass_gives_a_picture_a_vector_from_its_bytes_and_a_document_its_text_and_a_head_vector()
    {
        var embedder = new TopicEmbedder();
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var first = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        var again = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        first.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 6, Waiting = 0 }, "two pictures, a document and three text files; a video is found by its name");
        again.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 0, Waiting = 0 });
        embedder.Pictures.Should().HaveCount(2).And.Contain(Convert.ToHexString(Picture(0)));
        var policy = (await harness.ReadFileIndexRowAsync(Agent, Una, "Documents/policy.pdf", CancellationToken.None)).Value!;
        (policy.TextBy, policy.Read, policy.Embedded).Should().Be((FileTextSources.Document, true, true));
        policy.Text.Should().Contain("Página dos: año 2026");
        embedder.Texts.Should().Contain(t => t.StartsWith("title: policy.pdf | text: ", StringComparison.Ordinal) && t.Contains("Página dos"));
        var pancakes = (await harness.ReadFileIndexRowAsync(Agent, Una, "pancakes.md", CancellationToken.None)).Value!;
        pancakes.Text.Should().Contain("milk 300 ml");
        var listed = (await harness.ListFileIndexAsync(Agent, Una, null, 0, 0, CancellationToken.None)).Value!;
        listed.Counts.Should().BeEquivalentTo(
        [
            new FileIndexCount { Kind = FileKinds.Document, Total = 1, Read = 1, Waiting = 0, Embedded = 1 },
            new FileIndexCount { Kind = FileKinds.File, Total = 3, Read = 3, Waiting = 0, Embedded = 3 },
            new FileIndexCount { Kind = FileKinds.Picture, Total = 2, Read = 2, Waiting = 0, Embedded = 2 },
            new FileIndexCount { Kind = FileKinds.Video, Total = 1, Read = 1, Waiting = 0, Embedded = 1 },
        ]);
        listed.EmbedsPictures.Should().BeTrue();
        listed.EmbeddingModel.Should().Be("embeddinggemma-2-topics");
    }

    [Fact]
    public async Task A_picture_waits_only_for_what_the_index_gives_it_now()
    {
        var (textOnly, _) = await ReadyAsync(new TopicEmbedder { EmbedsPictures = false });
        await using var a = textOnly;
        var harness = HarnessOf(textOnly);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        var nothingGiven = (await harness.ListFileIndexAsync(Agent, Una, null, 0, 0, CancellationToken.None)).Value!;

        var (describing, _) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var b = describing;
        var described = HarnessOf(describing);
        await described.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await described.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        var waitsForWords = (await described.ListFileIndexAsync(Agent, Una, null, 0, 0, CancellationToken.None)).Value!;

        nothingGiven.Counts.Should().ContainSingle(c => c.Kind == FileKinds.Picture).Which
            .Should().BeEquivalentTo(new { Read = 2, Waiting = 0 }, "a model that embeds no pictures and no descriptions give a picture nothing to wait for");
        waitsForWords.Counts.Should().ContainSingle(c => c.Kind == FileKinds.Picture).Which
            .Should().BeEquivalentTo(new { Read = 0, Waiting = 2, Embedded = 2 }, "with descriptions on, a picture with its vector still waits for its description");
    }

    [Fact]
    public async Task The_quick_pass_stops_when_the_embedder_is_not_ready_and_the_next_takes_up_the_rest()
    {
        var embedder = new TopicEmbedder { Ready = false };
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var stalled = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        embedder.Ready = true;
        var resumed = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        stalled.Value!.Done.Should().Be(0);
        resumed.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 6, Waiting = 0 });
    }

    [Fact]
    public async Task Pictures_the_embedder_does_not_take_now_wait_and_the_other_files_are_embedded()
    {
        var embedder = new TopicEmbedder { PicturesNow = false };
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var held = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        embedder.PicturesNow = true;
        var resumed = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        held.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 4, Waiting = 2 }, "a document and three text files; the two pictures wait");
        embedder.Pictures.Should().HaveCount(2, "the pictures are embedded once the embedder takes them");
        resumed.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 2, Waiting = 0 });
    }

    [Fact]
    public async Task An_embedder_that_cannot_embed_pictures_leaves_them_waiting_on_nothing_and_found_by_name_and_description()
    {
        var embedder = new TopicEmbedder { EmbedsPictures = false };
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var pass = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna the dog on a beach", CancellationToken.None);
        var described = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        pass.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 4, Waiting = 0 });
        embedder.Pictures.Should().BeEmpty();
        described.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 0 }, "the description's text vector");
        (await harness.ListFileIndexAsync(Agent, Una, null, 0, 0, CancellationToken.None)).Value!.EmbedsPictures.Should().BeFalse();
    }

    [Fact]
    public async Task A_changed_picture_is_embedded_again_and_the_persons_description_of_it_stays()
    {
        var embedder = new TopicEmbedder();
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna the dog on a beach", CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        world.Recipes.Media["Camera/luna.png"] = (FileKinds.Picture, "image/png", Picture(1, version: 9));
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        var pass = await harness.EmbedFilesAsync(Agent, Una, 32, CancellationToken.None);

        pass.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 0 });
        embedder.Pictures.Should().Contain(Convert.ToHexString(Picture(1, version: 9)));
        var row = (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/luna.png", CancellationToken.None)).Value!;
        (row.Text, row.TextBy).Should().Be(("Luna the dog on a beach", FileTextSources.Person));
    }

    // ---- the slow pass ---------------------------------------------------------------------------------

    [Fact]
    public async Task Descriptions_are_refused_while_they_are_off_and_never_start_a_reading()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var refused = await harness.DescribeFilesAsync(Agent, Una, 8, CancellationToken.None);

        refused.Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        world.Harness.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_image_reader_describes_pictures_newest_first_one_request_each_and_a_description_is_found_by_its_words()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("Booking reference 4721\nIt is: a dog on a beach."));

        var first = await harness.DescribeFilesAsync(Agent, Una, 1, CancellationToken.None);

        first.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 1 });
        var request = world.Harness.Scheduler.Requests.Single();
        request.Messages.Should().Contain(m => m.Role == LlmRole.User && (m.Images ?? new List<LlmImage>()).Any());
        request.Tools.Should().BeNullOrEmpty("a reading is one request with no tools");
        request.Options!.MaxTokens.Should().BeLessThanOrEqualTo(new HarnessOptions().FileDescriptionTokens);
        // Newest first: the day is shared, then the later path.
        var row = (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/luna.png", CancellationToken.None)).Value!;
        (row.Text, row.TextBy).Should().Be(("a dog on a beach\nBooking reference 4721", FileTextSources.Reader));
        row.TextModel.Should().NotBeNullOrEmpty();
        (await world.Harness.Services.GetRequiredService<IFileIndexStore>().SearchAsync(Una, Agent, ["4721"], 5)).Should().Equal("Camera/luna.png");
    }

    [Fact]
    public async Task A_reading_never_replaces_the_persons_description_and_a_failed_reading_leaves_the_picture_waiting()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna on the beach at Cadaqués", CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Fail("the backend is down"), Steps.Say("Gate B12\nIt is: a boarding pass."));

        var failed = await harness.DescribeFilesAsync(Agent, Una, 8, CancellationToken.None);
        var resumed = await harness.DescribeFilesAsync(Agent, Una, 8, CancellationToken.None);

        failed.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 0, Waiting = 1 });
        resumed.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 0 });
        (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/luna.png", CancellationToken.None)).Value!.Text.Should().Be("Luna on the beach at Cadaqués");
        (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/boarding.png", CancellationToken.None)).Value!.Text.Should().Be("a boarding pass\nGate B12");
    }

    [Fact]
    public async Task One_picture_the_person_asks_for_is_described_with_the_switch_off_and_its_description_carries_when()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna on the beach", CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("Gate B12\nIt is: a boarding pass."));

        (await harness.DescribeFilesAsync(Agent, Una, 8, CancellationToken.None)).Refusal.Should().NotBeNull("the pass is off");
        var one = await harness.DescribeFilesAsync(Agent, Una, 1, "Camera/boarding.png", CancellationToken.None);
        var persons = await harness.DescribeFilesAsync(Agent, Una, 1, "Camera/luna.png", CancellationToken.None);

        one.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 0 });
        var row = (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/boarding.png", CancellationToken.None)).Value!;
        (row.Text, row.TextBy).Should().Be(("a boarding pass\nGate B12", FileTextSources.Reader));
        row.TextAt.Should().NotBeNull();
        persons.Refusal.Should().NotBeNull("no reading replaces the person's description");
        (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/luna.png", CancellationToken.None)).Value!.TextAt.Should().NotBeNull();
    }

    // ---- beside a message ------------------------------------------------------------------------------

    private static async Task<string> MessageAsync(McpWorld world, string hash, string prompt, string conversation = "c1")
    {
        var id = Guid.NewGuid().ToString("N");
        await using var stream = await world.Harness.OpenTurnAsync(hash, id, prompt, conversation, agent: Agent);
        await stream.ReadToEndAsync();
        return world.Harness.Scheduler.Requests.Last().Messages[^1].Content;
    }

    private static async Task BringUpToDateAsync(McpWorld world)
    {
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None);
    }

    [Fact]
    public async Task A_picture_found_by_its_own_vector_stands_beside_the_message_with_its_day_and_place_and_nothing_else_does()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        await BringUpToDateAsync(world);

        var reminder = await MessageAsync(world, hash, "Where is the picture of my flight? the boarding one");
        var none = await MessageAsync(world, hash, "Tell me a joke about penguins.", "c2");

        reminder.Should().Contain("Files in /notebook that may bear on this message, best match first.")
            .And.Contain("- /notebook/Camera/boarding.png (a picture, 2026-11-20, Girona)\n")
            .And.NotContain("luna.png");
        none.Should().NotContain("Files in /notebook");
    }

    [Fact]
    public async Task A_value_asked_alone_is_found_by_its_words_and_the_lines_are_streamed_and_recorded_with_the_turn()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/clip.mp4", "Booking reference 4721, Hotel Nord", CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None);

        await using var stream = await world.Harness.OpenTurnAsync(hash, "m1", "4721", "c-words", agent: Agent);
        var frames = await stream.ReadToEndAsync();

        world.Harness.Scheduler.Requests.Last().Messages[^1].Content
            .Should().Contain("- /notebook/Camera/clip.mp4 (a video, 2026-11-20, Girona)\n");
        var used = System.Text.Json.JsonSerializer.Deserialize(
            frames.Single(f => f.Event == FrameTypes.MemoryUsed).Data.GetRawText(), AgentContractsJsonContext.Default.MemoryUsedFrame)!.Entries;
        used.Should().ContainSingle().Which.Should().BeEquivalentTo(new MemoryUse
        {
            Key = "/notebook/Camera/clip.mp4", Summary = "/notebook/Camera/clip.mp4 (a video, 2026-11-20, Girona)", Match = MemoryMatchKinds.Words, File = true,
        });
    }

    [Fact]
    public async Task A_line_the_conversation_still_replays_is_not_written_again_and_a_new_conversation_has_it()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        await BringUpToDateAsync(world);

        var first = await MessageAsync(world, hash, "the boarding picture of my flight?");
        var second = await MessageAsync(world, hash, "that boarding picture of the flight again?");
        var elsewhere = await MessageAsync(world, hash, "the boarding picture of my flight?", "c-other");

        first.Should().Contain("/notebook/Camera/boarding.png");
        second.Should().NotContain("/notebook/Camera/boarding.png").And.NotContain("Files in /notebook");
        elsewhere.Should().Contain("/notebook/Camera/boarding.png");
    }

    [Fact]
    public async Task A_picture_scoring_under_its_floor_is_not_shown_and_the_floor_is_a_setting()
    {
        var embedder = new TopicEmbedder();
        var (world, hash) = await ReadyAsync(embedder, o => { o.FilePictureFloor = 1.1; o.FileTextFloor = 1.1; });
        await using var _ = world;
        await BringUpToDateAsync(world);

        // "gate" names the boarding pass's topic for the vectors and no file's name, day or place for the words.
        var reminder = await MessageAsync(world, hash, "which gate was it?");

        reminder.Should().NotContain("Files in /notebook");
    }

    [Fact]
    public async Task A_file_is_found_by_the_words_of_its_folders_name_day_and_place_before_anything_reads_it()
    {
        var embedder = new TopicEmbedder { EmbedsPictures = false };
        var (world, hash) = await ReadyAsync(embedder);
        await using var _ = world;
        await HarnessOf(world).SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        var store = world.Harness.Services.GetRequiredService<IFileIndexStore>();

        (await store.SearchAsync(Una, Agent, ["girona"], 5)).Should().Contain("Camera/boarding.png");
        (await store.SearchAsync(Una, Agent, ["november"], 5)).Should().Contain("Camera/luna.png");
        (await store.SearchAsync(Una, Agent, ["documents"], 5)).Should().Equal("Documents/policy.pdf");
    }

    [Fact]
    public async Task A_picture_that_fails_waits_until_it_changes_and_does_not_hold_up_the_rest()
    {
        var embedder = new TopicEmbedder();
        var (world, hash) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        world.Recipes.Media["Camera/a-broken.png"] = (FileKinds.Picture, "image/png", Picture(0));
        world.Recipes.Media["Camera/b-broken.png"] = (FileKinds.Picture, "image/png", Picture(0));
        world.Recipes.Media["Camera/c-broken.png"] = (FileKinds.Picture, "image/png", Picture(0));
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        foreach (var broken in new[] { "Camera/a-broken.png", "Camera/b-broken.png", "Camera/c-broken.png" })
            world.Recipes.Media.Remove(broken);

        var first = (await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None)).Value!;
        var second = (await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None)).Value!;

        second.Waiting.Should().Be(0, "the three that failed wait for a change, and the rest were embedded");
        (first.Done + second.Done).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_host_whose_embedder_cannot_embed_pictures_finds_a_picture_by_its_description()
    {
        var embedder = new TopicEmbedder { EmbedsPictures = false };
        var (world, hash) = await ReadyAsync(embedder);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna the dog on a beach", CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None);

        var reminder = await MessageAsync(world, hash, "the dog on the beach?");

        reminder.Should().Contain("- /notebook/Camera/luna.png (a picture: Luna the dog on a beach, 2026-11-20, Girona)\n");
    }

    [Fact]
    public async Task At_most_the_limit_of_lines_stand_beside_a_message()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder(), o => o.FileMatchLimit = 1);
        await using var _ = world;
        world.Recipes.Media["Camera/boarding2.png"] = (FileKinds.Picture, "image/png", Picture(0, version: 2));
        await BringUpToDateAsync(world);

        var reminder = await MessageAsync(world, hash, "the boarding picture of my flight?");

        reminder.Split('\n').Count(l => l.StartsWith("- /notebook/", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task Fusing_ranks_gives_a_file_several_searches_find_the_lead_by_reciprocal_rank()
    {
        FileMatches.Fuse([["a", "b", "c"], ["c", "b"], ["b"]]).Should().Equal("b", "c", "a");
    }

    [Fact]
    public void The_words_of_a_message_keep_bare_numbers_the_memorys_rule_drops()
    {
        FileMatches.Words("what was the code 4721 in my last screenshot?").Should().Equal("code", "4721", "last", "screenshot");
        Harness.Person.MemoryMatches.ContentWords("what was the code 4721 in my last screenshot?").Should().NotContain("4721");
    }

    // ---- grep and read ----------------------------------------------------------------------------------

    [Fact]
    public async Task Grep_reads_the_indexs_text_for_pictures_and_documents_marks_a_description_and_still_searches_the_files()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("Booking reference 4721\nIt is: a hotel booking."));
        await harness.DescribeFilesAsync(Agent, Una, 1, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/boarding.png", "Booking made for the flight, 4721 again", CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None);
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("grep", """{"pattern":"4721"}"""), ("grep", """{"pattern":"Página dos"}"""), ("grep", """{"pattern":"milk"}""")),
            Steps.Say("Seen."));

        await using (var stream = await world.OpenTurnAsync(hash, prompt: "find it"))
            await stream.ReadToEndAsync();

        var tools = world.Harness.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        tools[0].Should().Contain("/notebook/Camera/boarding.png:1:[the person's words about the picture] Booking made for the flight, 4721 again")
            .And.Contain("/notebook/Camera/luna.png:2:[the image reader's words about the picture] Booking reference 4721");
        tools[1].Should().Contain("/notebook/Documents/policy.pdf:").And.Contain("Página dos: año 2026").And.NotContain("words about the picture");
        tools[2].Should().Contain("/notebook/pancakes.md:3:milk 300 ml").And.Contain("/notebook/shopping/list.txt:2:milk");
    }

    [Fact]
    public async Task Reading_a_picture_names_its_description_beside_the_pictures_own_notes()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna on the beach", CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Call(("read", """{"path":"/notebook/Camera/luna.png"}""")), Steps.Say("Seen."));

        await using (var stream = await world.OpenTurnAsync(hash, prompt: "show me Luna"))
            await stream.ReadToEndAsync();

        world.Harness.Scheduler.Requests.ElementAt(1).Messages.Single(m => m.Role == LlmRole.Tool).Content
            .Should().Contain("Kept 2026-11-20, Girona.").And.Contain("Its description, the person's own words about it: Luna on the beach");
    }

    // ---- the person's side ------------------------------------------------------------------------------

    [Fact]
    public async Task The_person_lists_reads_writes_has_read_again_and_deletes_over_the_routes()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        using var client = world.Client();

        (await client.PostAsync(HarnessRoutes.FileIndexSyncOf(Una), null)).EnsureSuccessStatusCode();
        var embed = await client.PostAsJsonAsync(HarnessRoutes.FileIndexEmbed(Una), new FileIndexLimit { Limit = 64 }, AgentContractsJsonContext.Default.FileIndexLimit);
        var listed = await client.GetFromJsonAsync(HarnessRoutes.FileIndex(Una) + "?kind=picture", AgentContractsJsonContext.Default.FileIndexList);
        var written = await client.PutAsJsonAsync(
            HarnessRoutes.FileIndexDescription(Una), new FileDescriptionWrite { Path = "Camera/luna.png", Text = "Luna on the beach" },
            AgentContractsJsonContext.Default.FileDescriptionWrite);
        var row = await client.GetFromJsonAsync(HarnessRoutes.FileIndexRowOf(Una) + "?path=Camera%2Fluna.png", AgentContractsJsonContext.Default.FileIndexRow);
        var refused = await client.PostAsJsonAsync(HarnessRoutes.FileIndexReread(Una), new FileIndexPath { Path = "Camera/luna.png" }, AgentContractsJsonContext.Default.FileIndexPath);
        var deletedDescription = await client.DeleteAsync(HarnessRoutes.FileIndexDescription(Una) + "?path=Camera%2Fluna.png");
        var reread = await client.PostAsJsonAsync(HarnessRoutes.FileIndexReread(Una), new FileIndexPath { Path = "Camera/luna.png" }, AgentContractsJsonContext.Default.FileIndexPath);
        var rereadAll = await client.PostAsync(HarnessRoutes.FileIndexReread(Una), null);
        var unknown = await client.GetAsync(HarnessRoutes.FileIndexRowOf(Una) + "?path=nothing.png");
        var noPath = await client.GetAsync(HarnessRoutes.FileIndexRowOf(Una));
        var deleted = await client.DeleteAsync(HarnessRoutes.FileIndex(Una));
        var empty = await client.GetFromJsonAsync(HarnessRoutes.FileIndex(Una), AgentContractsJsonContext.Default.FileIndexList);

        embed.EnsureSuccessStatusCode();
        listed!.Mount.Should().Be("/notebook");
        listed.Rows.Select(r => r.Path).Should().Equal("Camera/luna.png", "Camera/boarding.png");
        listed.Counts.Should().ContainSingle(c => c.Kind == FileKinds.Picture).Which.Waiting.Should().Be(2);
        listed.Describing.Should().BeTrue();
        written.EnsureSuccessStatusCode();
        (row!.Text, row.TextBy, row.Read).Should().Be(("Luna on the beach", FileTextSources.Person, true));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the person's own description is deleted before the file is read again");
        deletedDescription.StatusCode.Should().Be(HttpStatusCode.NoContent);
        reread.EnsureSuccessStatusCode();
        (await reread.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.FileIndexSync))!.Changed.Should().Be(1, "a deleted description is read again when the person asks");
        rereadAll.EnsureSuccessStatusCode();
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        noPath.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        empty!.Rows.Should().BeEmpty();
        empty.Counts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_has_no_description_to_write_and_a_deleted_description_is_read_again_when_the_person_asks()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder(), o => o.DescribePictures = true);
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None);

        var document = await harness.WriteFileDescriptionAsync(Agent, Una, "Documents/policy.pdf", "my policy", CancellationToken.None);
        var empty = await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "  ", CancellationToken.None);
        await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/luna.png", "Luna on the beach", CancellationToken.None);
        await harness.ForgetFileDescriptionAsync(Agent, Una, "Camera/luna.png", CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("It is: a picture of a dog."));
        var skipped = await harness.DescribeFilesAsync(Agent, Una, 8, CancellationToken.None);
        await harness.RereadFilesAsync(Agent, Una, null, CancellationToken.None);

        document.Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        empty.Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        skipped.Value.Should().BeEquivalentTo(new FileIndexProgress { Done = 1, Waiting = 0 }, "only the other picture waited; the deleted description is not read again on its own");
        (await harness.ReadFileIndexRowAsync(Agent, Una, "Camera/luna.png", CancellationToken.None)).Value!.Read.Should().BeFalse("read again clears it");
    }

    [Fact]
    public async Task An_agent_with_no_indexed_mount_answers_every_pass_with_a_refusal()
    {
        await using var fx = new HarnessFixture(configure: builder =>
        {
            builder.Services.RemoveAll<ITextEmbedder>();
            builder.Services.AddSingleton<ITextEmbedder>(new TopicEmbedder());
        });
        await fx.RegisterAsync(Profiles.Kgsm());
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        (await harness.SyncFileIndexAsync("kgsm", Una, CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        (await harness.EmbedFilesAsync("kgsm", Una, 8, CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        (await harness.DescribeFilesAsync("kgsm", Una, 8, CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        (await harness.ListFileIndexAsync("kgsm", Una, null, 0, 0, CancellationToken.None)).Value!.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_search_beside_a_message_reads_twelve_files_however_high_the_limit()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder(), o => o.FileMatchLimit = 20);
        await using var _ = world;
        for (var i = 1; i <= 15; i++)
            world.Recipes.Media[$"Camera/p{i:00}.png"] = (FileKinds.Picture, "image/png", Picture(0, version: (byte)i));
        await BringUpToDateAsync(world);

        // "gate" names the boarding topic for the pictures' vectors and no file's name, day or place for the words.
        var reminder = await MessageAsync(world, hash, "which gate was it?");

        reminder.Split('\n').Count(l => l.StartsWith("- /notebook/", StringComparison.Ordinal)).Should().Be(12);
    }

    [Fact]
    public async Task Each_kind_of_file_is_named_by_what_it_is_and_marked_by_the_searches_that_found_it()
    {
        var (world, hash) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        await BringUpToDateAsync(world);

        async Task<(string Line, MemoryUse Use)> FoundAsync(string prompt)
        {
            var id = Guid.NewGuid().ToString("N");
            await using var stream = await world.Harness.OpenTurnAsync(hash, id, prompt, "c-" + id, agent: Agent);
            var frames = await stream.ReadToEndAsync();
            var used = System.Text.Json.JsonSerializer.Deserialize(
                frames.Single(f => f.Event == FrameTypes.MemoryUsed).Data.GetRawText(), AgentContractsJsonContext.Default.MemoryUsedFrame)!.Entries;
            var line = world.Harness.Scheduler.Requests.Last().Messages[^1].Content.Split('\n').First(l => l.StartsWith("- /notebook/", StringComparison.Ordinal));
            return (line, used[0]);
        }

        var document = await FoundAsync("my insurance policy");
        var text = await FoundAsync("pancakes");
        var picture = await FoundAsync("which gate was it?");

        document.Line.Should().Be("- /notebook/Documents/policy.pdf (a document, 2026-11-20, Girona)");
        document.Use.Match.Should().Be(MemoryMatchKinds.Both, "its name holds the word and its name and text the topic");
        text.Line.Should().Be("- /notebook/pancakes.md (a text file)");
        text.Use.Match.Should().Be(MemoryMatchKinds.Words);
        picture.Line.Should().Be("- /notebook/Camera/boarding.png (a picture, 2026-11-20, Girona)");
        picture.Use.Match.Should().Be(MemoryMatchKinds.Meaning);
    }

    [Fact]
    public async Task A_documents_text_is_its_pages_under_their_lines_and_its_vector_is_of_its_name_and_head()
    {
        var embedder = new TopicEmbedder();
        var (world, _) = await ReadyAsync(embedder);
        await using var _ = world;
        world.Recipes.WritePage("long.md", string.Concat(Enumerable.Repeat("0123456789", 25_000)), null);
        await BringUpToDateAsync(world);
        var harness = HarnessOf(world);

        var policy = (await harness.ReadFileIndexRowAsync(Agent, Una, "Documents/policy.pdf", CancellationToken.None)).Value!;
        var longText = (await harness.ReadFileIndexRowAsync(Agent, Una, "long.md", CancellationToken.None)).Value!;

        policy.Text.Should().StartWith("--- Page 1 ---\n").And.Contain("\n\n--- Page 2 ---\n");
        var policyText = policy.Text!;
        embedder.Texts.Should().Contain("title: policy.pdf | text: " + policyText[..Math.Min(2000, policyText.Length)]);
        longText.Text.Should().HaveLength(200_000, "the index keeps at most 200,000 characters of a file's text");
        embedder.Texts.Should().Contain("title: long.md | text: " + longText.Text![..2000], "the vector is of the name and the first 2,000 characters");
    }

    [Fact]
    public async Task A_description_holds_at_most_four_thousand_characters_and_is_kept_trimmed()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var tooLong = await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/clip.mp4", new string('a', 4001), CancellationToken.None);
        var trimmed = await harness.WriteFileDescriptionAsync(Agent, Una, "Camera/clip.mp4", "  Lucia's birthday, the cake  ", CancellationToken.None);

        tooLong.Refusal!.Error.Should().Be(HarnessErrors.BadRequest);
        trimmed.Value!.Text.Should().Be("Lucia's birthday, the cake");
        trimmed.Value.TextBy.Should().Be(FileTextSources.Person);
    }

    [Fact]
    public async Task Three_failures_in_a_row_stop_a_pass_and_the_files_that_failed_wait_for_a_change()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        // Newest first is the day, then the path from last to first: these three come before every other file.
        foreach (var broken in new[] { "zz/1.png", "zz/2.png", "zz/3.png" })
            world.Recipes.Media[broken] = (FileKinds.Picture, "image/png", Picture(0));
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);
        foreach (var broken in new[] { "zz/1.png", "zz/2.png", "zz/3.png" })
            world.Recipes.Media.Remove(broken);

        var stopped = (await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None)).Value!;
        var rest = (await harness.EmbedFilesAsync(Agent, Una, 64, CancellationToken.None)).Value!;

        stopped.Done.Should().Be(0, "the pass stops at its third failure in a row");
        rest.Should().BeEquivalentTo(new FileIndexProgress { Done = 6, Waiting = 0 });
    }

    [Fact]
    public async Task The_list_comes_in_pages_newest_first()
    {
        var (world, _) = await ReadyAsync(new TopicEmbedder());
        await using var _ = world;
        var harness = HarnessOf(world);
        await harness.SyncFileIndexAsync(Agent, Una, CancellationToken.None);

        var first = (await harness.ListFileIndexAsync(Agent, Una, null, 0, 2, CancellationToken.None)).Value!;
        var last = (await harness.ListFileIndexAsync(Agent, Una, null, 6, 2, CancellationToken.None)).Value!;
        var all = (await harness.ListFileIndexAsync(Agent, Una, null, -5, 0, CancellationToken.None)).Value!;

        first.Rows.Select(r => r.Path).Should().Equal("Documents/policy.pdf", "Camera/luna.png");
        first.More.Should().BeTrue();
        last.Rows.Should().ContainSingle();
        last.More.Should().BeFalse();
        all.Rows.Should().HaveCount(7);
        all.Rows.Select(r => r.Path).Should().Equal(
            "Documents/policy.pdf", "Camera/luna.png", "Camera/clip.mp4", "Camera/boarding.png", "shopping/list.txt", "pancakes.md", "kitchen.md");
    }
}
