namespace TheKrystalShip.Agent.Confirmations;

/// <summary>
/// Who staged an action, in full — enough to ask what they may do without a session to read it from.
/// </summary>
/// <param name="Provider">Which identity provider proved them, which the host's account lookup is keyed by.</param>
/// <param name="UserId">
/// The key their things are stored under — what a staged action is redeemed for and what their devices
/// are registered to.
/// </param>
/// <param name="DisplayName">
/// What to attribute the action to. A snapshot, and the only field here that is: it labels an action,
/// where the two above decide authority and are re-resolved by the host every time.
/// </param>
public sealed record ConfirmationStager(string Provider, string UserId, string DisplayName);
