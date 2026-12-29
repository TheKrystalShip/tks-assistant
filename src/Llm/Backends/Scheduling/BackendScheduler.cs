using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>
/// The scheduler in front of <see cref="ILlmClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Slots.</b> llama-server keeps one KV cache per slot and a request can name the slot it wants
/// (<c>id_slot</c>). A prompt family that always lands on the same slot finds its prefix cached; a
/// slot that alternates between two families re-reads a whole prompt on every change (about 9 s for a
/// 10k-token one). The scheduler therefore keeps a family-to-slot map over the server's slots. A family
/// without a slot takes an unassigned one, else the slot of the least recently used family, and that
/// eviction is counted and logged so the harness can say the families outnumber the slots.
/// </para>
/// <para>
/// <b>Admission.</b> A slot runs one request at a time. The rest wait in a bounded FIFO queue per slot,
/// and a request that finds it full fails at once. A queued request that is cancelled leaves the queue.
/// A backend without slots is one lane that admits <see cref="SchedulerOptions.Concurrency"/> requests
/// and ignores families.
/// </para>
/// <para>
/// <b>Asides.</b> A short request of the harness's own that belongs to no conversation runs in a slot nobody talks in
/// (<see cref="ChatAsideAsync"/>), never in the slot of the turn that asks for it, whose cached conversation it would push
/// out. The server keeps one prompt a slot, so a family that gives its slot up is read again on its next turn; the slot then
/// stays unassigned and serves the asides that follow.
/// </para>
/// <para>
/// <b>Restarts.</b> A restart empties every cache. The topology says when one happened (the server
/// stopped answering and answers again, or its slot count or window changed), and the scheduler then
/// sends every remembered warm-up again, least recently used family first. What a picture costs is measured before
/// a warm-up (<see cref="ILlmImageInput"/>): the measurement takes a slot, and after it would push the warmed prompt out.
/// </para>
/// <para>
/// <b>A backend that is away.</b> A request brings it back (<see cref="IBackendPresence"/>); a warm-up does not. It comes
/// back with every cache empty, and the families that hold a slot are warmed again once no turn runs, except those a
/// request has used since: the person who waited for the backend is answered before anything is warmed.
/// </para>
/// </remarks>
public sealed class BackendScheduler : IBackendScheduler, IDisposable
{
    private readonly ILlmClient _client;
    private readonly IBackendTopology _topology;
    private readonly SchedulerOptions _options;
    private readonly ILogger<BackendScheduler> _logger;
    private readonly TimeProvider _clock;
    private readonly IBackendPresence _presence;
    private readonly ILlmImageInput? _images;
    private readonly CancellationTokenSource _shutdown = new();

    private readonly object _gate = new();
    private Lane[] _lanes = [new Lane(null)];
    private bool _slotted;
    private readonly Dictionary<string, FamilyInfo> _families = new(StringComparer.Ordinal);
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WarmPayload> _warm = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _warmedAt = new(StringComparer.Ordinal);
    private long _tick;
    private long _evictions;
    private long _rejected;
    private long _seenEpoch;
    private DateTimeOffset? _lastRestart;
    private Task _rewarm = Task.CompletedTask;

    public BackendScheduler(
        ILlmClient client,
        IBackendTopology topology,
        IOptions<SchedulerOptions> options,
        ILogger<BackendScheduler> logger,
        TimeProvider? clock = null,
        IBackendPresence? presence = null,
        ILlmImageInput? images = null)
    {
        _images = images;
        _presence = presence ?? AlwaysPresent.Instance;
        _presence.Quiet += WarmAfterReturn;
        _clock = clock ?? TimeProvider.System;
        _client = client;
        _topology = topology;
        _options = options.Value;
        _logger = logger;
        _seenEpoch = topology.Epoch;
        _lanes = BuildLanes(_lanes, topology.Slots, out _slotted);
    }

    /// <summary>The re-warm a restart started, which is complete when none is running.</summary>
    internal Task PendingRewarm
    {
        get { lock (_gate) return _rewarm; }
    }

    public SchedulerState State
    {
        get
        {
            lock (_gate)
            {
                var slots = _lanes
                    .Select(l => new SlotStatus(l.Slot, l.Family, l.Active, l.Queue.Count))
                    .ToList();
                var families = _lanes
                    .Where(l => l.Family is not null && l.Slot is not null)
                    .ToDictionary(l => l.Family!, l => l.Slot!.Value, StringComparer.Ordinal);
                return new SchedulerState(
                    slots, families, _known.Count, _evictions, _rejected, LastEmptied,
                    new Dictionary<string, DateTimeOffset>(_warmedAt, StringComparer.Ordinal));
            }
        }
    }

