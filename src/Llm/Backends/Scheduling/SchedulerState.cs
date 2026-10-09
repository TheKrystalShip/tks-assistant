namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>One slot (or the single lane of a backend without slots) as the scheduler sees it.</summary>
/// <param name="Slot">The server's slot id; null for the lane of a backend without slots, or of one whose slot count is not known.</param>
/// <param name="Family">The family the slot is assigned to; null when none is.</param>
/// <param name="Active">Requests running on the slot now.</param>
/// <param name="Queued">Requests waiting for the slot.</param>
public sealed record SlotStatus(int? Slot, string? Family, int Active, int Queued);

/// <summary>
/// A reading of the scheduler for a status surface.
/// </summary>
/// <param name="Slots">One entry per slot, in slot order.</param>
/// <param name="FamilySlots">The slot each assigned family returns to.</param>
/// <param name="KnownFamilies">Every family the scheduler has served or warmed; more than the slots means they take turns.</param>
/// <param name="Evictions">How many times a family lost its slot to another since the scheduler started.</param>
/// <param name="Rejected">How many requests were refused because a queue was full.</param>
/// <param name="LastRestartSeen">When the backend was last seen to restart; null until it has been.</param>
/// <param name="WarmedAt">When each family's prompt prefix was last computed by a warm-up that succeeded, including the warm-ups after a restart.</param>
public sealed record SchedulerState(
    IReadOnlyList<SlotStatus> Slots,
    IReadOnlyDictionary<string, int> FamilySlots,
    int KnownFamilies,
    long Evictions,
    long Rejected,
    DateTimeOffset? LastRestartSeen,
    IReadOnlyDictionary<string, DateTimeOffset>? WarmedAt = null)
{
    /// <summary>True when more families have been seen than the backend has slots to keep warm.</summary>
    public bool Oversubscribed => Slots.Count > 0 && Slots[0].Slot is not null && KnownFamilies > Slots.Count;
}
