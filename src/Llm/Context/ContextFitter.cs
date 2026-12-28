using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Context;

/// <summary>What a request has to be fitted: the messages, the tools beside them, and where they came from.</summary>
public sealed record ContextFitRequest
{
    public required string Plugin { get; init; }

    public required string ConversationId { get; init; }

    /// <summary>The prompt family the request runs under; its slot's window is the limit.</summary>
    public required string Family { get; init; }

    /// <summary>
    /// The request's messages: the system prompt, the replayed history, then the turn's own messages.
    /// Fitting rewrites this list in place.
    /// </summary>
    public required List<LlmMessage> Messages { get; init; }

    /// <summary>The tools offered with the request; they count against the window.</summary>
    public IReadOnlyList<LlmToolDefinition>? Tools { get; init; }

    /// <summary>
    /// The index in <see cref="Messages"/> of the first message that belongs to the running turn (its
    /// context and prompt). Everything between the system prompt and here is replayed history, which a
    /// summary may replace; everything from here is the turn, which is never summarized.
    /// </summary>
    public required int TurnStart { get; init; }

    /// <summary>Whether the history was replayed with speakers named.</summary>
    public bool AttributeSpeakers { get; init; }

    /// <summary>
    /// The backend refused this request as too large. The request is then reduced as far as the stages
    /// allow, whatever the estimate says.
    /// </summary>
    public bool Overflowed { get; init; }

    /// <summary>Whether a model call may be spent on a summary.</summary>
    public bool AllowSummary { get; init; } = true;

    /// <summary>Whether what is cleared stays out of the conversation's later requests; a turn that leaves nothing behind keeps nothing.</summary>
    public bool Keep { get; init; } = true;

    /// <summary>Whether the request runs with reasoning on; the chat template renders the prompt differently when it does.</summary>
    public bool Think { get; init; }
}

/// <summary>What fitting a request did.</summary>
/// <param name="TurnStart">Where the running turn now begins in the request's messages.</param>
/// <param name="EstimatedTokens">The request's estimated size after fitting.</param>
/// <param name="BudgetTokens">The window less the reply reserve.</param>
/// <param name="ClearedOutputs">How many tool outputs stage 1 replaced with a placeholder.</param>
/// <param name="Summarized">Whether stage 2 wrote a checkpoint.</param>
/// <param name="SummaryFailed">Whether stage 2 was needed and a checkpoint could not be written.</param>
public sealed record ContextFit(
    int TurnStart, int EstimatedTokens, int BudgetTokens, int ClearedOutputs, bool Summarized, bool SummaryFailed)
{
    /// <summary>Whether the request fits its budget.</summary>
    public bool Fits => EstimatedTokens <= BudgetTokens;

    /// <summary>Whether fitting changed the request.</summary>
    public bool Changed => ClearedOutputs > 0 || Summarized;

    /// <summary>Whether the request leaves the model the least room to answer (<see cref="ContextOptions.LeastReplyFraction"/>).</summary>
    public bool Answerable { get; init; } = true;
}

/// <summary>What stage 1 found and did.</summary>
/// <param name="Window">The slot's window.</param>
/// <param name="Budget">The window less the reply reserve.</param>
/// <param name="Estimate">The request's estimated size after clearing.</param>
/// <param name="Cleared">How many tool outputs were replaced with a placeholder.</param>
/// <param name="NeedsSummary">Whether a checkpoint is still needed and allowed.</param>
/// <param name="PerImage">The tokens an image in the request counts as; 0 when it carries none the model reads.</param>
public sealed record ContextClearing(int Window, int Budget, int Estimate, int Cleared, bool NeedsSummary, int PerImage = 0)
{
    /// <summary>Whether the request leaves the model the least room to answer (<see cref="ContextOptions.LeastReplyFraction"/>).</summary>
    public bool Answerable { get; init; } = true;

    /// <summary>What stage 1 took out and stage 2 has yet to keep; nothing when it is kept already.</summary>
    internal ClearedContext Taken { get; init; } = ClearedContext.Nothing;

    internal ContextFit ToFit(int turnStart) => new(turnStart, Estimate, Budget, Cleared, false, false) { Answerable = Answerable };
}

