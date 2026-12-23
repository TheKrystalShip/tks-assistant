namespace TheKrystalShip.Harness.Hooks;

/// <summary>
/// The hooks' settings. Bound from <c>Harness:Hooks</c>. A script runs as the harness's own account, with what that account can
/// do, so whoever may write one may do as much: a host switches them on knowingly.
/// </summary>
public sealed class HookOptions
{
    /// <summary>Whether operators may add hooks. Off, no list shows one, none runs and none is taken.</summary>
    public bool Scripts { get; set; }

    /// <summary>
    /// The folder scripts run in. Blank means each agent's own, where its scripts are kept: <c>&lt;state&gt;/hooks/&lt;agent&gt;</c>. A
    /// coding agent's host names the folder it was started in (<c>.</c>).
    /// </summary>
    public string? Directory { get; set; }

    /// <summary>How long a script may take before its hook counts as broken.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Whether scripts run: switched on, on a system whose processes the harness knows how to end.</summary>
    public bool Offered => Scripts && OperatingSystem.IsLinux();
}
