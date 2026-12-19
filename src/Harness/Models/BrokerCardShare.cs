using Microsoft.Extensions.Options;

using TheKrystalShip.Gpu;
using TheKrystalShip.Harness.Models;

namespace TheKrystalShip.Harness.Models;

/// <summary>
/// The card as tks-gpu divides it, read from the broker's status on its socket (<see cref="CardOptions.SocketPath"/>) and
/// held for <see cref="Held"/>, so the job list and every picture form asked in a moment cost one read. Null when no broker
/// answers.
/// </summary>
internal sealed class BrokerCardShare(IOptions<CardOptions> options, TimeProvider clock) : ICardShare, IAsyncDisposable
{
    /// <summary>How long a reading of the broker stands.</summary>
    internal static readonly TimeSpan Held = TimeSpan.FromSeconds(10);

    private readonly GpuClient _broker = new(new GpuClientOptions { SocketPath = options.Value.SocketPath, Tenant = "harness" });
    private readonly SemaphoreSlim _reading = new(1, 1);
    private (CardState? State, DateTimeOffset At)? _last;

    public async Task<CardState?> ReadAsync(CancellationToken cancellationToken)
    {
        if (_last is { } last && clock.GetUtcNow() - last.At < Held)
            return last.State;
        await _reading.WaitAsync(cancellationToken);
        try
        {
            if (_last is { } again && clock.GetUtcNow() - again.At < Held)
                return again.State;
            var status = await _broker.StatusAsync(cancellationToken);
            var state = status is null
                ? null
                : new CardState(
                    status.CapacityMiB, status.HeadroomMiB,
                    [.. status.Tenants.Select(t => new CardTenant(t.Id, t.Policy, t.BudgetMiB, t.HeldMiB))]);
            _last = (state, clock.GetUtcNow());
            return state;
        }
        finally
        {
            _reading.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _broker.DisposeAsync();
        _reading.Dispose();
    }
}

/// <summary>Where the card's broker is, bound from <c>Card</c>.</summary>
public sealed class CardOptions
{
    public const string Section = "Card";

    /// <summary>
    /// The broker's socket, such as <c>/run/tks-gpu/gpu.sock</c>. Empty, or a socket nobody answers on, and the harness knows
    /// nothing of the card.
    /// </summary>
    public string SocketPath { get; set; } = "";
}