/// <summary>
/// Keeps a request inside the window of its slot, deciding before the request is sent. The request's
/// size is counted exactly when the backend has a counter (<see cref="ILlmTokenCounter"/>), whose cache makes a
/// request cost the counting of its new messages, and otherwise estimated (<see cref="TokenCalibration"/>); it is
/// compared with the window less a reserve for the reply. Over budget, it works in two stages and stops at the first that
/// is enough. The first goes on past the budget to <see cref="ContextOptions.ClearToFraction"/> of it, and what it took out is
/// kept with the conversation, so that the requests after it begin with the same text:
/// <list type="number">
/// <item>Hermes Agent's prune, with no model call: a tool result repeated byte for byte is kept once, its
/// older copies replaced with a reference to the newer; then results older than the protected tail of
/// newest messages are replaced with Hermes's one-line account of the call, oldest first, each naming the
/// path of its result so <c>read</c> reads it again; then the replayed history's images, oldest first,
/// each standing as a line that names it (<see cref="AttachmentMessage.Hidden"/>). The running turn's
/// images stay, and so do a skill's instructions; a question and the account of a picture are never cleared.</item>
/// <item>Fold the replayed history into a checkpoint summary (<see cref="IConversationCompactor"/>),
/// keeping a verbatim tail of whole turns, and rebuild the request over it.</item>
/// </list>
/// A request that still leaves the reply less than <see cref="ContextOptions.LeastReplyFraction"/> of the window cannot be
/// answered, and room is made out of what the stages keep: the results of the history inside the protected tail, then its
/// skills; the results of the running turn's earlier rounds, then their skills; the skill loaded last, once the model has acted
/// on it; and last the newest results are cut to what fits. A skill gives way whole, never in part, and each names the way back.
/// An image counts as what the backend says one costs (<see cref="ILlmImageInput"/>); a backend that
/// takes no images has every image in the request hidden, whatever the budget. Whatever the tokens, the
/// request's pictures come to <see cref="ContextOptions.MaxImageBytes"/> at most, the history's giving way
/// oldest first.
/// </summary>
public sealed class ContextFitter
{
    private readonly ILlmContextWindow _window;
    private readonly ILlmImageInput _images;
    private readonly TokenCalibration _calibration;
    private readonly ILlmTokenCounter _counter;
    private readonly IConversationStore _store;
    private readonly IConversationCompactor _compactor;
    private readonly ContextOptions _options;
    private readonly ILogger<ContextFitter> _logger;

