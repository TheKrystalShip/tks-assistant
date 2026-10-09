namespace TheKrystalShip.Agent.Plugin;

/// <summary>Why the plugin's sign-in could not answer who is calling.</summary>
public enum PluginSignInFailure
{
    /// <summary>The caller is known and may not use the assistant: <c>403 forbidden</c>.</summary>
    Forbidden,

    /// <summary>The service that vouches for callers could not be reached or answered badly: <c>502 upstream-unavailable</c>.</summary>
    UpstreamUnavailable,
}

/// <summary>
/// Thrown by <see cref="IPluginPeople.ResolveAsync"/> when the answer is neither a person nor "nobody
/// is signed in". The relay turns it into the matching refusal; <see cref="Exception.Message"/> is the
/// sentence the caller reads.
/// </summary>
public sealed class PluginSignInException(PluginSignInFailure failure, string message) : Exception(message)
{
    public PluginSignInFailure Failure { get; } = failure;

    /// <summary>The caller is known and may not use the assistant.</summary>
    public static PluginSignInException Forbidden(string message = "You may not use the assistant.") =>
        new(PluginSignInFailure.Forbidden, message);

    /// <summary>The sign-in's own upstream could not be asked.</summary>
    public static PluginSignInException UpstreamUnavailable(string message = "Sign-in is unavailable right now.") =>
        new(PluginSignInFailure.UpstreamUnavailable, message);
}
