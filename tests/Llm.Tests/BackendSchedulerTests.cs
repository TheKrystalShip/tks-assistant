using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The scheduler in front of the client: which slot a prompt family runs on, who waits for a busy slot,
/// and what is warmed again when the backend restarts. The client and the topology are fakes.
/// </summary>
public class BackendSchedulerTests
{
    private sealed class Call
    {
        public required IReadOnlyList<LlmMessage> Messages { get; init; }
        public required IReadOnlyList<LlmToolDefinition>? Tools { get; init; }
        public required LlmRequestOptions? Options { get; init; }
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? Slot => Options?.Slot;
        public string Text => Messages[^1].Content ?? "";
    }

    /// <summary>
    /// Records every request. With <see cref="Hold"/> set a request stays running until the test
    /// finishes it; otherwise it answers at once.
    /// </summary>
    private sealed class FakeClient : ILlmClient
    {
        public bool Hold { get; set; }
        public bool Fail { get; set; }
        public List<Call> Calls { get; } = [];

        public async Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = Record(messages, tools, options);
            if (Fail)
                return Result.Failure<LlmResponse>("down");
            if (Hold)
                await call.Finish.Task.WaitAsync(cancellationToken);
            return Result.Success(LlmResponse.Text("ok"));
        }

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = Record(messages, tools, options);
            if (Fail)
                throw new InvalidOperationException("down");
            yield return new LlmStreamChunk("part", null, false);
            if (Hold)
                await call.Finish.Task.WaitAsync(cancellationToken);
            yield return new LlmStreamChunk(null, null, true);
        }

        private Call Record(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options)
        {
            var call = new Call { Messages = messages, Tools = tools, Options = options };
            lock (Calls)
                Calls.Add(call);
            return call;
        }

        public Call[] Snapshot()
        {
            lock (Calls)
                return [.. Calls];
        }
    }

    private sealed class FakeTopology : IBackendTopology
    {
        public int Slots { get; set; } = 2;
        public long Epoch { get; set; }
        public DateTimeOffset? LastRestartSeen { get; set; }
        public int Refreshes { get; private set; }
        public int Unreachable { get; private set; }

        public Task RefreshAsync(bool force, CancellationToken cancellationToken = default)
        {
            Refreshes++;
            return Task.CompletedTask;
        }

        public void ReportUnreachable() => Unreachable++;

        public void Restart()
        {
            Epoch++;
            LastRestartSeen = new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
        }
    }

    private readonly FakeClient _client = new();
    private readonly FakeTopology _topology = new();
    private readonly CapturingLogger<BackendScheduler> _log = new();

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));

    private BackendScheduler Scheduler(SchedulerOptions? options = null) =>
        new(_client, _topology, Options.Create(options ?? new SchedulerOptions()), _log, _clock);

    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(5), Within = TimeSpan.FromSeconds(3);

    private static Task<LlmResponse?> AsideAsync(BackendScheduler scheduler, string family = "a") =>
        scheduler.ChatAsideAsync(family, Prompt("aside"), new LlmRequestOptions { MaxTokens = 32 }, Quiet, Within);

    private static IReadOnlyList<LlmMessage> Prompt(string text) => [LlmMessage.User(text)];

    // ---- slot affinity ----------------------------------------------------------------------

    [Fact]
    public async Task AFamily_ReturnsToTheSlotItFirstTook_AndTheSlotIsOnTheWire()
    {
        using var scheduler = Scheduler();

        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));
        await scheduler.ChatAsync("a", Prompt("3"));
        await scheduler.ChatAsync("b", Prompt("4"));

        _client.Snapshot().Select(c => c.Slot).Should().Equal(0, 1, 0, 1);
        scheduler.State.FamilySlots.Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 });
        scheduler.State.Evictions.Should().Be(0);
        scheduler.State.Oversubscribed.Should().BeFalse();
    }

    [Fact]
    public async Task AServerSharedWithAnotherHarness_IsUsedInItsLastSlotAlone()
    {
        using var scheduler = Scheduler(new SchedulerOptions { LastSlotAlone = true });

        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));
        _topology.Slots = 4;
        _topology.Restart();
        await scheduler.ChatAsync("a", Prompt("3"));

        _client.Snapshot().Select(c => c.Slot).Should().Equal(1, 1, 3);
        scheduler.State.Slots.Should().ContainSingle();
    }

    [Fact]
    public async Task AStreamedRequest_RunsOnTheFamilysSlot_AndHoldsItUntilTheStreamEnds()
    {
        _client.Hold = true;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 4 });

        var stream = scheduler.ChatStreamAsync("a", Prompt("1")).GetAsyncEnumerator();
        await stream.MoveNextAsync();
        scheduler.State.Slots[0].Active.Should().Be(1);

        var second = scheduler.ChatAsync("a", Prompt("2"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        _client.Snapshot()[0].Finish.SetResult();
        (await stream.MoveNextAsync()).Should().BeTrue();
        (await stream.MoveNextAsync()).Should().BeFalse();
        await stream.DisposeAsync();

        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Finish.SetResult();
        (await second).IsSuccess.Should().BeTrue();
        scheduler.State.Slots[0].Active.Should().Be(0);
    }

    [Fact]
    public async Task AFamilyWithoutASlot_TakesTheLeastRecentlyUsedFamilysSlot_AndTheEvictionIsCountedAndLogged()
    {
        using var scheduler = Scheduler();

        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));
        await scheduler.ChatAsync("c", Prompt("3"));   // a is the least recently used: c takes slot 0
        await scheduler.ChatAsync("a", Prompt("4"));   // b is now the least recently used: a takes slot 1

        _client.Snapshot().Select(c => c.Slot).Should().Equal(0, 1, 0, 1);
        scheduler.State.Evictions.Should().Be(2);
        scheduler.State.KnownFamilies.Should().Be(3);
        scheduler.State.Oversubscribed.Should().BeTrue();
        scheduler.State.FamilySlots.Should().BeEquivalentTo(new Dictionary<string, int> { ["c"] = 0, ["a"] = 1 });

        var evictions = _log.Entries.Where(e => e.Message.Contains("lost slot")).ToList();
        evictions.Should().HaveCount(2).And.OnlyContain(e => e.Level == LogLevel.Information);
        evictions[0].Message.Should().Contain("a").And.Contain("c");
    }

    [Fact]
    public async Task AFamilyThatWasUsedLately_KeepsItsSlotWhenANewOneArrives()
    {
        using var scheduler = Scheduler();

        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));
        await scheduler.ChatAsync("a", Prompt("3"));   // a is now more recent than b
        await scheduler.ChatAsync("c", Prompt("4"));   // b loses its slot

        _client.Snapshot().Select(c => c.Slot).Should().Equal(0, 1, 0, 1);
        scheduler.State.FamilySlots.Keys.Should().BeEquivalentTo("a", "c");
    }

    [Fact]
    public async Task AnEvictionPrefersASlotWithNothingRunningOrWaiting()
    {
        _client.Hold = true;
        using var scheduler = Scheduler();

        var a = scheduler.ChatAsync("a", Prompt("1"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);
        var b = scheduler.ChatAsync("b", Prompt("2"));
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Finish.SetResult();
        await b;

        // a is the least recently used family but its slot is busy; c takes b's idle slot instead.
        var c = scheduler.ChatAsync("c", Prompt("3"));
        await Eventually.Holds(() => _client.Snapshot().Length == 3);
        _client.Snapshot()[2].Slot.Should().Be(1);
        scheduler.State.FamilySlots.Keys.Should().BeEquivalentTo("a", "c");

        _client.Snapshot()[0].Finish.SetResult();
        _client.Snapshot()[2].Finish.SetResult();
        await a;
        await c;
    }

    // ---- a backend that is away -------------------------------------------------------------

    [Fact]
    public async Task ARequest_BringsABackendThatIsAwayBack_AndKeepsItWhileItRuns()
    {
        var presence = new FakePresence { Present = false };
        _client.Hold = true;
        using var scheduler = new BackendScheduler(_client, _topology, Options.Create(new SchedulerOptions()), _log, presence: presence);

        var chat = scheduler.ChatAsync("a", Prompt("1"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);

        presence.Returns.Should().Be(1);
        presence.Held.Should().Be(1);
        _client.Snapshot()[0].Finish.SetResult();
        await chat;
        presence.Held.Should().Be(0);
    }

    [Fact]
    public async Task AWarmUp_DoesNotBringABackendBack_AndIsRememberedForItsReturn()
    {
        var presence = new FakePresence();
        using var scheduler = new BackendScheduler(_client, _topology, Options.Create(new SchedulerOptions()), _log, presence: presence);
        await scheduler.WarmAsync("a", "old");
        presence.Present = false;

        (await scheduler.WarmAsync("a", "new")).Value.Should().BeFalse();
        (await scheduler.WarmConversationAsync("a", Prompt("1"))).Value.Should().BeFalse();
        presence.Returns.Should().Be(0);

        presence.ComeBack(DateTimeOffset.MaxValue);
        await scheduler.PendingRewarm;

        _client.Snapshot().Select(c => c.Messages[0].Content).Should().Equal("old", "new");
        scheduler.State.LastRestartSeen.Should().Be(DateTimeOffset.MaxValue, "the slots were emptied");
    }

    [Fact]
    public async Task AFamilyARequestHasUsedSinceTheReturn_IsNotWarmedAgain()
    {
        var presence = new FakePresence();
        using var scheduler = new BackendScheduler(_client, _topology, Options.Create(new SchedulerOptions()), _log, presence: presence);
        await scheduler.WarmAsync("a", "A");
        await scheduler.WarmAsync("b", "B");
        var back = DateTimeOffset.UtcNow;
        await Eventually.Holds(() => DateTimeOffset.UtcNow > back);
        await scheduler.ChatAsync("a", Prompt("1"));

        presence.ComeBack(back);
        await scheduler.PendingRewarm;

        _client.Snapshot().Skip(3).Select(c => c.Messages[0].Content).Should().Equal("B");
    }

    // ---- admission --------------------------------------------------------------------------

    [Fact]
    public async Task ASlotRunsOneRequestAtATime_AndTheRestRunInArrivalOrder()
    {
        _client.Hold = true;
        _topology.Slots = 1;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 4 });

        var first = scheduler.ChatAsync("a", Prompt("first"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);
        var second = scheduler.ChatAsync("a", Prompt("second"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);
        var third = scheduler.ChatAsync("a", Prompt("third"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 2);

        _client.Snapshot().Should().ContainSingle("the others wait for the slot");

        _client.Snapshot()[0].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Text.Should().Be("second");
        scheduler.State.Slots[0].Active.Should().Be(1);

        _client.Snapshot()[1].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 3);
        _client.Snapshot()[2].Text.Should().Be("third");

        _client.Snapshot()[2].Finish.SetResult();
        await Task.WhenAll(first, second, third);
        scheduler.State.Slots[0].Active.Should().Be(0);
    }

    [Fact]
    public async Task TwoFamilies_OnTwoSlots_RunAtTheSameTime()
    {
        _client.Hold = true;
        using var scheduler = Scheduler();

        var a = scheduler.ChatAsync("a", Prompt("1"));
        var b = scheduler.ChatAsync("b", Prompt("2"));
        await Eventually.Holds(() => _client.Snapshot().Length == 2);

        _client.Snapshot().Select(c => c.Slot).Should().BeEquivalentTo(new int?[] { 0, 1 });
        foreach (var call in _client.Snapshot())
            call.Finish.SetResult();
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task AFullQueue_RefusesAtOnce_WithABusyResult()
    {
        _client.Hold = true;
        _topology.Slots = 1;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 1 });

        var running = scheduler.ChatAsync("a", Prompt("1"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);
        var queued = scheduler.ChatAsync("a", Prompt("2"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        var refused = await scheduler.ChatAsync("a", Prompt("3")).WaitAsync(TimeSpan.FromSeconds(5));
        refused.IsFailure.Should().BeTrue();
        refused.Error.Should().Be(BackendBusyException.UserMessage);

        var streamed = async () =>
        {
            await foreach (var _ in scheduler.ChatStreamAsync("a", Prompt("4")))
            {
            }
        };
        await streamed.Should().ThrowAsync<BackendBusyException>();

        scheduler.State.Rejected.Should().Be(2);
        _client.Snapshot().Should().ContainSingle();

        _client.Snapshot()[0].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Finish.SetResult();
        await Task.WhenAll(running, queued);
    }

    [Fact]
    public async Task ACancelledQueuedRequest_LeavesTheQueue_AndNeverReachesTheClient()
    {
        _client.Hold = true;
        _topology.Slots = 1;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 4 });

        var running = scheduler.ChatAsync("a", Prompt("running"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);

        using var cts = new CancellationTokenSource();
        var cancelled = scheduler.ChatAsync("a", Prompt("cancelled"), cancellationToken: cts.Token);
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);
        var survivor = scheduler.ChatAsync("a", Prompt("survivor"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 2);

        cts.Cancel();
        await ((Func<Task>)(async () => await cancelled)).Should().ThrowAsync<OperationCanceledException>();
        scheduler.State.Slots[0].Queued.Should().Be(1);

        _client.Snapshot()[0].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Text.Should().Be("survivor");
        _client.Snapshot()[1].Finish.SetResult();
        await Task.WhenAll(running, survivor);
        _client.Snapshot().Select(c => c.Text).Should().NotContain("cancelled");
    }

    [Fact]
    public async Task ARequestThatEndsOnAFailure_ReleasesItsSlot_AndTellsTheTopology()
    {
        _client.Fail = true;
        _topology.Slots = 1;
        using var scheduler = Scheduler();

        (await scheduler.ChatAsync("a", Prompt("1"))).IsFailure.Should().BeTrue();
        var streamed = async () =>
        {
            await foreach (var _ in scheduler.ChatStreamAsync("a", Prompt("2")))
            {
            }
        };
        await streamed.Should().ThrowAsync<InvalidOperationException>();

        scheduler.State.Slots[0].Active.Should().Be(0);
        _topology.Unreachable.Should().Be(2);
    }

    [Fact]
    public async Task ABackendWithoutSlots_AdmitsUpToItsConcurrency_AndIgnoresFamilies()
    {
        _client.Hold = true;
        _topology.Slots = 0;
        using var scheduler = Scheduler(new SchedulerOptions { Concurrency = 2, MaxQueuePerSlot = 4 });

        var a = scheduler.ChatAsync("a", Prompt("1"));
        var b = scheduler.ChatAsync("b", Prompt("2"));
        var c = scheduler.ChatAsync("c", Prompt("3"));
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        _client.Snapshot().Should().OnlyContain(call => call.Slot == null);
        scheduler.State.FamilySlots.Should().BeEmpty();
        scheduler.State.Evictions.Should().Be(0);
        scheduler.State.Oversubscribed.Should().BeFalse();

        _client.Snapshot()[0].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 3);
        _client.Snapshot()[1].Finish.SetResult();
        _client.Snapshot()[2].Finish.SetResult();
        await Task.WhenAll(a, b, c);
    }

    [Fact]
    public async Task AServerThatReportsMoreSlotsLater_GetsMoreLanes()
    {
        _topology.Slots = 0;
        using var scheduler = Scheduler();

        await scheduler.ChatAsync("a", Prompt("1"));
        _client.Snapshot()[0].Slot.Should().BeNull("a server that has not said how many slots it has is not addressed by slot");

        _topology.Slots = 2;
        await scheduler.ChatAsync("a", Prompt("2"));
        await scheduler.ChatAsync("b", Prompt("3"));

        _client.Snapshot().Select(c => c.Slot).Should().Equal(null, 0, 1);
        scheduler.State.Slots.Should().HaveCount(2);
    }

    // ---- warm-up ----------------------------------------------------------------------------

    private static LlmToolDefinition Tool() =>
        LlmToolDefinition.Create(new Tool("ping"), "Pings.", new LlmToolParameter("target", "Who."));

    [Fact]
    public async Task AWarmUp_IsAOneTokenRequestWithThePrefix_OnTheFamilysSlot()
    {
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("a", Prompt("busy the first slot"));

        var result = await scheduler.WarmAsync("b", "SYSTEM PROMPT", [Tool()], new LlmRequestOptions { Think = false });

        result.IsSuccess.Should().BeTrue();
        var warm = _client.Snapshot()[^1];
        warm.Options!.MaxTokens.Should().Be(1);
        warm.Options.Slot.Should().Be(1, "the family has its own slot");
        warm.Options.Think.Should().BeFalse();
        warm.Messages[0].Role.Should().Be(LlmRole.System);
        warm.Messages[0].Content.Should().Be("SYSTEM PROMPT");
        warm.Messages.Should().HaveCount(2);
        warm.Tools.Should().ContainSingle().Which.Name.Should().Be("ping");
    }

    [Fact]
    public async Task AConversationWarmUp_ReadsTheRequestThenAPlaceholder_InOneToken_OnTheFamilysSlot()
    {
        using var scheduler = Scheduler();
        IReadOnlyList<LlmMessage> request = [LlmMessage.System("SYSTEM"), LlmMessage.User("earlier"), LlmMessage.Assistant("reply")];

        var result = await scheduler.WarmConversationAsync("a", request, [Tool()], new LlmRequestOptions { Think = true });

        result.Value.Should().BeTrue();
        var warm = _client.Snapshot().Should().ContainSingle().Subject;
        warm.Messages.Should().HaveCount(4);
        warm.Messages.Take(3).Should().Equal(request);
        warm.Messages[3].Should().Be(LlmMessage.User(new SchedulerOptions().WarmupMessage));
        warm.Options!.MaxTokens.Should().Be(1);
        warm.Options.WarmsConversation.Should().BeTrue();
        warm.Options.Think.Should().BeTrue();
        warm.Options.Slot.Should().Be(0);
    }

    [Fact]
    public async Task AConversationWarmUp_WaitsForABusySlot_AndRunsWhenItFrees()
    {
        _client.Hold = true;
        using var scheduler = Scheduler();
        var running = scheduler.ChatAsync("a", Prompt("generating"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);

        var warming = scheduler.WarmConversationAsync("a", [LlmMessage.System("SYSTEM")]);
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);
        _client.Hold = false;
        _client.Snapshot()[0].Finish.SetResult();
        await running;

        (await warming).Value.Should().BeTrue();
        _client.Snapshot()[^1].Options!.WarmsConversation.Should().BeTrue();
    }

    [Fact]
    public async Task AConversationWarmUp_GivesWayToARequest_ThatComesWhileItWaits()
    {
        _client.Hold = true;
        using var scheduler = Scheduler();
        var running = scheduler.ChatAsync("a", Prompt("generating"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);
        var warming = scheduler.WarmConversationAsync("a", [LlmMessage.System("SYSTEM")]);
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        var next = scheduler.ChatAsync("a", Prompt("the person's message"));

        (await warming).Value.Should().BeFalse();
        scheduler.State.Slots[0].Queued.Should().Be(1, "only the request waits");
        _client.Hold = false;
        _client.Snapshot()[0].Finish.SetResult();
        await running;
        await next;
        _client.Snapshot().Should().HaveCount(2).And.NotContain(c => c.Options != null && c.Options.WarmsConversation);
    }

    [Fact]
    public async Task AConversationWarmUp_BehindARequestThatWaits_SendsNothing()
    {
        _client.Hold = true;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 4 });
        var running = scheduler.ChatAsync("a", Prompt("generating"));
        await Eventually.Holds(() => _client.Snapshot().Length == 1);
        var waiting = scheduler.ChatAsync("a", Prompt("waiting"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        (await scheduler.WarmConversationAsync("a", [LlmMessage.System("SYSTEM")])).Value.Should().BeFalse();

        scheduler.State.Slots[0].Queued.Should().Be(1);
        _client.Hold = false;
        _client.Snapshot()[0].Finish.SetResult();
        await running;
        await waiting;
    }

    [Fact]
    public async Task AWarmUp_IsRecordedWhenItSucceeds_AndAgainAfterARestartWarmsItAnew()
    {
        using var scheduler = Scheduler();

        scheduler.State.WarmedAt.Should().BeEmpty();
        await scheduler.WarmAsync("a", "SYSTEM A", null);
        var first = scheduler.State.WarmedAt!["a"];

        _topology.Restart();
        await scheduler.CheckBackendAsync();

        scheduler.State.WarmedAt!["a"].Should().BeOnOrAfter(first);
        scheduler.State.WarmedAt.Should().ContainKey("a").And.HaveCount(1);
    }

    [Fact]
    public async Task AFailedWarmUp_IsNotRecordedAsWarm()
    {
        _client.Fail = true;
        using var scheduler = Scheduler();

        await scheduler.WarmAsync("a", "SYSTEM", null);

        scheduler.State.WarmedAt.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedWarmUp_IsReported_AndStillRemembered()
    {
        _client.Fail = true;
        using var scheduler = Scheduler();

        (await scheduler.WarmAsync("a", "SYSTEM", null)).IsFailure.Should().BeTrue();

        _client.Fail = false;
        _topology.Restart();
        await scheduler.CheckBackendAsync();

        _client.Snapshot().Should().HaveCount(2, "the warm-up is sent again once the backend has restarted");
    }

    [Fact]
    public async Task AfterARestart_EveryKnownFamilyIsWarmedAgain_LeastRecentlyUsedFirst()
    {
        using var scheduler = Scheduler();
        await scheduler.WarmAsync("a", "SYSTEM A", [Tool()]);
        await scheduler.WarmAsync("b", "SYSTEM B", null);
        await scheduler.ChatAsync("a", Prompt("a is used after b was warmed"));
        var before = _client.Snapshot().Length;

        _topology.Restart();
        await scheduler.CheckBackendAsync();

        var rewarmed = _client.Snapshot().Skip(before).ToList();
        rewarmed.Select(c => c.Messages[0].Content).Should().Equal("SYSTEM B", "SYSTEM A");
        rewarmed.Should().OnlyContain(c => c.Options!.MaxTokens == 1);
        rewarmed.Select(c => c.Slot).Should().Equal(1, 0);
        rewarmed[1].Tools.Should().ContainSingle();
        scheduler.State.LastRestartSeen.Should().Be(_topology.LastRestartSeen);
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("restarted"));
    }

    [Fact]
    public async Task WhatAPictureCosts_IsMeasuredBeforeAPromptIsWarmed_SoItDoesNotPushThePromptOut()
    {
        var images = new CountingImages(() => _client.Snapshot().Length);
        using var scheduler = new BackendScheduler(
            _client, _topology, Options.Create(new SchedulerOptions()), _log, _clock, presence: null, images);

        await scheduler.WarmAsync("a", "SYSTEM A", null);
        _topology.Restart();
        await scheduler.CheckBackendAsync();

        images.RequestsBefore.Should().Equal(0, 1);
        _client.Snapshot().Should().HaveCount(2);
    }

    private sealed class CountingImages(Func<int> requests) : ILlmImageInput
    {
        /// <summary>How many requests the model server had been sent each time a picture's cost was asked.</summary>
        public List<int> RequestsBefore { get; } = [];

        public ImageInput Current => ImageInput.None;

        public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default)
        {
            RequestsBefore.Add(requests());
            return Task.FromResult(ImageInput.None);
        }
    }

    [Fact]
    public async Task ARestartIsActedOnOnce()
    {
        using var scheduler = Scheduler();
        await scheduler.WarmAsync("a", "SYSTEM A", null);

        _topology.Restart();
        await scheduler.CheckBackendAsync();
        await scheduler.CheckBackendAsync();

        _client.Snapshot().Should().HaveCount(2);
    }

    [Fact]
    public async Task ARequestThatFindsTheBackendRestarted_StartsTheWarmUpsWithoutWaitingForThem()
    {
        using var scheduler = Scheduler();
        await scheduler.WarmAsync("a", "SYSTEM A", null);
        await scheduler.WarmAsync("b", "SYSTEM B", null);

        _topology.Restart();
        var answer = await scheduler.ChatAsync("a", Prompt("hello"));
        answer.IsSuccess.Should().BeTrue();

        await scheduler.PendingRewarm;
        var calls = _client.Snapshot();
        calls.Count(c => c.Options!.MaxTokens == 1).Should().Be(4, "two warm-ups, then both again");
        calls.Count(c => c.Options!.MaxTokens == null).Should().Be(1, "the request itself");
    }

    [Fact]
    public async Task ACancelledRequest_DoesNotCancelTheWarmUpsItStarted()
    {
        using var scheduler = Scheduler();
        await scheduler.WarmAsync("a", "SYSTEM A", null);

        _topology.Restart();
        using var cts = new CancellationTokenSource();
        await scheduler.ChatAsync("a", Prompt("hello"), cancellationToken: cts.Token);
        cts.Cancel();

        await scheduler.PendingRewarm;
        _client.Snapshot().Count(c => c.Options!.MaxTokens == 1).Should().Be(2);
    }

    [Fact]
    public async Task TheStateNamesTheSlotsAndTheirQueues()
    {
        _client.Hold = true;
        using var scheduler = Scheduler(new SchedulerOptions { MaxQueuePerSlot = 4 });

        var one = scheduler.ChatAsync("a", Prompt("1"));
        var two = scheduler.ChatAsync("a", Prompt("2"));
        await Eventually.Holds(() => scheduler.State.Slots[0].Queued == 1);

        var state = scheduler.State;
        state.Slots.Should().Equal(new SlotStatus(0, "a", 1, 1), new SlotStatus(1, null, 0, 0));

        _client.Snapshot()[0].Finish.SetResult();
        await Eventually.Holds(() => _client.Snapshot().Length == 2);
        _client.Snapshot()[1].Finish.SetResult();
        await Task.WhenAll(one, two);
    }

    // ---- requests of no conversation ----------------------------------------------------------

    [Fact]
    public async Task AnAside_RunsInTheUnassignedSlot_AndTheTurnsOwnStaysItsOwn()
    {
        _topology.Slots = 3;
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));

        (await AsideAsync(scheduler))!.Content.Should().Be("ok");
        await scheduler.ChatAsync("a", Prompt("3"));

        _client.Snapshot().Select(c => (c.Text, c.Slot)).Should().Equal(("1", 0), ("2", 1), ("aside", 2), ("3", 0));
        scheduler.State.FamilySlots.Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 });
    }

    [Fact]
    public async Task AnAside_TakesTheSlotLeftAloneLongest_OnceItWasLeftAloneLongEnough()
    {
        _topology.Slots = 3;
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("b", Prompt("1"));
        _clock.Advance(TimeSpan.FromMinutes(2));
        await scheduler.ChatAsync("c", Prompt("2"));
        await scheduler.ChatAsync("a", Prompt("3"));

        _clock.Advance(TimeSpan.FromMinutes(2));
        (await AsideAsync(scheduler)).Should().BeNull("both others were used in the last five minutes");
        _clock.Advance(TimeSpan.FromMinutes(4));
        (await AsideAsync(scheduler)).Should().NotBeNull();
        (await AsideAsync(scheduler)).Should().NotBeNull();

        _client.Snapshot().Where(c => c.Text == "aside").Select(c => c.Slot).Should().Equal([0, 0], "the slot stays unassigned and serves the next");
        scheduler.State.FamilySlots.Should().BeEquivalentTo(new Dictionary<string, int> { ["c"] = 1, ["a"] = 2 });
    }

    [Fact]
    public async Task AnAside_NeverTakesTheTurnsOwnSlot_NorABusyOne()
    {
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("a", Prompt("1"));
        await scheduler.ChatAsync("b", Prompt("2"));
        _clock.Advance(TimeSpan.FromHours(1));
        _client.Hold = true;
        var busy = scheduler.ChatAsync("b", Prompt("3"));
        await Eventually.Holds(() => _client.Snapshot().Length == 3);

        (await AsideAsync(scheduler)).Should().BeNull();
        _client.Snapshot()[2].Finish.SetResult();
        await busy;

        _topology.Slots = 1;
        (await AsideAsync(scheduler)).Should().BeNull("the one slot is the turn's own");
        _topology.Slots = 0;
        (await AsideAsync(scheduler)).Should().BeNull("a backend without slots has nowhere aside");
        _client.Snapshot().Should().HaveCount(3);
    }

    [Fact]
    public async Task AnAside_GivesWayToARequestThatComesForItsSlot()
    {
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("a", Prompt("1"));
        _client.Hold = true;
        var aside = AsideAsync(scheduler);
        await Eventually.Holds(() => _client.Snapshot().Length == 2);

        var request = scheduler.ChatAsync("b", Prompt("2"));

        (await aside).Should().BeNull();
        await Eventually.Holds(() => _client.Snapshot().Length == 3);
        _client.Snapshot()[2].Finish.SetResult();
        (await request).IsSuccess.Should().BeTrue();
        _client.Snapshot().Select(c => c.Slot).Should().Equal(0, 1, 1);
    }

    [Fact]
    public async Task AnAside_ThatTakesTooLongOrFails_AnswersNothing()
    {
        using var scheduler = Scheduler();
        await scheduler.ChatAsync("a", Prompt("1"));
        _client.Hold = true;
        var late = AsideAsync(scheduler);
        await Eventually.Holds(() => _client.Snapshot().Length == 2);

        _clock.Advance(Within);

        (await late).Should().BeNull();
        _client.Hold = false;
        _client.Fail = true;
        (await AsideAsync(scheduler)).Should().BeNull();
        scheduler.State.Slots.Should().OnlyContain(s => s.Active == 0);
    }
}
