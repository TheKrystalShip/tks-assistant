using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The allow rules a person saved by answering an ask <c>always</c>, OpenCode's approved rules: kept per plugin
/// and person until the person removes them.
/// </summary>
public interface IApprovalStore
{
    /// <summary>The person's approvals under <paramref name="plugin"/>, newest first.</summary>
    Task<IReadOnlyList<Approval>> ListAsync(string plugin, string person, CancellationToken cancellationToken = default);

    /// <summary>Saves an allow rule; saving one already held answers the one held.</summary>
    Task<Approval> SaveAsync(
        string plugin, string person, string permission, string pattern, string title, DateTimeOffset at,
        CancellationToken cancellationToken = default);

    /// <summary>Removes one approval of the person's; false when they hold none of that id.</summary>
    Task<bool> RemoveAsync(string plugin, string person, string id, CancellationToken cancellationToken = default);
}
