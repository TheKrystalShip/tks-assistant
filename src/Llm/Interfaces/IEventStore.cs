using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>The event subscriptions of the people the harness serves, kept as they stand.</summary>
public interface IEventStore
{
    /// <summary>Keeps the subscription as given, replacing what stood under its id.</summary>
    Task SaveAsync(EventSubscriptionRecord subscription, CancellationToken cancellationToken = default);

    /// <summary>One subscription of an agent; null when there is none.</summary>
    Task<EventSubscriptionRecord?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default);

    /// <summary>Every subscription, removed ones included, of the agent when named and of the person when named.</summary>
    Task<IReadOnlyList<EventSubscriptionRecord>> ListAsync(string? plugin, string? subject, CancellationToken cancellationToken = default);
}
