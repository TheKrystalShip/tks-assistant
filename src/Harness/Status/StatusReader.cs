using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Status;

/// <summary>Reads the harness's state into the answer of <c>GET /status</c>.</summary>
internal sealed class StatusReader(
    IOptions<LlmBackendOptions> backend,
    IBackendScheduler scheduler,
    IBackendTopology topology,
    ILlmContextWindow window,
    ProfileRegistry profiles,
    ModelIdentity model,
    UsageLedger usage,
    SpeechService speech,
    IBackendPresence presence)
{
    public HarnessStatus Read()
    {
        var state = scheduler.State;
        var restarted = state.LastRestartSeen;

        // Measured or unknown: the slot count and the window are the backend's only once it has
        // answered a look at it; before that the configured fallbacks are not reported as its figures.
        var readAt = topology.LastReadAt;

        return new HarnessStatus
        {
            Backend = new StatusBackend
            {
                Model = readAt is null ? null : backend.Value.Model,
                Slots = readAt is null ? null : topology.Slots,
                SlotWindow = readAt is null ? null : window.Current,
                ReadAt = readAt,
                LastRestartSeen = restarted,
                Away = presence.Present ? null : true,
                Profile = Of(model.Report),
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
            Speech = speech.Snapshot(),
        };
    }

    private static StatusModelProfile Of(ModelIdentityReport report) => new()
    {
        Family = report.Family,
        Variant = report.Variant,
        BasePrompt = report.BasePrompt,
        DeclaredFamily = report.DeclaredFamily,
        DeclaredVariant = report.DeclaredVariant,
        Detection = report.Detection,
        DetectedFamily = report.DetectedFamily,
        CheckedAt = report.CheckedAt,
        NotInForce = report.NotInForce,
        Problems = report.Problems,
    };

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
