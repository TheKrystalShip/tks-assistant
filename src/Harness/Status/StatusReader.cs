using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Status;

/// <summary>Reads the harness's state into the answer of <c>GET /status</c>.</summary>
internal sealed class StatusReader(
    IOptions<LlmBackendOptions> backend,
    IBackendScheduler scheduler,
    IBackendTopology topology,
    ILlmContextWindow window,
    ProfileRegistry profiles,
    UsageLedger usage)
{
    public HarnessStatus Read()
    {
        var state = scheduler.State;
        var restarted = state.LastRestartSeen;

        return new HarnessStatus
        {
            Backend = new StatusBackend
            {
                Model = backend.Value.Model,
                Slots = topology.Slots,
                SlotWindow = window.Current,
                LastRestartSeen = restarted,
            },
            Scheduler = new StatusScheduler
            {
                Slots =
                [
                    .. state.Slots.Select(s => new StatusSlot
                    {
                        Slot = s.Slot,
                        Family = s.Family,
                        Active = s.Active,
                        Queued = s.Queued,
                    }),
                ],
                FamilySlots = state.FamilySlots,
                KnownFamilies = state.KnownFamilies,
                Oversubscribed = state.Oversubscribed,
                Evictions = state.Evictions,
                Rejected = state.Rejected,
            },
            Profiles =
            [
                .. profiles.All().Select(p => new StatusProfile
                {
                    Plugin = p.Plugin,
                    Hash = p.Hash,
                    Tools = p.Profile.Tools.Count,
                    Skills = p.Profile.Skills.Count,
                    Warm = IsWarm(p, state, restarted),
                }),
            ],
            Usage = usage.Snapshot(),
        };
    }

    // Warm: a warm-up succeeded after the last restart, and on a backend with slots the family still
    // holds one.
    private static bool IsWarm(RegisteredProfile profile, Llm.Backends.Scheduling.SchedulerState state, DateTimeOffset? restarted)
    {
        if (state.WarmedAt?.TryGetValue(profile.Family, out var warmedAt) != true)
            return false;
        if (restarted is { } restart && warmedAt < restart)
            return false;

        return state.Slots.Count == 0 || state.Slots[0].Slot is null || state.FamilySlots.ContainsKey(profile.Family);
    }
}
