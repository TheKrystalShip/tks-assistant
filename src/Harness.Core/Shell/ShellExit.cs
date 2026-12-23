namespace TheKrystalShip.Harness.Shell;

/// <summary>What an exit code means beside its number, where the number alone misleads.</summary>
internal static class ShellExit
{
    // A command stopped because the next in the pipe had read enough, as head does: nothing went wrong.
    private const int BrokenPipe = 141;

    /// <summary>The line that ends a command's result: its exit code, and what it means when that is known.</summary>
    public static string Line(string command, int code, IReadOnlyList<int>? pipe)
    {
        var note = code == 0 ? Hidden(pipe) : Meaning(command, code);
        return note is null ? $"Exit code: {code}" : $"Exit code: {code} ({note})";
    }

    // A pipe ends as its last command does, so a failure before it is not in the code.
    private static string? Hidden(IReadOnlyList<int>? pipe) =>
        pipe?.SkipLast(1).FirstOrDefault(c => c is not (0 or BrokenPipe)) is { } failed and not 0
            ? $"of the last command in the pipe; an earlier one ended with {failed}"
            : null;

    private static string? Meaning(string command, int code) => (LastProgram(command), code) switch
    {
        (_, 5) when command.Contains("-m unittest", StringComparison.Ordinal) =>
            "no tests were found: unittest runs TestCase classes alone, pytest runs test functions too",
        ("grep" or "egrep" or "fgrep" or "rg", 1) => "no matches",
        ("diff" or "cmp", 1) => "the files differ",
        ("test" or "[" or "[[", 1) => "the condition is false",
        ("pytest", 5) or (_, 5) when command.Contains("pytest", StringComparison.Ordinal) => "no tests were found",
        (_, 126) => "it cannot be executed",
        (_, 127) => "command not found",
        (_, 137) => "killed, often for using too much memory",
        (_, 139) => "it crashed: segmentation fault",
        _ => null,
    };

    // The program of the last simple command, whose code the shell answers with.
    private static string LastProgram(string command)
    {
        var last = command.Split(['|', ';', '&', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        var program = last.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => !w.Contains('=')) ?? "";
        return program[(program.LastIndexOf('/') + 1)..];
    }
}
