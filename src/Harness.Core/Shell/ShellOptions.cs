namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The <c>shell</c> tool's settings. Bound from <c>Harness:Shell</c>. A harness that serves sites leaves it off: a command
/// runs as the harness's own account, with what that account can do.
/// </summary>
public sealed class ShellOptions
{
    /// <summary>Whether the harness has a shell at all. Off, no agent is offered it and no operator can switch it on.</summary>
    public bool Enabled { get; set; }

    /// <summary>The folder commands start in. Blank means the one the harness was started in.</summary>
    public string? Directory { get; set; }

    /// <summary>
    /// Whether the person is asked before each command. Off only where a command can harm nothing they care for, such as a
    /// harness in a container.
    /// </summary>
    public bool Ask { get; set; } = true;

    /// <summary>How long a call waits for its command before the command goes on in the background.</summary>
    public TimeSpan ForegroundWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The longest a command runs, and how long it may run when the call names no timeout.</summary>
    public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most commands of one conversation in the background at once.</summary>
    public int MaxBackground { get; set; } = 5;

    /// <summary>The most characters of a command's output the model is shown; past it, the start and the end.</summary>
    public int ResultChars { get; set; } = 12_000;

    /// <summary>The most bytes of output a command may write before it is stopped.</summary>
    public long MaxOutputBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>How long a finished command's output file is kept.</summary>
    public TimeSpan KeepOutput { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The folder commands start in, whole.</summary>
    public string WorkingDirectory =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(Directory) ? Environment.CurrentDirectory : Directory));

    /// <summary>Whether the tool is offered: switched on, on a system it knows how to end a command's processes on.</summary>
    public bool Offered => Enabled && OperatingSystem.IsLinux();
}
