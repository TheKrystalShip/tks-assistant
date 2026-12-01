namespace TheKrystalShip.Llm.Models;

/// <summary>Where one of a conversation's own rules stands: its newest change.</summary>
/// <param name="Permission">The permission, or <c>*</c> for every ask of the conversation.</param>
/// <param name="Title">The title it was offered under when it changed.</param>
/// <param name="Allowed">Whether the conversation allows it.</param>
/// <param name="At">When it changed.</param>
public sealed record ConversationRuleState(string Permission, string Title, bool Allowed, DateTimeOffset At);