    public async Task<Result<LlmResponse>> ChatAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IDisposable here;
        try
        {
            here = await _presence.EnterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BackendAwayException away)
        {
            return Result.Failure<LlmResponse>(away.Message);
        }

        using var present = here;
        Lease lease;
        try
        {
            await CheckRestartAsync(force: false, awaitRewarm: false, cancellationToken).ConfigureAwait(false);
            lease = await AcquireAsync(Normalize(family), cancellationToken).ConfigureAwait(false);
        }
        catch (BackendBusyException busy)
        {
            return Result.Failure<LlmResponse>(busy.Message);
        }

        using (lease)
        {
            var result = await _client
                .ChatAsync(messages, tools, WithSlot(options, lease.Slot), cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
                _topology.ReportUnreachable();
            return result;
        }
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var present = await _presence.EnterAsync(cancellationToken).ConfigureAwait(false);
        await CheckRestartAsync(force: false, awaitRewarm: false, cancellationToken).ConfigureAwait(false);
        using var lease = await AcquireAsync(Normalize(family), cancellationToken).ConfigureAwait(false);

        await using var chunks = _client
            .ChatStreamAsync(messages, tools, WithSlot(options, lease.Slot), cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            bool advanced;
            try
            {
                advanced = await chunks.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _topology.ReportUnreachable();
                throw;
            }

            if (!advanced)
                yield break;
            yield return chunks.Current;
        }
    }

