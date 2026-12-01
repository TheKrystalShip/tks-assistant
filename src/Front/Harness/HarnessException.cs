using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Harness;

/// <summary>The harness refused a request, or could not be reached.</summary>
internal sealed class HarnessException : Exception
{
    public HarnessException(int status, string error, string? message = null, IReadOnlyList<string>? problems = null, Exception? inner = null)
        : base(message is { Length: > 0 } ? $"{error}: {message}" : error, inner)
    {
        Status = status;
        Error = error;
        Detail = message;
        Problems = problems ?? [];
    }

    /// <summary>The sentence the harness sent with the refusal, when it sent one.</summary>
    public string? Detail { get; }

    /// <summary>The HTTP status; 0 when the harness could not be reached.</summary>
    public int Status { get; }

    /// <summary>One of <see cref="HarnessErrors"/>, or <see cref="Unreachable"/>.</summary>
    public string Error { get; }

    /// <summary>Each fault of a request the harness found invalid.</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>The error of a request that never reached the harness.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>Whether the request never reached the harness.</summary>
    public bool IsUnreachable => Status == 0;
}

/// <summary>A harness answer carried as it came: the status and the body, unread, with the body's media type when it is not JSON.</summary>
internal sealed record HarnessReply(int Status, byte[] Body, string? ContentType = null)
{
    public bool IsSuccess => Status is >= 200 and < 300;
}
