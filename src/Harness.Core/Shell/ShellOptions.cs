using Microsoft.Extensions.Configuration;

namespace TheKrystalShip.Harness.Shell;

/// <summary>Which of the shell's commands ask the person before they run.</summary>
public enum ShellAsk
{
    /// <summary>Every command, unless the person allowed it; the listed ones every time.</summary>
    Every,

    /// <summary>Only the commands that always ask.</summary>
    Listed,

    /// <summary>No command.</summary>
    None,
}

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
    /// Which commands the person is asked about first: <c>every</c> one, the <c>listed</c> ones that always ask
    /// (<see cref="AlwaysAskBook"/>), or <c>none</c>. None is for a harness where a command can harm nothing they care for, as in
    /// a container.
    /// </summary>
    public ShellAsk Ask { get; set; } = ShellAsk.Every;

    /// <summary>Refuses a value of <see cref="Ask"/> that is none of the three, in words that name them.</summary>
    /// <param name="harness">The section <c>Harness</c>, before it is bound.</param>
    internal static void CheckAsk(IConfigurationSection harness)
    {
        if (harness[$"Shell:{nameof(Ask)}"] is not { } given || Enum.GetNames<ShellAsk>().Contains(given, StringComparer.OrdinalIgnoreCase))
            return;
        throw new InvalidOperationException(
            $"Harness:Shell:Ask is \"{given}\". It is one of: every (each command asks the person first), listed (only the few commands that always ask), none (no command asks).");
    }

    /// <summary>
    /// The environment variables of the harness whose values are hidden from what a command prints, and from what <c>read</c> and
    /// <c>grep</c> give, beside the harness's own keys and what the <c>.env</c> files under <see cref="Directory"/> hold. A command
    /// still has the variable.
    /// </summary>
    public List<string> Secrets { get; set; } = [];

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