    public ContextFitter(
        ILlmContextWindow window,
        ILlmImageInput images,
        TokenCalibration calibration,
        ILlmTokenCounter counter,
        IConversationStore store,
        IConversationCompactor compactor,
        IOptions<ContextOptions> options,
        ILogger<ContextFitter> logger)
    {
        _window = window;
        _images = images;
        _calibration = calibration;
        _counter = counter;
        _store = store;
        _compactor = compactor;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// The most tokens one model step may write: <see cref="ContextOptions.StepFraction"/> of the window
    /// the slot has now, never a fixed number.
    /// </summary>
    public async Task<int> StepTokensAsync(CancellationToken cancellationToken = default)
    {
        var window = await _window.GetAsync(cancellationToken);
        return Math.Max(64, (int)(window * _options.StepFraction));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Plugin, string Conversation), byte> _preparing = new();

    /// <summary>
    /// Writes the conversation's next summary ahead, in the background, when the turn that just finished left it
    /// within <see cref="ContextOptions.PrepareLeadFraction"/> of the window of its budget: OpenCode's background
    /// summary, swapped in when compaction is due (<see cref="IConversationCompactor.PrepareAsync"/>). One at a
    /// time per conversation; the task returned is the one started, or a finished one when none was.
    /// </summary>
    public Task PrepareAheadAsync(string plugin, string conversationId, string family, LlmUsage? usage)
    {
        if (!_options.Enabled || !_options.PrepareAhead || usage is not { ContextWindow: > 0 } used)
            return Task.CompletedTask;

        var window = used.ContextWindow;
        var budget = window - (int)(window * _options.ReserveFraction);
        if (used.UsedTokens < budget - (int)(window * _options.PrepareLeadFraction))
            return Task.CompletedTask;

        var key = (plugin, conversationId);
        if (!_preparing.TryAdd(key, 0))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            try
            {
                var prepared = await _compactor.PrepareAsync(
                    plugin, conversationId, family, (int)(window * _options.TailFraction), CancellationToken.None);
                if (prepared.IsFailure)
                    _logger.LogWarning(
                        "Could not prepare a summary of {Conversation}: {Reason}", conversationId, prepared.Error);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not prepare a summary of {Conversation}", conversationId);
            }
            finally
            {
                _preparing.TryRemove(key, out _);
            }
        });
    }

    /// <summary>Fits <paramref name="request"/>, rewriting its messages when it was over budget.</summary>
    public async Task<ContextFit> FitAsync(ContextFitRequest request, CancellationToken cancellationToken = default)
    {
        var clearing = await ClearAsync(request, cancellationToken);
        return clearing.NeedsSummary
            ? await SummarizeAsync(request, clearing, cancellationToken)
            : clearing.ToFit(request.TurnStart);
    }

    /// <summary>
    /// Stage 1: estimates the request and, when it is over budget, clears tool outputs in place. A caller
    /// that wants to announce the summary before it runs reads <see cref="ContextClearing.NeedsSummary"/>
    /// and then calls <see cref="SummarizeAsync"/>; <see cref="FitAsync"/> does both.
    /// </summary>
    public async Task<ContextClearing> ClearAsync(ContextFitRequest request, CancellationToken cancellationToken = default)
    {
        var window = await _window.GetAsync(cancellationToken);
        var budget = Math.Max(1, window - (int)(window * _options.ReserveFraction));
        var messages = request.Messages;

        // A model that reads no images is sent none, the running turn's included: the harness admits
        // none to it, so any here are a replay from when it did. Hidden before the characters are counted,
        // the lines that stand for them are counted with the rest.
        var perImage = 0;
        if (TokenCalibration.Images(messages) > 0)
        {
            var input = await _images.GetAsync(cancellationToken);
            if (input.Accepted)
            {
                perImage = input.TokensPerImage;
            }
            else
            {
                var uncounted = 0;
                HideImages(messages, messages.Count, Calibrated(request.Family), perImage: 0, targetTokens: 0, ref uncounted);
            }
        }

        var chars = TokenCalibration.Characters(messages, request.Tools);
        var heavy = HideImagesOverBytes(messages, request.TurnStart, ref chars);
        if (heavy > 0)
        {
            _logger.LogInformation(
                "Hid {Count} earlier image(s) of {Conversation} to keep the request's pictures under {Bytes} bytes",
                heavy, request.ConversationId, _options.MaxImageBytes);
        }

        var size = await MeasureAsync(request, messages, chars, perImage, cancellationToken);
        var estimate = size.Tokens;

        if (!_options.Enabled || (!request.Overflowed && estimate <= budget))
            return new ContextClearing(window, budget, estimate, 0, false, perImage);

        // Each round clears what the size measured says is enough, then measures again: a clearing guessed from
        // characters can fall short of an exact count, and the next round clears more.
        var limit = request.Overflowed ? 0 : budget;
        var target = (int)(limit * Math.Clamp(_options.ClearToFraction, 0, 1));
        var before = messages.ToArray();
        var cleared = Deduplicate(messages, ref chars);
        var hidden = 0;
        for (var round = 0; round < MaxClearingRounds; round++)
        {
            if (round > 0 && estimate <= target)
                break;

            var tokens = size.Counted ? Proportion(size.Text, chars) : Calibrated(request.Family);
            var clearedNow = ClearOutputs(
                messages, 0, messages.Count - _options.ProtectLastMessages, tokens, ref chars, target, Images(messages, perImage), Agent.ToolResultText.Reads(request.Tools));
            var hiddenNow = HideImages(messages, request.TurnStart, tokens, perImage, target, ref chars);
            // The running turn's own pictures give way only when the request does not fit with them.
            if (tokens(chars) + Images(messages, perImage) > limit)
                hiddenNow += HideShownThisTurn(messages, request.TurnStart, ref chars);
            cleared += clearedNow;
            hidden += hiddenNow;
            size = await MeasureAsync(request, messages, chars, perImage, cancellationToken);
            estimate = size.Tokens;
            if (!size.Counted || clearedNow + hiddenNow == 0)
                break;
        }

        if (cleared > 0)
        {
            _logger.LogInformation(
                "Cleared {Count} tool output(s) of {Conversation} to fit the window; request now {Tokens} of {Budget} tokens",
                cleared, request.ConversationId, estimate, budget);
        }

        if (hidden > 0)
        {
            _logger.LogInformation(
                "Hid {Count} earlier image(s) of {Conversation} to fit the window", hidden, request.ConversationId);
        }

        var needsSummary = (request.Overflowed || estimate > budget) && request.AllowSummary && request.TurnStart > Lead(messages, request.TurnStart);
        // The running turn's own results give way only when no summary is left to make the room.
        var made = await MakeRoomAsync(request, request.TurnStart, window, perImage, ofTheTurn: !needsSummary, cancellationToken);
        var taken = Keeps(request) ? Taken(before, messages) : ClearedContext.Nothing;
        if (!needsSummary)
            await KeepAsync(request, taken);
        return new ContextClearing(window, budget, made.Tokens, cleared + made.Cleared, needsSummary, perImage)
        {
            Answerable = made.Tokens <= Most(window),
            Taken = needsSummary ? taken : ClearedContext.Nothing,
        };
    }

    /// <summary>The most tokens a request may hold and still leave the model room to answer.</summary>
    private int Most(int window) => Math.Max(1, window - (int)(window * _options.LeastReplyFraction));

    /// <summary>
    /// Makes room for the reply in a request that leaves it too little, or that the backend refused: the history's results give
    /// way first, oldest first and the protected tail's too, then its skills; with <paramref name="ofTheTurn"/> the results of
    /// the running turn's earlier rounds and then its skills; the skill loaded last after every other; and last the newest
    /// results are cut. It answers the request's size and how many results it changed.
    /// </summary>
    private async Task<(int Tokens, int Cleared)> MakeRoomAsync(
        ContextFitRequest request, int turnStart, int window, int perImage, bool ofTheTurn, CancellationToken cancellationToken)
    {
        var messages = request.Messages;
        var most = Most(window);
        var chars = TokenCalibration.Characters(messages, request.Tools);
        var size = await MeasureAsync(request, messages, chars, perImage, cancellationToken);
        if (!request.Overflowed && size.Tokens <= most)
            return (size.Tokens, 0);

        // A size that was not counted errs high, and the turn's own results are not given up for a guess.
        var own = ofTheTurn && (size.Counted || request.Overflowed);
        var newest = NewestRound(messages, turnStart);
        var target = request.Overflowed ? 0 : most;
        // A refused request gives up its skills only until it is smaller than the one refused by the reply's least.
        var enough = request.Overflowed ? Math.Min(most, size.Tokens - (window - most)) : most;
        // A skill asked for a second time stays by its tools, which the answer lists: they are what the model asked again for.
        var (last, asked) = LastSkill(messages, newest);
        var changed = 0;

        // Clears with one step until it has nothing more to give or the request is small enough, measuring after each round.
        async Task GiveWayAsync(Func<Func<int, int>, int> clear, Func<bool> done)
        {
            for (var round = 0; round < MaxClearingRounds && !done(); round++)
            {
                var clearedNow = clear(Tokens(request, size, chars));
                if (clearedNow == 0)
                    break;
                changed += clearedNow;
                size = await MeasureAsync(request, messages, chars, perImage, cancellationToken);
            }
        }

        Task ResultsAsync(int from, int until) => GiveWayAsync(
            tokens => ClearOutputs(messages, from, until, tokens, ref chars, target, Images(messages, perImage), Agent.ToolResultText.Reads(request.Tools)),
            () => !request.Overflowed && size.Tokens <= most);

        // What a call read is a result like any other once the skill loaded with it is gone.
        async Task SkillsAsync(int from, int until, int spared)
        {
            await GiveWayAsync(
                tokens => UnloadSkills(messages, from, until, spared, tokens, ref chars, enough, Images(messages, perImage)),
                () => size.Tokens <= enough);
            if (size.Tokens > enough)
                await ResultsAsync(from, Math.Min(until, newest));
        }

        // What any other answer to a second load repeats of the skill stands above it: nothing is lost with it.
        await GiveWayAsync(_ => ShortenRepeats(messages, asked ? last : -1, ref chars), () => false);
        if (!asked)
            (last, _) = LastSkill(messages, newest);
        await ResultsAsync(0, turnStart);
        await SkillsAsync(0, turnStart, last);
        if (own)
        {
            await ResultsAsync(turnStart, newest);
            await SkillsAsync(turnStart, messages.Count, last);
            // The model is about to work by a skill it asked for in the newest round; any other has led to the calls it was for.
            if (last >= 0 && !asked)
                await SkillsAsync(last, last + 1, spared: -1);
        }

        for (var round = 0; own && round < MaxClearingRounds && size.Tokens > most; round++)
        {
            var tokens = Math.Max(1, size.Tokens - Images(messages, perImage));
            var cutNow = CutNewest(messages, newest, (int)Math.Ceiling((size.Tokens - most) * (double)chars / tokens), ref chars, Agent.ToolResultText.Reads(request.Tools));
            if (cutNow == 0)
                break;
            changed += cutNow;
            size = await MeasureAsync(request, messages, chars, perImage, cancellationToken);
        }

        if (changed > 0)
        {
            _logger.LogInformation(
                "Made room for a reply in {Conversation} out of {Count} tool result(s) otherwise kept; request now {Tokens} of {Window} tokens",
                request.ConversationId, changed, size.Tokens, window);
        }

        return (size.Tokens, changed);
    }

    private Func<int, int> Tokens(ContextFitRequest request, Size size, int chars) =>
        size.Counted ? Proportion(size.Text, chars) : Calibrated(request.Family);

    /// <summary>Where the running turn's newest round of calls begins; the end when the turn made none.</summary>
    private static int NewestRound(List<LlmMessage> messages, int turnStart)
    {
        var at = messages.FindLastIndex(m => m.ToolCalls is { Count: > 0 });
        return at >= turnStart ? at : messages.Count;
    }

    // The shortest a result of the newest round is cut to: under this it says nothing.
    private const int LeastResultChars = 200;

    // What the marker of a cut result may take.
    private const int CutMarkerChars = 180;

    /// <summary>
    /// Cuts the results of the round at <paramref name="newest"/> by <paramref name="excess"/> characters, the longest first and
    /// down to one length, so that the short ones stay whole. How many it cut.
    /// </summary>
    private static int CutNewest(List<LlmMessage> messages, int newest, int excess, ref int chars, bool reads)
    {
        var results = Enumerable.Range(newest, messages.Count - newest)
            .Where(i => messages[i] is { Role: LlmRole.Tool, ToolCallId: not null } m && !Kept(m) && m.Content.Length > LeastResultChars)
            .OrderByDescending(i => messages[i].Content.Length)
            .ToList();

        long sum = 0;
        for (var k = 1; k <= results.Count; k++)
        {
            sum += messages[results[k - 1]].Content.Length - CutMarkerChars;
            var length = (int)Math.Max(LeastResultChars, (sum - excess) / k);
            if (k < results.Count && length < messages[results[k]].Content.Length - CutMarkerChars)
                continue;

            var cut = 0;
            foreach (var i in results.Take(k))
            {
                var shorter = Agent.ToolResultText.Shorten(messages[i].Content, length, messages[i].ToolCallId!, reads);
                if (shorter.Length >= messages[i].Content.Length)
                    continue;
                chars -= messages[i].Content.Length - shorter.Length;
                messages[i] = messages[i].Shortened(shorter);
                cut++;
            }

            return cut;
        }

        return 0;
    }

    private bool Keeps(ContextFitRequest request) => request.Keep && _options.ClearToFraction < 1;

    /// <summary>What clearing took out: the results that now stand as another text, and the attachments no longer shown.</summary>
    private static ClearedContext Taken(IReadOnlyList<LlmMessage> before, List<LlmMessage> after)
    {
        var results = new List<ClearedResult>();
        var pictures = new List<string>();
        for (var i = 0; i < before.Count; i++)
        {
            if (ReferenceEquals(before[i], after[i]))
                continue;
            if (after[i] is { Role: LlmRole.Tool, ToolCallId: { } id })
                results.Add(new ClearedResult(id, before[i].WholeLength ?? before[i].Content.Length, after[i].Content));
            else if (before[i].Images is { } shown)
                pictures.AddRange(shown.Select(p => p.Attachment).OfType<string>().Distinct(StringComparer.Ordinal));
        }

        return new ClearedContext(results, pictures);
    }

    // The request is sent as it was cleared whether or not it could be written down: the next turn then clears for itself.
    private async Task KeepAsync(ContextFitRequest request, ClearedContext taken)
    {
        if (taken.IsEmpty)
            return;

        try
        {
            await _store.AppendClearedAsync(request.Plugin, request.ConversationId, taken, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep what was cleared from {Conversation}", request.ConversationId);
        }
    }

    // Clearing and measuring again stops after this many rounds; what is still over budget goes to a summary.
    private const int MaxClearingRounds = 4;

    /// <summary>What a request measures at: its tokens, whether they were counted, and the counted part that is text.</summary>
    private readonly record struct Size(int Tokens, bool Counted, int Text);

    /// <summary>
    /// The request's size in tokens: counted exactly through the backend's counter, with its images at what the backend
    /// says one costs, or estimated from its characters when the backend cannot count.
    /// </summary>
    private async Task<Size> MeasureAsync(
        ContextFitRequest request, List<LlmMessage> messages, int chars, int perImage, CancellationToken cancellationToken)
    {
        var images = Images(messages, perImage);
        var counted = await _counter.CountAsync(
            new TokenCountRequest(messages, request.Tools, new LlmRequestOptions { Think = request.Think }), cancellationToken);
        return counted is { } exact
            ? new Size(exact.Total + images, true, exact.Total)
            : new Size(Estimate(request.Family, chars, messages, perImage), false, 0);
    }

    /// <summary>
    /// Whether what the person sent does not fit where nothing was said before it either: the prompt, the tools and the running
    /// turn's message leave no room to answer, and without the message they would.
    /// </summary>
    public async Task<bool> MessageTooLongAsync(ContextFitRequest request, CancellationToken cancellationToken = default)
    {
        var messages = request.Messages;
        var most = Most(await _window.GetAsync(cancellationToken));
        var perImage = TokenCalibration.Images(messages) > 0 ? (await _images.GetAsync(cancellationToken)).TokensPerImage : 0;
        List<LlmMessage> opening = [.. messages.Take(Lead(messages, request.TurnStart))];
        List<LlmMessage> withMessage = [.. opening, .. messages.Skip(request.TurnStart).TakeWhile(m => m.Role is LlmRole.User or LlmRole.System)];
        return await TokensAsync(withMessage) > most && await TokensAsync(opening) <= most;

        async Task<int> TokensAsync(List<LlmMessage> of) =>
            (await MeasureAsync(request, of, TokenCalibration.Characters(of, request.Tools), perImage, cancellationToken)).Tokens;
    }

    /// <summary>Tokens of characters at the learned ratio of the family.</summary>
    private Func<int, int> Calibrated(string family) => characters => _calibration.Tokens(family, characters);

    /// <summary>Tokens of characters at the ratio a request just measured: its counted text over its characters then.</summary>
    private static Func<int, int> Proportion(int text, int chars) =>
        characters => chars <= 0 ? 0 : (int)Math.Ceiling(characters * (double)text / chars);

    /// <summary>
    /// How many messages before <paramref name="turnStart"/> open the request as system messages: the prompt and
    /// what stands before the conversation.
    /// </summary>
    private static int Lead(List<LlmMessage> messages, int turnStart)
    {
        var lead = 0;
        while (lead < turnStart && lead < messages.Count && messages[lead].Role == LlmRole.System)
            lead++;
        return Math.Max(lead, 1);
    }

    /// <summary>Stage 2: a checkpoint over the replayed history, after <see cref="ClearAsync"/>.</summary>
    public async Task<ContextFit> SummarizeAsync(
        ContextFitRequest request, ContextClearing clearing, CancellationToken cancellationToken = default)
    {
        var messages = request.Messages;
        var window = clearing.Window;
        var budget = clearing.Budget;
        var cleared = clearing.Cleared;
        int chars;
        var tail = (int)(window * _options.TailFraction);
        if (!clearing.Answerable)
            tail = Math.Min(tail, await TailRoomAsync(request, window, clearing.PerImage, cancellationToken));
        var summarized = false;
        var failed = false;
        var turnStart = request.TurnStart;
        var kept = clearing.Taken;
        var before = messages.ToArray();
        try
        {
            // A summary ends what was cleared before it. The running turn's own results stand as they were cleared, and so they
            // are written down again after it.
            var turnCalls = messages.Skip(turnStart).Select(m => m.ToolCallId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var until = Keeps(request) && turnCalls.Count > 0
                ? (await _store.GetReplayAsync(request.Plugin, request.ConversationId, cancellationToken)).Cleared.With(clearing.Taken)
                : clearing.Taken;

            var outcome = await _compactor.CompactAsync(
                request.Plugin, request.ConversationId, request.Family, tail, cancellationToken);
            if (outcome.IsFailure)
            {
                failed = true;
                _logger.LogWarning(
                    "Could not compact {Conversation} to fit the window: {Reason}",
                    request.ConversationId, outcome.Error);
            }
            else if (outcome.Value!.Compacted)
            {
                var history = await _store.GetModelContextAsync(
                    request.Plugin, request.ConversationId, request.AttributeSpeakers, cancellationToken);
                // The leading system messages are the prompt and what stands before the conversation; the
                // summary replaces what follows them.
                var lead = Lead(messages, turnStart);
                messages.RemoveRange(lead, turnStart - lead);
                messages.InsertRange(lead, history);
                turnStart = lead + history.Count;
                summarized = true;
                chars = TokenCalibration.Characters(messages, request.Tools);
                // The rebuilt history shows its images again; those that do not fit stand as lines.
                HideImagesOverBytes(messages, turnStart, ref chars);
                before = messages.ToArray();
                kept = new ClearedContext([.. until.Results.Where(r => turnCalls.Contains(r.CallId))], []);
                var size = await MeasureAsync(request, messages, chars, clearing.PerImage, cancellationToken);
                HideImages(
                    messages, turnStart, size.Counted ? Proportion(size.Text, chars) : Calibrated(request.Family),
                    clearing.PerImage, budget, ref chars);
                _logger.LogInformation(
                    "Compacted {Conversation} to fit the window; request now {Tokens} of {Budget} tokens",
                    request.ConversationId, (await MeasureAsync(request, messages, chars, clearing.PerImage, cancellationToken)).Tokens, budget);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            failed = true;
            _logger.LogWarning(ex, "Could not compact {Conversation} to fit the window", request.ConversationId);
        }

        var made = await MakeRoomAsync(request, turnStart, window, clearing.PerImage, ofTheTurn: true, cancellationToken);
        if (Keeps(request))
            await KeepAsync(request, kept.With(Taken(before, messages)));
        return new ContextFit(turnStart, made.Tokens, budget, cleared + made.Cleared, summarized, failed) { Answerable = made.Tokens <= Most(window) };
    }

    /// <summary>
    /// What is left for turns behind a summary, in a request that leaves no room to answer: the window less the reply's least, the
    /// request without its history, and the summary. The prompt and the tools of a small window can leave less than the share
    /// a tail otherwise takes, and a tail that does not fit folds nothing.
    /// </summary>
    private async Task<int> TailRoomAsync(ContextFitRequest request, int window, int perImage, CancellationToken cancellationToken)
    {
        var lead = Lead(request.Messages, request.TurnStart);
        List<LlmMessage> own = [.. request.Messages.Take(lead), .. request.Messages.Skip(request.TurnStart)];
        var size = await MeasureAsync(request, own, TokenCalibration.Characters(own, request.Tools), perImage, cancellationToken);
        return Math.Max(0, Most(window) - size.Tokens - (int)(window * _options.SummaryFraction));
    }

    /// <summary>The reference a tool result repeated byte for byte stands as, Hermes Agent's words.</summary>
    internal const string DuplicateOutput = "[Duplicate tool output — same content as a more recent call]";

    /// <summary>
    /// Stage 1, first pass: Hermes's duplicate pass. Walking from the newest message back, a tool result of
    /// <see cref="ContextOptions.DuplicateMinChars"/> or more whose text a newer result already holds is
    /// replaced with <see cref="DuplicateOutput"/>. Nothing is lost, so the protected tail is not spared.
    /// </summary>
    private int Deduplicate(List<LlmMessage> messages, ref int chars)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var replaced = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (message.Role != LlmRole.Tool || message.Content.Length < _options.DuplicateMinChars || (Kept(message) && !SkillText.In(message)))
                continue;

            if (seen.Add(message.Content))
                continue;

            chars -= message.Content.Length - DuplicateOutput.Length;
            messages[i] = message.Shortened(DuplicateOutput);
            replaced++;
        }

        return replaced;
    }

    /// <summary>
    /// Replaces the tool results from <paramref name="from"/> up to <paramref name="until"/> with Hermes's one-line account
    /// of the call, oldest first, until the request is at or under <paramref name="targetTokens"/> (zero clears every one
    /// that may be cleared). An account names the result's path, so <c>read</c> reads it again. Stage 1's second pass clears
    /// up to the newest <see cref="ContextOptions.ProtectLastMessages"/> messages.
    /// </summary>
    private static int ClearOutputs(
        List<LlmMessage> messages, int from, int until, Func<int, int> tokens, ref int chars, int targetTokens, int imageTokens, bool reads)
    {
        var cleared = 0;
        for (var i = from; i < until; i++)
        {
            if (targetTokens > 0 && tokens(chars) + imageTokens <= targetTokens)
                break;

            var message = messages[i];
            if (message.Role != LlmRole.Tool || Kept(message) || message.Content == DuplicateOutput
                || message.Content == ModelContextProjection.ReplayedToolResult || IsAccount(message.Content))
                continue;

            var account = Account(messages, i, reads);
            if (account.Length >= message.Content.Length)
                continue;

            chars -= message.Content.Length - account.Length;
            messages[i] = message.Shortened(account);
            cleared++;
        }

        return cleared;
    }

    /// <summary>
    /// The message that holds the skill asked for last, and whether the round at <paramref name="newest"/> asked for it: it
    /// loaded it, was told that it is loaded above, or holds a call back until its steps are read. -1 when no message holds one.
    /// </summary>
    private static (int At, bool Asked) LastSkill(List<LlmMessage> messages, int newest)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (SkillText.In(messages[i]))
                return (i, i >= newest && messages[i] is not { Skill: not null, SkillAnswers: false });
            // Whatever the answer to another load says, a guard's note included, it stands for the skill above.
            if (messages[i].ToolName == ModelContextProjection.SkillTool && Above(messages, i) is >= 0 and var above)
                return (above, i >= newest);
        }

        return (-1, false);
    }

    /// <summary>The message above the answer at <paramref name="repeat"/> that holds the skill it points to; -1 when none does.</summary>
    private static int Above(List<LlmMessage> messages, int repeat)
    {
        var skill = SkillOf(messages, repeat);
        var above = repeat - 1;
        while (above >= 0 && !(SkillText.In(messages[above]) && Same(SkillOf(messages, above), skill)))
            above--;
        return above;
    }

    /// <summary>
    /// Cuts each answer to a second load but the one at <paramref name="spared"/> to its first line, which says that the skill
    /// stands above, where it does. How many it cut.
    /// </summary>
    private static int ShortenRepeats(List<LlmMessage> messages, int spared, ref int chars)
    {
        var cut = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            if (i == spared || !SkillText.IsRepeat(messages[i]) || messages[i].Content.IndexOf('\n') is not (> 0 and var line) || Above(messages, i) < 0)
                continue;
            chars -= messages[i].Content.Length - line;
            messages[i] = messages[i].Shortened(messages[i].Content[..line]);
            cut++;
        }

        return cut;
    }

    private static bool Same((string Name, string File) one, (string Name, string File) other) =>
        string.Equals(one.Name, other.Name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(one.File, other.File, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the skills out of the messages from <paramref name="from"/> up to <paramref name="until"/>, the oldest first and each
    /// whole, until the request is at or under <paramref name="targetTokens"/>; the one at <paramref name="spared"/> stays. A
    /// line says which skill it was and how to load it again. How many it took out.
    /// </summary>
    private static int UnloadSkills(
        List<LlmMessage> messages, int from, int until, int spared, Func<int, int> tokens, ref int chars, int targetTokens, int imageTokens)
    {
        var unloaded = 0;
        for (var i = from; i < until && tokens(chars) + imageTokens > targetTokens; i++)
        {
            if (i == spared || !SkillText.In(messages[i]))
                continue;

            var (name, file) = SkillOf(messages, i);
            // A copy loaded again later still stands, and so do the answers that point above from behind it.
            var again = i + 1;
            while (again < messages.Count && !(SkillText.In(messages[again]) && Same(SkillOf(messages, again), (name, file))))
                again++;
            var line = again < messages.Count ? SkillText.LoadedBelow(name, file) : SkillText.NoLongerLoaded(name, file);
            Replace(i, messages[i].Skill is { } beside ? messages[i].Content[..^beside.Text.Length] + line : line, ref chars);
            if (again < messages.Count && SkillText.IsRepeat(messages[again]))
                Replace(again, SkillText.ToolsAlone(name) + messages[again].Content[messages[again].Content.IndexOf('\n')..], ref chars);
            for (var j = i + 1; j < again; j++)
                if (SkillText.IsRepeat(messages[j]) && Same(SkillOf(messages, j), (name, file)))
                    Replace(j, line, ref chars);
            unloaded++;
        }

        return unloaded;

        void Replace(int at, string content, ref int chars)
        {
            chars -= messages[at].Content.Length - content.Length;
            messages[at] = messages[at].Shortened(content);
        }
    }

    /// <summary>The skill the message at <paramref name="index"/> holds, and which of its files: empty for its instructions.</summary>
    private static (string Name, string File) SkillOf(List<LlmMessage> messages, int index)
    {
        if (messages[index].Skill is { } beside)
            return (beside.Name, "");
        var call = CallOf(messages, index);
        return (call?.GetString("name")?.Trim() ?? "", call?.GetString("file")?.Trim() ?? "");
    }

    /// <summary>The call the message at <paramref name="index"/> answers; null when it names none.</summary>
    private static LlmToolCall? CallOf(List<LlmMessage> messages, int index)
    {
        for (var i = index - 1; i >= 0 && messages[index].ToolCallId is { } id; i--)
            if (messages[i].ToolCalls?.FirstOrDefault(c => c.Id == id) is { } call)
                return call;
        return null;
    }

    /// <summary>Whether a tool message holds what is not a reading of anything, and stays whole.</summary>
    private static bool Kept(LlmMessage message) =>
        message.Skill is not null || message.ToolName is { } named && ModelContextProjection.ReplaysResult(named);

    private const string AccountWords = " chars result";

    private static bool IsAccount(string content) =>
        content.StartsWith('[') && content.Contains(AccountWords, StringComparison.Ordinal);

    /// <summary>
    /// Hermes Agent's one-line account of a cleared result, <c>[tool] k=v k=v (N chars result)</c> with its first
    /// two arguments, and the way back to it: <c>read</c> of the result's path.
    /// </summary>
    private static string Account(List<LlmMessage> messages, int index, bool reads)
    {
        var message = messages[index];
        var tool = message.ToolName?.Name ?? "tool";
        var arguments = "";
        if (CallOf(messages, index) is { } call)
            arguments = string.Concat(ToolArguments.Pairs(call.Arguments).Take(2)
                .Select(p => $" {p.Key}={Clip(p.Value ?? "", 40)}"));

        var failed = message.Content.StartsWith("Failed:", StringComparison.Ordinal)
                     || message.Content.StartsWith("Error:", StringComparison.Ordinal)
            ? " [error]"
            : "";
        var back = reads && message.ToolCallId is { } callId ? $"; read it again with read, path \"{Files.FileTools.ResultPath(callId)}\"" : "";
        return $"[{tool}]{arguments} ({message.Content.Length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}"
               + $"{AccountWords}{back}){failed}";
    }

    private static string Clip(string value, int chars) => value.Length <= chars ? value : value[..chars];

    /// <summary>The estimated tokens of a request of <paramref name="chars"/> characters and its images.</summary>
    private int Estimate(string family, int chars, IReadOnlyList<LlmMessage> messages, int perImage) =>
        _calibration.Tokens(family, chars) + Images(messages, perImage);

    private static int Images(IReadOnlyList<LlmMessage> messages, int perImage) =>
        TokenCalibration.Images(messages) * perImage;

    /// <summary>
    /// Stage 1, before the tool outputs: replaces the images of the messages before <paramref name="end"/>,
    /// oldest first, with the line that names each, until the request is at or under
    /// <paramref name="targetTokens"/> (zero hides every one).
    /// </summary>
    private int HideImages(
        List<LlmMessage> messages, int end, Func<int, int> tokens, int perImage, int targetTokens, ref int chars)
    {
        var hidden = 0;
        for (var i = 0; i < end && i < messages.Count; i++)
        {
            if (targetTokens > 0 && tokens(chars) + Images(messages, perImage) <= targetTokens)
                break;

            hidden += Hide(messages, i, ref chars);
        }

        return hidden;
    }

    /// <summary>
    /// Replaces the images tools showed during the running turn, all but the newest message of them, with the line that
    /// names each. They go together: hiding one a step would change what the model already read at every step, where
    /// hiding them all leaves room for as many again. What the person attached to the turn's message stays.
    /// </summary>
    private static int HideShownThisTurn(List<LlmMessage> messages, int turnStart, ref int chars)
    {
        var newest = messages.FindLastIndex(m => m.Images is { Count: > 0 });
        var hidden = 0;
        for (var i = turnStart + 1; i < newest; i++)
            hidden += Hide(messages, i, ref chars);
        return hidden;
    }

    /// <summary>
    /// Replaces the images of the messages before <paramref name="end"/>, oldest first, until the
    /// request's pictures come to <see cref="ContextOptions.MaxImageBytes"/> or less.
    /// </summary>
    private int HideImagesOverBytes(List<LlmMessage> messages, int end, ref int chars)
    {
        var bytes = messages.Sum(m => m.Images?.Sum(image => image.Size) ?? 0);
        var hidden = 0;
        for (var i = 0; i < end && i < messages.Count && bytes > _options.MaxImageBytes; i++)
        {
            bytes -= messages[i].Images?.Sum(image => image.Size) ?? 0;
            hidden += Hide(messages, i, ref chars);
        }

        return hidden;
    }

    // The images of message i, replaced with the line that names each. The count it hid.
    private static int Hide(List<LlmMessage> messages, int i, ref int chars)
    {
        if (messages[i].Images is not { Count: > 0 } images)
            return 0;

        var without = AttachmentMessage.WithoutPictures(messages[i]);
        chars += without.Content.Length - messages[i].Content.Length;
        messages[i] = without;
        return images.Count;
    }
}
