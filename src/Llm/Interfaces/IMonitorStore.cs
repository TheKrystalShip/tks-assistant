using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>The monitors of the conversations the harness serves, kept as they stand.</summary>
public interface IMonitorStore
{
    /// <summary>Keeps the monitor as given, replacing what stood under its id.</summary>
    Task SaveAsync(MonitorRecord monitor, CancellationToken cancellationToken = default);

    /// <summary>One monitor of an agent; null when there is none.</summary>
    Task<MonitorRecord?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default);

    /// <summary>Every monitor, ended ones included, of the agent when named and of the person when named, oldest first.</summary>
    Task<IReadOnlyList<MonitorRecord>> ListAsync(string? plugin, string? subject, CancellationToken cancellationToken = default);
}
