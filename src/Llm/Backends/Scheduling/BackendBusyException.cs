namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>
/// Raised when a request finds its slot's queue full. The agent loop maps it to a terminal error
/// event whose text is <see cref="Exception.Message"/>, so the message is written for the person who
/// reads it.
/// </summary>
public sealed class BackendBusyException : Exception
{
    public const string UserMessage = "The assistant is busy with other requests. Try again in a moment.";

    public BackendBusyException() : base(UserMessage) { }
}
