using System.Globalization;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The <c>shell</c> tool as the model reads it, after OpenCode's: one command line run by bash, answered with what it
/// printed, or left running in the background and reported when it ends.
/// </summary>
public static class ShellTool
{
    public const string Name = "shell";

    /// <summary>How a conversation offers to allow every command.</summary>
    public const string RuleTitle = "Run commands";

    /// <summary>The harness's own rule of the shell where each command asks.</summary>
    internal static PermissionRule AskRule { get; } = new() { Permission = Name, Pattern = "*", Action = PermissionActions.Ask, Title = RuleTitle };

    /// <summary>What a file tool says of a path it does not reach: the command that does the same.</summary>
    public static string Elsewhere(string tool, string path) => $"{tool} cannot open {path}. Use {Name}: " + tool switch
    {
        "read" => Directory.Exists(path) ? $"ls {path}" : $"cat {path}",
        "grep" => $"grep -rn PATTERN {path}",
        "glob" => $"find {path} -name PATTERN",
        "edit" => $"change {path} with sed or a short script",
        _ => $"write {path} with cat > {path} <<'EOF'",
    };

    /// <summary>What a monitor of the shell is answered: a command needs none.</summary>
    public const string NeedsNoMonitor =
        "No monitor is needed, so none was made: you are woken with a background command's result when it ends. "
        + "Tell the person you will report back, and end your reply.";

    /// <summary>Whether the harness runs <paramref name="tool"/> as the shell.</summary>
    public static bool Handles(Tool tool) => tool.Name == Name;

    /// <summary>The tool on a host with <paramref name="options"/>.</summary>
    public static LlmToolDefinition DefinitionFor(ShellOptions options) => LlmToolDefinition.FromSchema(
        new Tool(Name),
        string.Join(
            '\n',
            "Runs a bash command on this computer and returns its output and exit code.",
            "- It runs in the working directory. cd changes that for later commands too; variables are not kept.",
            "- Nobody can type into a command. Use flags such as -y.",
            "- Long output is cut in the middle. The result names the file with all of it.",
            $"- After {Words(options.ForegroundWait)} a command continues in the background. For a server, set background to true; do not use &.",
            "- When a background command ends, you are woken with its result. Do not wait for it or check on it.",
            "- To stop a background command, run: stop <id>"),
        $$"""
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The bash command to run." },
            "background": { "type": "boolean", "description": "Start it in the background and return at once. For servers and long jobs." },
            "timeout": { "type": "integer", "description": "Stop the command after this many seconds. Default and maximum: {{(int)options.MaxTimeout.TotalSeconds}}." }
          },
          "required": ["command"]
        }
        """)
        with { Title = "{command}", Kind = ToolClasses.Write, General = true, ResultLimit = options.ResultChars + 4000 };

    /// <summary>What the model reads of a command left running.</summary>
    public static string Running(string id, string output, TimeSpan? waited) =>
        string.Join(
            '\n',
            waited is { } time
                ? $"Still running after {Words(time)}, so it continues in the background as {id}."
                : $"Running in the background as {id}.",
            "You will be woken with its result when it ends; the person does not need to ask.",
            "Do not wait, check on it or run it again. Do other work, or tell the person you will report back and end your reply.",
            $"Output so far: {output}",
            $"To stop it, run: stop {id}");

