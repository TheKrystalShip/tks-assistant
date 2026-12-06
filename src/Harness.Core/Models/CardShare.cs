namespace TheKrystalShip.Harness.Models;

/// <summary>
/// How the card the models share is divided, as its broker says: what a job that holds the card only while it works can
/// count on beside the models that hold it always. A host with a broker reads it there; a harness in an app has none.
/// </summary>
public interface ICardShare
{
    /// <summary>The card as the broker divides it now; null where there is no broker, or it did not answer.</summary>
    Task<CardState?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>The card of a harness with no broker: nothing is known of it.</summary>
public sealed class NoCardShare : ICardShare
{
    public Task<CardState?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult<CardState?>(null);
}

/// <summary>
/// The card's division. <paramref name="CapacityMiB"/> is null when the broker cannot read the card; whether a job fits is
/// then unknown.
/// </summary>
public sealed record CardState(int? CapacityMiB, int HeadroomMiB, IReadOnlyList<CardTenant> Tenants)
{
    /// <summary>The policy of a model that holds its share always.</summary>
    public const string Resident = "resident";

    /// <summary>What the models that hold the card always keep of it.</summary>
    public int ResidentMiB => Tenants.Where(t => t.Policy == Resident).Sum(t => t.BudgetMiB);

    /// <summary>The room a job that holds the card only while it works has, beside the resident models; null when unknown.</summary>
    public int? RoomMiB => CapacityMiB is { } capacity ? capacity - HeadroomMiB - ResidentMiB : null;

    /// <summary>
    /// Whether a job of <paramref name="tenant"/> fits beside the resident models at all: null when the card or the tenant is
    /// not known.
    /// </summary>
    public bool? Fits(string tenant) =>
        RoomMiB is { } room && Tenants.FirstOrDefault(t => t.Id == tenant) is { } found ? found.BudgetMiB <= room : null;
}

/// <summary>One model's share: its policy, what it needs and what it holds.</summary>
public sealed record CardTenant(string Id, string Policy, int BudgetMiB, int HeldMiB);
