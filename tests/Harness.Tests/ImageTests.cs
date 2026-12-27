using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;
using TheKrystalShip.Vision;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Pictures: the tools the model draws and looks with, the form's job, the person's choice to keep or discard,
/// and the removal of what nobody decided on.
/// </summary>
public sealed class ImageTests
{
    private const string Subject = "user-1";
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 14, 3, 0, TimeSpan.Zero);

    private static HarnessFixture Fixture(
        FakeImageBackend backend, SettableClock? clock = null, Action<Dictionary<string, string?>>? shape = null, ICardShare? card = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Images:Enabled"] = "true",
            ["Images:SocketPath"] = "/nowhere/vision.sock",
            ["Images:SweepInterval"] = "00:00:00",
        };
        shape?.Invoke(settings);
        return new HarnessFixture(settings, configure: builder =>
        {
            builder.Services.RemoveAll<IImageBackend>();
            builder.Services.AddSingleton<IImageBackend>(backend);
            if (card is not null)
            {
                builder.Services.RemoveAll<ICardShare>();
                builder.Services.AddSingleton(card);
            }

            if (clock is not null)
            {
                builder.Services.RemoveAll<TimeProvider>();
                builder.Services.AddSingleton<TimeProvider>(clock);
            }
        });
    }

    private static Task<SseStream> DrawAsync(HarnessFixture fx, string hash, string conversation = "c1", string messageId = "m1") =>
        fx.OpenTurnAsync(hash, messageId: messageId, conversation: conversation, shape: r => r.MayDraw = true);

    private static Task<SseStream> FollowAsync(HarnessFixture fx) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Subject)));

    private static async Task<HttpResponseMessage> SubmitAsync(HarnessFixture fx, ImageJobBody job, string conversation = "c1")
    {
        using var client = fx.Client();
        return await client.PostAsync(
            HarnessRoutes.Images(Subject),
            JsonContent.Create(new ImageRequest { ConversationId = conversation, Job = job }, AgentContractsJsonContext.Default.ImageRequest));
    }

    private static async Task<ImageAccepted> AcceptedAsync(HarnessFixture fx, ImageJobBody job, string conversation = "c1")
    {
        var response = await SubmitAsync(fx, job, conversation);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ImageAccepted))!;
    }

    private static async Task<ImageList> ListAsync(HarnessFixture fx, string conversation = "c1") =>
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.ConversationImages(Subject, conversation), AgentContractsJsonContext.Default.ImageList))!;

    private static async Task<HttpStatusCode> PostAsync(HarnessFixture fx, string route, string agent = "kgsm") =>
        (await fx.Client(agent).PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode;

    private static ImageJobBody Roll(string prompt = "spring rolls on a slate plate") => new() { Prompt = prompt };

    private static string Text(ModelRequest request, string tool) =>
        request.Messages.Last(m => m.Role == LlmRole.Tool && m.ToolName?.Name == tool).Content;

    // ---- what is offered ----------------------------------------------------------------------

    private static BaseToolCatalog Catalog(ImageOptions images) => new(
        Options.Create(new HarnessOptions()), Options.Create(new TheKrystalShip.Llm.Conversation.MemoryOptions()),
        Options.Create(new TheKrystalShip.Harness.Search.WebSearchOptions()), Options.Create(images),
        Options.Create(new TheKrystalShip.Llm.Conversation.PersonOptions()));

    [Fact]
    public void The_picture_tools_are_offered_after_question_only_with_a_daemon_socket_configured()
    {
        Catalog(new ImageOptions { SocketPath = "/run/tks-vision/vision.sock" }).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().Equal("remember", "forget", "recall", "search_conversations", "webfetch", "question", "read", "grep", "glob", "todowrite", "monitor", "subagent", "generate_image", "view_image");
        Catalog(new ImageOptions()).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().NotContain(["generate_image", "view_image"], "no socket is no daemon");
        Catalog(new ImageOptions { SocketPath = "/run/x.sock", Enabled = false }).For(Profiles.Kgsm()).Select(t => t.Name)
            .Should().NotContain(["generate_image", "view_image"]);
    }

    [Fact]
    public void The_description_says_what_it_draws_and_what_it_never_asks_for()
    {
        var tool = Catalog(new ImageOptions { SocketPath = "/run/x.sock" }).For(Profiles.Kgsm()).Single(t => t.Name == "generate_image");

        tool.Description.Should().StartWith("Draws one picture").And.Contain("nudity").And.Contain("view_image");
    }

    // ---- the model draws ----------------------------------------------------------------------

    [Fact]
    public async Task A_called_generate_image_draws_keeps_the_picture_undecided_and_states_the_job()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("generate_image", """{"prompt":"spring rolls on a slate plate","aspect":"landscape","seed":42}""")),
            Steps.Say("Here it is."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Type).Should().ContainInOrder(
            "turn.admitted", "image.queued", "image.progress", "image.progress", "image.progress", "image.ready", "tool.success", "turn.final");
        backend.Jobs.Should().ContainSingle().Which.Should().Be(
            new ImageJob("food", "spring rolls on a slate plate", null, 768, 512, 42, 25, 7));

        var progress = frames.Where(f => f.Type == "image.progress").ToList();
        progress[0].Data.GetProperty("step").GetInt32().Should().Be(0, "step 0 is the models loading");
        progress[^1].Data.GetProperty("step").GetInt32().Should().Be(25);
        progress[^1].Data.GetProperty("of").GetInt32().Should().Be(25);

        var ready = frames.Single(f => f.Type == "image.ready");
        var image = ready.Data.GetProperty("image");
        image.GetProperty("state").GetString().Should().Be("undecided");
        image.GetProperty("job").GetProperty("seed").GetInt64().Should().Be(42);
        image.GetProperty("expiresAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero).AddDays(30));

        var success = frames.Single(f => f.Type == "tool.success");
        success.Str("text").Should().StartWith("Generated: image img_")
            .And.Contain("seed: 42").And.Contain("size: 768x512").And.Contain("steps: 25").And.Contain("cfg: 7");
        success.Data.GetProperty("card").GetProperty("id").GetString().Should().Be(ready.Str("imageId"));
        success.Str("tool").Should().Be("generate_image");

        var held = (await ListAsync(fx)).Images.Should().ContainSingle().Subject;
        held.Id.Should().Be(ready.Str("imageId"));
        using var bytes = await fx.Client().GetAsync(HarnessRoutes.ConversationImage(Subject, "c1", held.Id));
        (await bytes.Content.ReadAsByteArrayAsync()).Should().Equal(FakeImageBackend.Picture);
        bytes.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        bytes.Headers.CacheControl!.ToString().Should().Contain("immutable");
    }

    [Fact]
    public async Task The_result_replays_whole_so_a_follow_up_works_from_the_figures()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("generate_image", """{"prompt":"a red kettle"}""")), Steps.Say("Drawn."),
            Steps.Say("Redder, noted."));

        await using (var first = await DrawAsync(fx, hash))
            await first.ReadToEndAsync();
        await using (var second = await DrawAsync(fx, hash, messageId: "m2"))
            await second.ReadToEndAsync();

        var replayed = Text(fx.Scheduler.Requests.Last(), "generate_image");
        replayed.Should().StartWith("Generated: image img_").And.Contain("a red kettle").And.Contain("seed: ")
            .And.NotContain("from an earlier turn");
    }

    [Fact]
    public async Task A_person_the_plugin_did_not_vouch_for_is_refused_and_nothing_is_drawn()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle"}""")), Steps.Say("I cannot."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        backend.Jobs.Should().BeEmpty();
        var failed = frames.Single(f => f.Type == "tool.failed");
        failed.Str("text").Should().StartWith("Failed:").And.Contain("permission");
        frames.Select(f => f.Type).Should().NotContain(t => t.StartsWith("image."));
    }

    [Theory]
    [InlineData("""{"prompt":"a kettle","preset":"portraits"}""", "unknown-preset", "There is no preset \"portraits\". The presets are: food.")]
    [InlineData("""{"prompt":"","aspect":"square"}""", "invalid-job", "prompt: A prompt is needed.")]
    [InlineData("""{"prompt":"a kettle","seed":-3}""", "invalid-job", "seed: A seed is between 0 and")]
    public async Task A_job_that_breaks_a_bound_fails_with_what_to_change_and_draws_nothing(string arguments, string reason, string expected)
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", arguments)), Steps.Say("Sorry."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        backend.Jobs.Should().BeEmpty();
        var failed = frames.Single(f => f.Type == "tool.failed");
        failed.Str("text").Should().StartWith("Failed:").And.Contain(expected).And.Contain("call generate_image again");
        frames.Single(f => f.Type == "image.failed").Str("reason").Should().Be(reason);
    }

    [Fact]
    public async Task A_daemon_that_does_not_answer_is_said_so_and_the_model_is_told_not_to_retry()
    {
        var backend = new FakeImageBackend { Presets = null };
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle"}""")), Steps.Say("No pictures today."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("cannot draw pictures right now").And.Contain("nothing was drawn");
        frames.Single(f => f.Type == "image.failed").Str("reason").Should().Be("unavailable");
    }

    [Fact]
    public async Task A_picture_that_fails_in_the_daemon_is_told_in_words_and_never_in_the_daemons_own()
    {
        var backend = new FakeImageBackend { Failure = new VisionException(FailureReasons.ComfyFailed, "VRAM grow failed at 0xdeadbeef") };
        await using var fx = Fixture(backend);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle"}""")), Steps.Say("It failed."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        var failed = frames.Single(f => f.Type == "image.failed");
        failed.Str("reason").Should().Be("failed");
        failed.Str("message").Should().NotContain("deadbeef");
        (await ListAsync(fx)).Images.Should().BeEmpty();
    }

    // ---- the form's job -----------------------------------------------------------------------

    [Fact]
    public async Task A_submitted_job_runs_in_the_background_reports_on_the_persons_stream_and_is_recorded_as_a_call()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);
        await using var events = await FollowAsync(fx);

        var accepted = await AcceptedAsync(fx, new ImageJobBody { Prompt = "a kettle", Aspect = "portrait", Seed = 9, Steps = 12, Cfg = 5.5 });

        var (updated, before) = await events.UntilAsync("conversation.updated");
        before.Select(f => f.Type).Should().Equal("image.queued", "image.progress", "image.progress", "image.progress", "image.ready");
        before.Should().OnlyContain(f => f.Str("imageId") == accepted.ImageId && f.Str("conversationId") == "c1");
        updated.Str("change").Should().Be("turn");
        backend.Jobs.Single().Should().Be(new ImageJob("food", "a kettle", null, 512, 768, 9, 12, 5.5));

        var history = await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation(Subject, "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        var turn = history!.Entries.Single().Turn!;
        turn.Prompt.Should().Be("a kettle");
        var call = turn.Tools.Single();
        call.Tool.Should().Be("generate_image");
        call.Arguments.GetProperty("seed").GetInt64().Should().Be(9);
        call.Arguments.GetProperty("width").GetInt32().Should().Be(512);
        call.Summary.Should().StartWith("Generated: image " + accepted.ImageId);
        call.Card!.Value.GetProperty("id").GetString().Should().Be(accepted.ImageId);
        call.Class.Should().Be("write");
    }

    [Fact]
    public async Task A_submitted_job_that_breaks_a_bound_is_refused_before_it_runs()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend);

        var response = await SubmitAsync(fx, new ImageJobBody { Prompt = "a kettle", Width = 4000, Height = 4000 });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message
            .Should().Contain("width: A side is between 256 and 1024 pixels");
        backend.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_with_no_daemon_refuses_a_job_as_unavailable_and_lists_no_presets()
    {
        var backend = new FakeImageBackend { Presets = null };
        await using var fx = Fixture(backend);

        (await SubmitAsync(fx, Roll())).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        var presets = await fx.Client().GetFromJsonAsync(HarnessRoutes.ImagePresets(Subject), AgentContractsJsonContext.Default.ImagePresets);
        presets!.Available.Should().BeFalse();
        presets.Presets.Should().BeEmpty();
    }

    /// <summary>A card whose broker gives a drawing job <paramref name="roomMiB"/> beside the resident models.</summary>
    private sealed class FakeCard(int roomMiB, string policy = CardState.Resident) : ICardShare
    {
        public Task<CardState?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<CardState?>(new CardState(
            10000 + 128 + roomMiB, 128,
            [new CardTenant("model-server", policy, 10000, 10000), new CardTenant("vision", "queued", 2114, 0)]));
    }

    [Fact]
    public async Task A_picture_that_fits_only_while_the_language_model_is_lent_is_refused_at_once_and_never_waits_on_its_own_turn()
    {
        var backend = new FakeImageBackend();
        await using var fx = Fixture(backend, card: new FakeCard(1696, CardState.Lending));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle"}""")), Steps.Say("I cannot draw here."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("cannot draw pictures right now");
        backend.Jobs.Should().BeEmpty();
        (await SubmitAsync(fx, Roll())).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_card_whose_broker_cannot_hold_a_drawing_job_draws_nothing_and_one_that_can_draws()
    {
        await using var full = Fixture(new FakeImageBackend(), card: new FakeCard(1696));
        await using var room = Fixture(new FakeImageBackend(), card: new FakeCard(2200));

        var refused = (await full.Client().GetFromJsonAsync(HarnessRoutes.ImagePresets(Subject), AgentContractsJsonContext.Default.ImagePresets))!;
        var offered = (await room.Client().GetFromJsonAsync(HarnessRoutes.ImagePresets(Subject), AgentContractsJsonContext.Default.ImagePresets))!;

        refused.Available.Should().BeFalse();
        offered.Available.Should().BeTrue();
    }

    [Fact]
    public async Task The_presets_carry_what_a_form_is_built_from()
    {
        await using var fx = Fixture(new FakeImageBackend());

        var presets = (await fx.Client().GetFromJsonAsync(HarnessRoutes.ImagePresets(Subject), AgentContractsJsonContext.Default.ImagePresets))!;

        presets.Available.Should().BeTrue();
        var food = presets.Presets.Should().ContainSingle().Subject;
        (food.Id, food.Label, food.DefaultSteps, food.DefaultCfg, food.MaxPixels).Should().Be(("food", "Food photography", 25, 7d, 393_216));
        (food.Landscape.Width, food.Landscape.Height).Should().Be((768, 512));
        presets.Limits.Should().BeEquivalentTo(new ImageLimits
        {
            MaxPromptLength = 1000, MinSteps = 1, MaxSteps = 50, MinCfg = 1, MaxCfg = 20, MinSide = 256, MaxSide = 1024,
            SideMultiple = 8, MaxSeed = uint.MaxValue, MaxJobs = 2,
        });
        presets.UndecidedDays.Should().Be(30);
    }

    // ---- a person's share ---------------------------------------------------------------------

    [Fact]
    public async Task A_person_with_their_share_of_jobs_running_is_told_the_card_is_busy_until_one_ends()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeImageBackend { Hold = (_, ct) => release.Task.WaitAsync(ct) };
        await using var fx = Fixture(backend, shape: s => s["Images:MaxJobsPerPerson"] = "1");
        await using var events = await FollowAsync(fx);

        var first = await AcceptedAsync(fx, Roll());
        await events.UntilAsync("image.progress");

        var refused = await SubmitAsync(fx, Roll("a second one"));
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message.Should().Contain("Try again in a moment");

        release.SetResult();
        await events.UntilAsync("image.ready");
        await Eventually.Holds(async () => (await SubmitAsync(fx, Roll("after"))).StatusCode == HttpStatusCode.Accepted, "the slot is free again");
        first.ImageId.Should().StartWith("img_");
    }

    [Fact]
    public async Task A_job_the_person_withdraws_draws_nothing_and_says_so()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeImageBackend
        {
            Hold = async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
        };
        await using var fx = Fixture(backend);
        await using var events = await FollowAsync(fx);
        var accepted = await AcceptedAsync(fx, Roll());
        await started.Task;

        using var cancelled = await fx.Client().DeleteAsync(HarnessRoutes.Image(Subject, accepted.ImageId));
        cancelled.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var failed = (await events.UntilAsync("image.failed")).Found;
        failed.Str("reason").Should().Be("cancelled");
        failed.Str("imageId").Should().Be(accepted.ImageId);
        (await ListAsync(fx)).Images.Should().BeEmpty();
        using var again = await fx.Client().DeleteAsync(HarnessRoutes.Image(Subject, accepted.ImageId));
        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_person_cannot_withdraw_a_job()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeImageBackend
        {
            Hold = async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
        };
        await using var fx = Fixture(backend);
        var accepted = await AcceptedAsync(fx, Roll());
        await started.Task;

        using var response = await fx.Client().DeleteAsync(HarnessRoutes.Image("user-2", accepted.ImageId));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var otherPlugin = await fx.Client("movies").DeleteAsync(HarnessRoutes.Image(Subject, accepted.ImageId));
        otherPlugin.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var own = await fx.Client().DeleteAsync(HarnessRoutes.Image(Subject, accepted.ImageId));
        own.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ---- keep and discard ---------------------------------------------------------------------

    [Fact]
    public async Task Keeping_a_picture_ends_its_clock_and_tells_the_persons_other_surfaces()
    {
        await using var fx = Fixture(new FakeImageBackend());
        await using var events = await FollowAsync(fx);
        var accepted = await AcceptedAsync(fx, Roll());
        await events.UntilAsync("conversation.updated");

        (await PostAsync(fx, HarnessRoutes.KeepImage(Subject, "c1", accepted.ImageId))).Should().Be(HttpStatusCode.NoContent);

        var kept = (await events.UntilAsync("image.kept")).Found;
        (kept.Str("imageId"), kept.Str("conversationId")).Should().Be((accepted.ImageId, "c1"));
        var held = (await ListAsync(fx)).Images.Single();
        held.State.Should().Be("kept");
        held.ExpiresAt.Should().BeNull();
        (await PostAsync(fx, HarnessRoutes.KeepImage(Subject, "c1", accepted.ImageId))).Should().Be(HttpStatusCode.NoContent, "keeping twice is keeping");
    }

    [Fact]
    public async Task Discarding_deletes_a_picture_at_once_kept_or_not()
    {
        await using var fx = Fixture(new FakeImageBackend());
        await using var events = await FollowAsync(fx);
        var undecided = await AcceptedAsync(fx, Roll("one"));
        var kept = await AcceptedAsync(fx, Roll("two"));
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 2, "both pictures are drawn");
        (await PostAsync(fx, HarnessRoutes.KeepImage(Subject, "c1", kept.ImageId))).Should().Be(HttpStatusCode.NoContent);

        foreach (var id in new[] { undecided.ImageId, kept.ImageId })
            (await PostAsync(fx, HarnessRoutes.DiscardImage(Subject, "c1", id))).Should().Be(HttpStatusCode.NoContent);

        (await ListAsync(fx)).Images.Should().BeEmpty();
        using var read = await fx.Client().GetAsync(HarnessRoutes.ConversationImage(Subject, "c1", undecided.ImageId));
        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var gone = new List<string>();
        while (gone.Count < 2)
            gone.Add((await events.UntilAsync("image.discarded")).Found.Str("imageId")!);
        gone.Should().BeEquivalentTo([undecided.ImageId, kept.ImageId]);
        (await PostAsync(fx, HarnessRoutes.DiscardImage(Subject, "c1", undecided.ImageId))).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_picture_is_its_persons_and_its_conversations_and_its_plugins_alone()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var accepted = await AcceptedAsync(fx, Roll());
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 1, "the picture is drawn");
        var read = HarnessRoutes.ConversationImage(Subject, "c1", accepted.ImageId);

        (await fx.Client().GetAsync(HarnessRoutes.ConversationImage(Subject, "elsewhere", accepted.ImageId))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "another conversation of the person's");
        (await fx.Client().GetAsync(HarnessRoutes.ConversationImage("user-2", "c1", accepted.ImageId))).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "another person");
        (await fx.Client("movies").GetAsync(read)).StatusCode.Should().Be(HttpStatusCode.NotFound, "another plugin");
        (await PostAsync(fx, HarnessRoutes.KeepImage("user-2", "c1", accepted.ImageId))).Should().Be(HttpStatusCode.NotFound);
        (await PostAsync(fx, HarnessRoutes.DiscardImage(Subject, "elsewhere", accepted.ImageId))).Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(fx, "elsewhere")).Images.Should().BeEmpty();
        (await fx.Client(null).GetAsync(read)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "no plugin");
        (await fx.Client().GetAsync(HarnessRoutes.ReviewImage(Subject, "c1", accepted.ImageId))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_branch_holds_the_pictures_of_the_conversation_it_was_made_from()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var accepted = await AcceptedAsync(fx, Roll());
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 1, "the picture is drawn");

        using var branched = await fx.Client().PostAsync(
            HarnessRoutes.Branches(Subject, "c1"),
            JsonContent.Create(
                new BranchConversationRequest { ConversationId = "c2", ThroughRecordId = 1 },
                AgentContractsJsonContext.Default.BranchConversationRequest));
        branched.EnsureSuccessStatusCode();

        var inBranch = (await ListAsync(fx, "c2")).Images.Should().ContainSingle().Subject;
        (inBranch.Id, inBranch.ConversationId).Should().Be((accepted.ImageId, "c1"), "its home conversation, which the card is kept and discarded under");
        (await fx.Client().GetAsync(HarnessRoutes.ConversationImage(Subject, "c2", accepted.ImageId))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- what nobody decided on ---------------------------------------------------------------

    [Fact]
    public async Task An_undecided_picture_is_removed_after_its_days_and_a_kept_one_never_is()
    {
        var clock = new SettableClock(Start);
        await using var fx = Fixture(new FakeImageBackend(), clock);
        await using var events = await FollowAsync(fx);
        var forgotten = await AcceptedAsync(fx, Roll("forgotten"));
        var kept = await AcceptedAsync(fx, Roll("kept"));
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 2, "both pictures are drawn");
        (await PostAsync(fx, HarnessRoutes.KeepImage(Subject, "c1", kept.ImageId))).Should().Be(HttpStatusCode.NoContent);
        var images = fx.Services.GetRequiredService<ImageService>();

        clock.Advance(TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1));
        (await images.SweepAsync(CancellationToken.None)).Should().Be(0, "a day short of the thirty is not yet");

        clock.Advance(TimeSpan.FromSeconds(2));
        (await images.SweepAsync(CancellationToken.None)).Should().Be(1);

        (await ListAsync(fx)).Images.Select(i => i.Id).Should().Equal(kept.ImageId);
        var told = (await events.UntilAsync("image.discarded")).Found;
        (told.Str("imageId"), told.Str("conversationId")).Should().Be((forgotten.ImageId, "c1"), "a picture that expired is told as one discarded");

        clock.Advance(TimeSpan.FromDays(3650));
        (await images.SweepAsync(CancellationToken.None)).Should().Be(0);
    }

    // ---- the model looks ----------------------------------------------------------------------

    [Fact]
    public async Task The_model_looks_at_a_picture_it_drew_and_the_pixels_stay_in_that_turn()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var accepted = await AcceptedAsync(fx, Roll());
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 1, "the picture is drawn");
        fx.Scheduler.Enqueue(
            Steps.Call(("view_image", $$"""{"id":"{{accepted.ImageId}}"}""")), Steps.Say("It looks right."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.success").Str("text").Should().Be($"Shown: image {accepted.ImageId} is attached below for this turn.");
        var second = fx.Scheduler.Requests.Last();
        var shown = second.Messages.Last(m => m.Role == LlmRole.User);
        shown.Images.Should().ContainSingle().Which.Bytes.Should().Equal(FakeImageBackend.Picture);
        shown.Content.Should().Contain("for this turn only");
        frames.Last().Str("text").Should().Be("It looks right.");
    }

    [Fact]
    public async Task The_model_looks_in_a_branch_at_a_picture_of_the_conversation_it_was_made_from()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using (var said = await DrawAsync(fx, hash, messageId: "m0"))
            await said.ReadToEndAsync();
        var accepted = await AcceptedAsync(fx, Roll());
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 1, "the picture is drawn");
        using var branched = await fx.Client().PostAsync(
            HarnessRoutes.Branches(Subject, "c1"),
            JsonContent.Create(
                new BranchConversationRequest { ConversationId = "c2" },
                AgentContractsJsonContext.Default.BranchConversationRequest));
        branched.EnsureSuccessStatusCode();
        fx.Scheduler.Enqueue(Steps.Call(("view_image", $$"""{"id":"{{accepted.ImageId}}"}""")), Steps.Say("It looks right."));

        await using var stream = await DrawAsync(fx, hash, conversation: "c2");
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Images.Should().ContainSingle().Which.Bytes.Should().Equal(FakeImageBackend.Picture);
    }

    [Fact]
    public async Task A_model_that_reads_no_pictures_is_told_to_work_from_the_job()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var accepted = await AcceptedAsync(fx, Roll());
        await Eventually.Holds(async () => (await ListAsync(fx)).Images.Count == 1, "the picture is drawn");
        fx.Images.Input = new ImageInput(false, 0);
        fx.Scheduler.Enqueue(Steps.Call(("view_image", $$"""{"id":"{{accepted.ImageId}}"}""")), Steps.Say("I cannot see it."));

        await using var stream = await DrawAsync(fx, hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("cannot read pictures").And.Contain("job");
        fx.Scheduler.Requests.Last().Messages.Should().OnlyContain(m => m.Images == null || m.Images.Count == 0);
    }

    [Fact]
    public async Task A_picture_of_another_conversation_or_person_is_not_shown()
    {
        await using var fx = Fixture(new FakeImageBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var accepted = await AcceptedAsync(fx, Roll(), conversation: "elsewhere");
        await Eventually.Holds(async () => (await ListAsync(fx, "elsewhere")).Images.Count == 1, "the picture is drawn");
        fx.Scheduler.Enqueue(Steps.Call(("view_image", $$"""{"id":"{{accepted.ImageId}}"}""")), Steps.Say("Nothing there."));

        await using var stream = await DrawAsync(fx, hash, conversation: "c1");
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("holds no picture with the id");
        fx.Scheduler.Requests.Last().Messages.Should().OnlyContain(m => m.Images == null || m.Images.Count == 0);
    }

    // ---- the contract -------------------------------------------------------------------------
}