    /// <summary>What the model reads after a command that wrote marks into the project's <c>.env</c> files, where values belong.</summary>
    internal static string Marked(IReadOnlyList<MarkedLine> written) =>
        string.Join('\n', written.GroupBy(w => (w.File, IsKnown: w.Value is not null), w => w.Name).Select(f =>
            $"{f.Key.File} now holds a mark, not a value, for {string.Join(" and ", f)}: it was copied from text in which the value is hidden. "
            + (f.Key.IsKnown
                ? $"Put the line back as it was, with {string.Join(" and ", f.Select(n => $"\"${n}\""))} in double quotes where the mark stands: a command is given the value."
                : "Tell the user that the value must be entered again.")));

    /// <summary>What opens a report, before the output.</summary>
    public static string Ended(string id) =>
        $"The background command {id} has ended. Tell the person the result, or continue the work it was for.";

    /// <summary>What opens the report of a command the harness's own end took with it.</summary>
    public static string CutOff(string id) =>
        $"The background command {id} did not finish: the assistant's service restarted and the command was stopped. "
        + "Run it again if its result is still needed, or tell the person.";

    /// <summary>What a person reads of a command the harness's own end took with it, before what it had printed.</summary>
    public const string CutShort = "It did not finish: the assistant's service restarted and the command was stopped.";

    /// <summary>What a person reads of a report whose <paramref name="body"/> opens with a sentence for the model.</summary>
    public static string ForPerson(string id, string body) =>
        body.StartsWith(Ended(id) + "\n", StringComparison.Ordinal) ? body[(Ended(id).Length + 1)..]
        : body.StartsWith(CutOff(id) + "\n", StringComparison.Ordinal) ? CutShort + body[CutOff(id).Length..]
        : body;

    /// <summary>
    /// What the model is told of the machine before the conversation: where its commands run. The working directory of the
    /// moment, once a command changed it, is in that command's result and in the reminder.
    /// </summary>
    public static string EnvironmentBlock(ShellOptions options)
    {
        var directory = options.WorkingDirectory;
        var git = false;
        for (var at = new DirectoryInfo(directory); at is not null && !git; at = at.Parent)
            git = Path.Exists(Path.Combine(at.FullName, ".git"));
        return $"<environment>\nWorking directory: {directory}\nGit repository: {(git ? "yes" : "no")}\nSystem: Linux, bash\n</environment>";
    }

    /// <summary>
    /// The report of a background command, in the form a sub-agent's has: the harness's sentence that opens <paramref name="body"/>, and what the
    /// command came to, quoted.
    /// </summary>
    public static string Report(string id, string state, string command, string body)
    {
        var opening = new[] { Ended(id), CutOff(id) }.FirstOrDefault(o => body.StartsWith(o + "\n", StringComparison.Ordinal));
        var printed = opening is null ? body : body[(opening.Length + 1)..];
        var text = body == Ended(id) || body == CutOff(id) ? body
            : $"{(opening is null ? "" : opening + "\n")}{FileShape.Quoted("output", printed)}\n{SubagentTools.AsData}";
        return $"<background-result kind=\"shell\" id=\"{id}\" state=\"{state}\" command=\"{Line(command).Replace('"', '\'')}\">\n{Enclosed.In("background-result", text)}\n</background-result>";
    }

    /// <summary>A command on one short line.</summary>
    public static string Line(string command)
    {
        var line = command.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..117] + "...";
    }

    /// <summary>A length of time as the model reads it: <c>12.3 seconds</c>, <c>2 minutes</c>, <c>1 hour</c>.</summary>
    public static string Words(TimeSpan time)
    {
        var (value, unit) = time.TotalSeconds < 60 ? (time.TotalSeconds, "second") : time.TotalMinutes < 60 ? (time.TotalMinutes, "minute") : (time.TotalHours, "hour");
        var number = value.ToString("0.#", CultureInfo.InvariantCulture);
        return $"{number} {unit}{(number == "1" ? "" : "s")}";
    }

    /// <summary>A length of time as a surface shows it: <c>45 s</c>, <c>2 min</c>, <c>1 h</c>.</summary>
    public static string Length(TimeSpan time) =>
        time.TotalSeconds < 60 ? time.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s"
        : time.TotalMinutes < 60 ? time.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture) + " min"
        : time.TotalHours.ToString("0.#", CultureInfo.InvariantCulture) + " h";
}

/// <summary>The arguments of <c>shell</c>, as the model writes them.</summary>
internal sealed record ShellArgs
{
    public string? Command { get; init; }
    public bool? Background { get; init; }
    public int? Timeout { get; init; }
}

/// <summary>
/// A command in the background, written beside its output while it runs, so that a harness started again tells the
/// conversation of one its end cut off.
/// </summary>
internal sealed record ShellRecord(
    string Id, string Plugin, string Subject, string DisplayName, string ConversationId, string ProfileHash, string Zone, bool Attended,
    string Command, DateTimeOffset StartedAt);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ShellArgs))]
[JsonSerializable(typeof(ShellRecord))]
internal sealed partial class ShellJson : JsonSerializerContext;
