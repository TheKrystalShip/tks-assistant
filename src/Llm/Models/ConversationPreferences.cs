namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The switches a conversation carries into its next turn. Null means <b>unset</b>, so the caller applies
/// its own default, never <c>false</c>: a conversation that has never been told anything about thinking
/// falls to the host's configured default, and reading silence as "off" would override that configuration
/// with a value nobody chose.
/// <para>
/// The same shape serves as a DELTA when writing
/// (<see cref="Interfaces.IConversationStore.SetPreferencesAsync"/>), where null means "this write says
/// nothing about that switch".
/// </para>
/// <para>
/// These live on the CONVERSATION rather than on the user: a switch turned on in one chat applies there,
/// and does not reach the person's other conversations.
/// </para>
/// </summary>
/// <param name="Think">Whether the assistant reasons step by step before answering.</param>
/// <param name="Mode">What the assistant may do there, as its host names it.</param>
/// <param name="Model">The model that answers there, by the server's name for it.</param>
public sealed record ConversationPreferences(bool? Think, string? Mode = null, string? Model = null)
{
    /// <summary>A conversation that has been told nothing: every switch falls to its default.</summary>
    public static readonly ConversationPreferences Unset = new((bool?)null);
}
