namespace TheKrystalShip.Agent;

/// <summary>
/// Thrown when an assistant's text on disk — its prompts or its tool catalog — cannot be used. It is
/// raised where the text is first needed, so a host resolving that service fails to start rather
/// than answering with half a catalog: an assistant offering a tool nothing can run, or missing the
/// tool its prompt tells the model to use, is worse than one that does not come up.
/// </summary>
public sealed class AssistantTextUnavailableException(string message) : Exception(message);