    public async Task<Result<bool>> WarmAsync(
        string family,
        string systemPrompt,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        family = Normalize(family);

        // A restart seen now re-warms the families known before this one; this one is warmed below.
        await CheckRestartAsync(force: false, awaitRewarm: false, cancellationToken).ConfigureAwait(false);

        var payload = new WarmPayload(family, systemPrompt, tools, options);
        lock (_gate)
            _warm[family] = payload;

        return await SendWarmupAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> WarmConversationAsync(
        string family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var present = _presence.TryEnter();
        if (present is null)
            return Result.Success(false);

        family = Normalize(family);
        Task<Lease> admitted;
        lock (_gate)
        {
            SyncLayout();
            var lane = Assign(family);
            if (lane.Active < lane.Capacity && lane.Queue.Count == 0)
                admitted = Task.FromResult(Take(lane));
            else if (lane.Queue.Any(w => !w.Standby))
                return Result.Success(false);
            else
            {
                // Behind what the slot runs now (another warm-up, a turn ending), until a request comes for the slot.
                var waiter = new Waiter(lane, standby: true);
                waiter.Node = lane.Queue.AddLast(waiter);
                admitted = WaitAsync(waiter, cancellationToken);
            }
        }

        Lease lease;
        try
        {
            lease = await admitted.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result.Success(false);
        }

        using (lease)
        {
            // The placeholder ends the request on a person's message, as the next one will: a chat template renders
            // the prefix the same, and llama-server keeps a checkpoint where the real message diverges.
            List<LlmMessage> request = [.. messages, LlmMessage.User(_options.WarmupMessage)];
            var warming = (options ?? new LlmRequestOptions()) with { MaxTokens = 1, WarmsConversation = true };
            var result = await _client
                .ChatAsync(request, tools, WithSlot(warming, lease.Slot), cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
                return Result.Failure<bool>(result.Error!);
            return Result.Success(true);
        }
    }

    public async Task<LlmResponse?> ChatAsideAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        LlmRequestOptions? options,
        TimeSpan quiet,
        TimeSpan within,
        CancellationToken cancellationToken = default)
    {
        using var present = _presence.TryEnter();
        if (present is null)
            return null;

        using var late = new CancellationTokenSource(within, _clock);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
        Lane lane;
        Lease lease;
        lock (_gate)
        {
            SyncLayout();
            if (LaneAside(Normalize(family), quiet) is not { } free)
                return null;
            lane = free;
            if (lane.Family is { } gone)
            {
                _families[gone].Lane = null;
                _warmedAt.Remove(gone);
                lane.Family = null;
                _logger.LogInformation(
                    "Prompt family {Family} gave slot {Slot} to a request that belongs to no conversation, and is read again on its next turn", gone, lane.Slot);
            }

            lane.Aside = stopped;
            lease = Take(lane);
        }

        using (lease)
        {
            try
            {
                var result = await _client.ChatAsync(messages, null, WithSlot(options, lease.Slot), stopped.Token).ConfigureAwait(false);
                return result.IsFailure ? null : result.Value;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                lock (_gate)
                    lane.Aside = null;
            }
        }
    }

    // A slot with nothing running or waiting that is not the family's own: one no family holds, else the one left alone longest
    // when that is long enough. Under the gate.
    private Lane? LaneAside(string family, TimeSpan quiet)
    {
        if (!_slotted)
            return null;
        // A family with no slot yet has nothing cached to lose, and takes for its turn the slot this one leaves unassigned.
        var own = _families.TryGetValue(family, out var info) ? info.Lane : null;
        var free = _lanes.Where(l => l != own && l.Active == 0 && l.Queue.Count == 0).ToList();
        return free.FirstOrDefault(l => l.Family is null)
            ?? free.Where(l => _clock.GetUtcNow() - l.LeftAt >= quiet).MinBy(l => l.LeftAt);
    }

    public Task CheckBackendAsync(CancellationToken cancellationToken = default) =>
        CheckRestartAsync(force: true, awaitRewarm: true, cancellationToken);

    public void Dispose()
    {
        _presence.Quiet -= WarmAfterReturn;
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private static string Normalize(string? family) =>
        string.IsNullOrWhiteSpace(family) ? IBackendScheduler.DefaultFamily : family;

    private static LlmRequestOptions? WithSlot(LlmRequestOptions? options, int? slot) =>
        slot is null ? options : (options ?? new LlmRequestOptions()) with { Slot = slot };

    // ---- warm-up and restart ----------------------------------------------------------------

    // When the caches were last emptied, by a restart or by the server having been away.
    private DateTimeOffset? LastEmptied =>
        _presence.CameBackAt is { } back && (_lastRestart is not { } restart || back > restart) ? back : _lastRestart;

    // The server came back with empty slots and nobody is being answered: each family that holds a slot is read into it
    // again, unless a request has been there since.
    private void WarmAfterReturn()
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested)
                return;

            var back = _presence.CameBackAt ?? DateTimeOffset.MinValue;
            var payloads = _lanes
                .Where(l => l.Family is not null && l.Active == 0 && l.Queue.Count == 0)
                .Where(l => _families.TryGetValue(l.Family!, out var info) && info.UsedAt < back)
                .Select(l => _warm.GetValueOrDefault(l.Family!))
                .OfType<WarmPayload>()
                .ToList();
            if (payloads.Count == 0)
                return;

            _logger.LogInformation("The model server is back; warming {Count} of its slots", payloads.Count);
            _rewarm = RewarmAsync(payloads, _shutdown.Token);
        }
    }

    private async Task<Result<bool>> SendWarmupAsync(WarmPayload payload, CancellationToken cancellationToken)
    {
        using var present = _presence.TryEnter();
        if (present is null)
            return Result.Success(false);

        Lease lease;
        try
        {
            lease = await AcquireAsync(payload.Family, cancellationToken).ConfigureAwait(false);
        }
        catch (BackendBusyException busy)
        {
            return Result.Failure<bool>(busy.Message);
        }

        using (lease)
        {
            if (_images is not null)
                await _images.GetAsync(cancellationToken).ConfigureAwait(false);

            var messages = new List<LlmMessage>
            {
                LlmMessage.System(payload.SystemPrompt),
                LlmMessage.User(_options.WarmupMessage),
            };
            var options = (payload.Options ?? new LlmRequestOptions()) with { MaxTokens = 1 };

            var result = await _client
                .ChatAsync(messages, payload.Tools, WithSlot(options, lease.Slot), cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                _topology.ReportUnreachable();
                return Result.Failure<bool>(result.Error!);
            }

            lock (_gate)
                _warmedAt[payload.Family] = _clock.GetUtcNow();
            return Result.Success(true);
        }
    }

    /// <summary>
    /// Refreshes the topology and, when its epoch moved since the last look, starts warming every
    /// known family again. The warm-ups run on the scheduler's own lifetime, because the request that
    /// noticed the restart has its own and may be cancelled.
    /// </summary>
    private async Task CheckRestartAsync(bool force, bool awaitRewarm, CancellationToken cancellationToken)
    {
        await _topology.RefreshAsync(force, cancellationToken).ConfigureAwait(false);

        Task rewarm;
        lock (_gate)
        {
            SyncLayout();

            var epoch = _topology.Epoch;
            if (epoch != _seenEpoch)
            {
                _seenEpoch = epoch;
                _lastRestart = _topology.LastRestartSeen;
                var payloads = _warm.Values
                    .OrderBy(p => _families.TryGetValue(p.Family, out var info) ? info.LastUsed : 0)
                    .ToList();

                _logger.LogInformation(
                    "The model server restarted; warming {Count} prompt famil{Plural} again",
                    payloads.Count, payloads.Count == 1 ? "y" : "ies");

                _rewarm = RewarmAsync(payloads, _shutdown.Token);
            }

            rewarm = _rewarm;
        }

        if (awaitRewarm)
            await rewarm.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RewarmAsync(IReadOnlyList<WarmPayload> payloads, CancellationToken cancellationToken)
    {
        await Task.Yield();
        foreach (var payload in payloads)
        {
            try
            {
                var result = await SendWarmupAsync(payload, cancellationToken).ConfigureAwait(false);
                if (result.IsFailure)
                    _logger.LogWarning(
                        "Could not warm prompt family {Family} after the restart: {Error}", payload.Family, result.Error);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not warm prompt family {Family} after the restart", payload.Family);
            }
        }
    }

    // ---- slots and admission ----------------------------------------------------------------

    private sealed class Lane(int? slot)
    {
        public int? Slot { get; set; } = slot;
        public int Capacity { get; set; } = 1;
        public int Active { get; set; }
        public string? Family { get; set; }

        /// <summary>When a request last ended here, or was last admitted.</summary>
        public DateTimeOffset LeftAt { get; set; } = DateTimeOffset.MinValue;

        /// <summary>Stops the request of no conversation that runs here (<see cref="ChatAsideAsync"/>); null when none does.</summary>
        public CancellationTokenSource? Aside { get; set; }

        public LinkedList<Waiter> Queue { get; } = new();
    }

    private sealed class FamilyInfo
    {
        public Lane? Lane { get; set; }
        public long LastUsed { get; set; }
        public DateTimeOffset UsedAt { get; set; }
    }

    private sealed class Waiter(Lane lane, bool standby = false)
    {
        public Lane Lane { get; set; } = lane;

        /// <summary>A conversation warm-up, which waits only while no request does: a request's arrival drops it.</summary>
        public bool Standby { get; } = standby;

        public LinkedListNode<Waiter>? Node { get; set; }
        public TaskCompletionSource<Lease> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record WarmPayload(
        string Family,
        string SystemPrompt,
        IReadOnlyList<LlmToolDefinition>? Tools,
        LlmRequestOptions? Options);

    private sealed class Lease(BackendScheduler scheduler, Lane lane) : IDisposable
    {
        private int _released;

        public int? Slot { get; } = lane.Slot;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                scheduler.Release(lane);
        }
    }

    /// <summary>
    /// The lanes for a server with <paramref name="slots"/> slots: one per slot, or a single lane when
    /// the server has none or has not said. Lanes that exist already are kept, so a request running on
    /// one is still counted.
    /// </summary>
    private Lane[] BuildLanes(Lane[] current, int slots, out bool slotted)
    {
        slotted = slots > 0;
        var count = LaneCount(slots);
        var first = slotted ? slots - count : 0;
        var lanes = new Lane[count];
        for (var i = 0; i < count; i++)
        {
            lanes[i] = i < current.Length ? current[i] : new Lane(null);
            lanes[i].Slot = slotted ? first + i : null;
            lanes[i].Capacity = slotted ? 1 : Math.Max(1, _options.Concurrency);
        }

        return lanes;
    }

    private int LaneCount(int slots) => slots > 0 && !_options.LastSlotAlone ? slots : 1;

    /// <summary>
    /// Brings the lanes in line with the topology's slot count. A lane that disappears hands its
    /// waiters to the first lane and releases its family; a slot count that changes is a restart in
    /// everything but name, and the topology reports it as one.
    /// </summary>
    private void SyncLayout()
    {
        var slots = _topology.Slots;
        if (LaneCount(slots) == _lanes.Length && (slots > 0) == _slotted && (slots == 0 || _lanes[^1].Slot == slots - 1))
            return;

        var old = _lanes;
        _lanes = BuildLanes(old, slots, out _slotted);

        for (var i = _lanes.Length; i < old.Length; i++)
        {
            while (old[i].Queue.First is { } node)
            {
                old[i].Queue.RemoveFirst();
                node.Value.Lane = _lanes[0];
                node.Value.Node = _lanes[0].Queue.AddLast(node.Value);
            }
        }

        foreach (var info in _families.Values)
            if (info.Lane is not null && !_lanes.Contains(info.Lane))
                info.Lane = null;

        if (!_slotted)
        {
            _families.Clear();
            _lanes[0].Family = null;
        }
    }

    private Lane Assign(string family)
    {
        _known.Add(family);
        if (!_slotted)
            return _lanes[0];

        _tick++;
        if (_families.TryGetValue(family, out var info) && info.Lane is { } held)
        {
            info.LastUsed = _tick;
            info.UsedAt = _clock.GetUtcNow();
            return held;
        }

        // One where a request of no conversation runs is taken last: the newcomer would have to wait for it to stop.
        var lane = _lanes.Where(l => l.Family is null).MinBy(l => l.Active);
        if (lane is null)
        {
            // The least recently used family loses its slot; a slot with nothing running or waiting is
            // preferred, because taking a busy one queues the newcomer behind a generation it has no
            // part in.
            var idle = _lanes.Where(l => l.Active == 0 && l.Queue.Count == 0).ToList();
            IEnumerable<Lane> pool = idle.Count > 0 ? idle : _lanes;
            lane = pool.MinBy(l => _families[l.Family!].LastUsed)!;

            var evicted = lane.Family!;
            _families[evicted].Lane = null;
            _evictions++;
            _logger.LogInformation(
                "Prompt family {Evicted} lost slot {Slot} to {Family}: {Known} families share {Slots} slots",
                evicted, lane.Slot, family, _known.Count, _lanes.Length);
        }

        lane.Family = family;
        if (info is null)
            _families[family] = info = new FamilyInfo();
        info.Lane = lane;
        info.LastUsed = _tick;
        info.UsedAt = _clock.GetUtcNow();
        return lane;
    }

    private Task<Lease> AcquireAsync(string family, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        lock (_gate)
        {
            SyncLayout();
            var lane = Assign(family);
            DropStandby(lane);
            // A request of no conversation gives way to one that has come for its slot.
            _ = lane.Aside?.CancelAsync();

            if (lane.Active < lane.Capacity && lane.Queue.Count == 0)
                return Task.FromResult(Take(lane));

            if (lane.Queue.Count >= _options.MaxQueuePerSlot)
            {
                _rejected++;
                _logger.LogWarning(
                    "Refusing a request for family {Family}: {Queued} already wait for slot {Slot}",
                    family, lane.Queue.Count, lane.Slot);
                throw new BackendBusyException();
            }

            waiter = new Waiter(lane);
            waiter.Node = lane.Queue.AddLast(waiter);
        }

        return WaitAsync(waiter, cancellationToken);
    }

    // A request has come for the lane: the warm-ups waiting there give way, so none stands ahead of it. Under the gate.
    private static void DropStandby(Lane lane)
    {
        for (var node = lane.Queue.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Standby)
            {
                lane.Queue.Remove(node);
                node.Value.Node = null;
                node.Value.Completion.TrySetCanceled();
            }

            node = next;
        }
    }

    // Admits a request to a lane with room; under the gate.
    private Lease Take(Lane lane)
    {
        lane.Active++;
        lane.LeftAt = _clock.GetUtcNow();
        return new Lease(this, lane);
    }

    private async Task<Lease> WaitAsync(Waiter waiter, CancellationToken cancellationToken)
    {
        await using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (waiter.Node is null)
                    return;
                waiter.Lane.Queue.Remove(waiter.Node);
                waiter.Node = null;
            }

            waiter.Completion.TrySetCanceled(cancellationToken);
        });

        return await waiter.Completion.Task.ConfigureAwait(false);
    }

    private void Release(Lane lane)
    {
        lock (_gate)
        {
            lane.Active--;
            lane.LeftAt = _clock.GetUtcNow();
            while (lane.Active < lane.Capacity && lane.Queue.First is { } node)
            {
                lane.Queue.RemoveFirst();
                node.Value.Node = null;
                lane.Active++;
                node.Value.Completion.TrySetResult(new Lease(this, lane));
            }
        }
    }
}
