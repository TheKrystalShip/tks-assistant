using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Infrastructure;

/// <summary>
/// A decorator for <see cref="IToolDispatcher"/> that retries transient failures with exponential
/// backoff and jitter.
/// <para>
/// A cancellation requested through the caller's token is never retried: it is rethrown at once,
/// because the caller has stopped waiting. A failure that is not transient, and a transient one that
/// outlasts the attempts, comes back as an <c>Error:</c> result naming the cause, so the model — and a
/// person reading the trajectory — sees why the tool did not run rather than that it did not.
/// </para>
/// </summary>
public class RetryingToolDispatcher : IToolDispatcher
{
    private readonly IToolDispatcher _inner;
    private readonly int _maxAttempts;
    private readonly TimeSpan _initialDelay;

    /// <param name="inner">The dispatcher whose failures are retried.</param>
    /// <param name="maxRetries">How many attempts a call gets in all; a value below one means three.</param>
    /// <param name="initialDelayMs">The wait before the second attempt; each later wait doubles.</param>
    public RetryingToolDispatcher(
        IToolDispatcher inner,
        int maxRetries = 3,
        int initialDelayMs = 1000)
    {
        _inner = inner;
        _maxAttempts = maxRetries > 0 ? maxRetries : 3;
        _initialDelay = TimeSpan.FromMilliseconds(initialDelayMs);
    }

    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        var attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                return await _inner.ExecuteAsync(call, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransient(ex) && attempts < _maxAttempts)
            {
                await Task.Delay(CalculateBackoff(attempts), cancellationToken);
            }
            catch (Exception ex)
            {
                return ToolOutput.Failure(IsTransient(ex)
                    ? $"the '{call.Name}' tool failed after {attempts} attempts: {ex.Message}"
                    : $"the '{call.Name}' tool failed: {ex.Message}");
            }
        }
    }

    private TimeSpan CalculateBackoff(int attempt)
    {
        // Exponential backoff: initial * 2^(attempt-1), with ±10% jitter on the current delay.
        var baseDelay = _initialDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var jitterFactor = 0.9 + (Random.Shared.NextDouble() * 0.2);
        return TimeSpan.FromMilliseconds(baseDelay * jitterFactor);
    }

    /// <summary>
    /// A failure worth another attempt: a timeout, a dropped connection, or an I/O error. A
    /// cancellation that did not come from the caller's token is a timeout inside the tool.
    /// </summary>
    private static bool IsTransient(Exception ex) =>
        ex is TimeoutException or HttpRequestException or IOException or OperationCanceledException;
}
