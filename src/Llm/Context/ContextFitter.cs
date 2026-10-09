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
    /// <summary>Whether the request is estimated to fit its budget.</summary>
    public bool Fits => EstimatedTokens <= BudgetTokens;

    /// <summary>Whether fitting changed the request.</summary>
    public bool Changed => ClearedOutputs > 0 || Summarized;
}

/// <summary>What stage 1 found and did.</summary>
/// <param name="Window">The slot's window.</param>
/// <param name="Budget">The window less the reply reserve.</param>
/// <param name="Estimate">The request's estimated size after clearing.</param>
/// <param name="Cleared">How many tool outputs were replaced with a placeholder.</param>
/// <param name="NeedsSummary">Whether a checkpoint is still needed and allowed.</param>
public sealed record ContextClearing(int Window, int Budget, int Estimate, int Cleared, bool NeedsSummary)
{
    internal ContextFit ToFit(int turnStart) => new(turnStart, Estimate, Budget, Cleared, false, false);
}

/// <summary>
/// Keeps a request inside the window of its slot, deciding before the request is sent. The request's
/// size is estimated (<see cref="TokenCalibration"/>), with no round trip, and compared with the
/// window less a reserve for the reply. Over budget, it works in two stages and stops at the first that
/// is enough:
/// <list type="number">
/// <item>Clear old tool outputs to a placeholder, oldest first, without a model call. The most recent
/// round's outputs stay whole, and a skill's body is never cleared.</item>
/// <item>Fold the replayed history into a checkpoint summary (<see cref="IConversationCompactor"/>),
/// keeping a verbatim tail of whole turns, and rebuild the request over it.</item>
/// </list>
/// </summary>
public sealed class ContextFitter
{
    private readonly ILlmContextWindow _window;
    private readonly TokenCalibration _calibration;
    private readonly IConversationStore _store;
    private readonly IConversationCompactor _compactor;
    private readonly ContextOptions _options;
    private readonly ILogger<ContextFitter> _logger;

    public ContextFitter(
        ILlmContextWindow window,
        TokenCalibration calibration,
        IConversationStore store,
        IConversationCompactor compactor,
        IOptions<ContextOptions> options,
        ILogger<ContextFitter> logger)
    {
        _window = window;
        _calibration = calibration;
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
        var chars = TokenCalibration.Characters(messages, request.Tools);
        var estimate = _calibration.Tokens(request.Family, chars);

        if (!_options.Enabled || (!request.Overflowed && estimate <= budget))
            return new ContextClearing(window, budget, estimate, 0, false);

        var cleared = ClearOutputs(messages, request.Family, ref chars, request.Overflowed ? 0 : budget);
        estimate = _calibration.Tokens(request.Family, chars);
        if (cleared > 0)
        {
            _logger.LogInformation(
                "Cleared {Count} tool output(s) of {Conversation} to fit the window; request now about {Tokens} of {Budget} tokens",
                cleared, request.ConversationId, estimate, budget);
        }

        var needsSummary = (request.Overflowed || estimate > budget) && request.AllowSummary && request.TurnStart > 1;
        return new ContextClearing(window, budget, estimate, cleared, needsSummary);
    }

    /// <summary>Stage 2: a checkpoint over the replayed history, after <see cref="ClearAsync"/>.</summary>
    public async Task<ContextFit> SummarizeAsync(
        ContextFitRequest request, ContextClearing clearing, CancellationToken cancellationToken = default)
    {
        var messages = request.Messages;
        var window = clearing.Window;
        var budget = clearing.Budget;
        var estimate = clearing.Estimate;
        var cleared = clearing.Cleared;
        int chars;
        var tail = (int)(window * _options.TailFraction);
        var summarized = false;
        var failed = false;
        var turnStart = request.TurnStart;
        try
        {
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
                messages.RemoveRange(1, turnStart - 1);
                messages.InsertRange(1, history);
                turnStart = 1 + history.Count;
                summarized = true;
                chars = TokenCalibration.Characters(messages, request.Tools);
                estimate = _calibration.Tokens(request.Family, chars);
                _logger.LogInformation(
                    "Compacted {Conversation} to fit the window; request now about {Tokens} of {Budget} tokens",
                    request.ConversationId, estimate, budget);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            failed = true;
            _logger.LogWarning(ex, "Could not compact {Conversation} to fit the window", request.ConversationId);
        }

        return new ContextFit(turnStart, estimate, budget, cleared, summarized, failed);
    }

    /// <summary>
    /// Stage 1. Replaces tool outputs with the placeholder, oldest first, until the request is at or
    /// under <paramref name="targetTokens"/> (zero clears every output that may be cleared). The last
    /// contiguous run of tool results, the most recent round's, is left whole; a skill's results and
    /// outputs already no longer than the placeholder are left alone.
    /// </summary>
    private int ClearOutputs(List<LlmMessage> messages, string family, ref int chars, int targetTokens)
    {
        var latestEnd = messages.FindLastIndex(m => m.Role == LlmRole.Tool);
        if (latestEnd < 0)
            return 0;

        var latestStart = latestEnd;
        while (latestStart > 0 && messages[latestStart - 1].Role == LlmRole.Tool)
            latestStart--;

        var placeholder = _options.ClearedOutput;
        var cleared = 0;
        for (var i = 0; i < latestStart; i++)
        {
            if (targetTokens > 0 && _calibration.Tokens(family, chars) <= targetTokens)
                break;

            var message = messages[i];
            if (message.Role != LlmRole.Tool
                || (message.ToolName is { } named && ModelContextProjection.ReplaysResult(named))
                || message.Content.Length <= placeholder.Length
                || message.Content == ModelContextProjection.ReplayedToolResult)
                continue;

            chars -= message.Content.Length - placeholder.Length;
            messages[i] = message with { Content = placeholder };
            cleared++;
        }

        return cleared;
    }
}
