using System.Globalization;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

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

    /// <summary>What a file tool adds when it is given a path it does not reach: the shell does.</summary>
    public const string Elsewhere = "These are this tool's own folders: a path of the machine is read, searched and changed with shell (ls, cat, grep, sed).";

    /// <summary>Whether the harness runs <paramref name="tool"/> as the shell.</summary>
    public static bool Handles(Tool tool) => tool.Name == Name;

    /// <summary>The tool on a host with <paramref name="options"/>.</summary>
    public static LlmToolDefinition DefinitionFor(ShellOptions options) => LlmToolDefinition.FromSchema(
        new Tool(Name),
        string.Join(
            '\n',
            $"Runs a bash command on this Linux machine, in {options.WorkingDirectory}, and returns what it printed and its exit code.",
            "- Every call is a new shell in that folder: a cd or a variable does not last. Join steps with &&.",
            "- It has no input to type into: pass flags such as -y to a command that asks.",
            "- To read, search or change files that read, grep and edit reach, use those tools.",
            "- Long output is shown by its start and its end; the result names the file that holds all of it.",
            $"- A command still running after {Length(options.ForegroundWait)} goes on in the background. You are told when it ends, "
            + "with its output: never poll, sleep or start it again.",
            "- What a command leaves running ends with it: start a server with background."),
        $$"""
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The command line to run." },
            "background": { "type": "boolean", "description": "true answers at once and leaves the command running: a server, or long work beside other work. Default false." },
            "timeout": { "type": "integer", "description": "Seconds after which the command is stopped. Default and most: {{(int)options.MaxTimeout.TotalSeconds}}." },
            "stop": { "type": "string", "description": "The id of a background command to stop, such as sh_1a2b3c4d, given without command." }
          }
        }
        """)
        with { Title = "{command}", Kind = ToolClasses.Write, General = true, ResultLimit = options.ResultChars + 4000 };

    /// <summary>What the model reads of a command left running.</summary>
    public static string Running(string id, string output, TimeSpan? waited) =>
        string.Join(
            '\n',
            waited is { } time
                ? $"The command is still running after {Length(time)} and goes on in the background (id: {id})."
                : $"The command runs in the background (id: {id}).",
            $"You will receive a <background-result kind=\"shell\"> message when it ends. What it prints goes to {output}.",
            "DO NOT sleep, poll or start it again. Work on something else, or tell the user what is running and end your response.",
            $"To stop it, call {Name} with {{\"stop\": \"{id}\"}} and no command.");

    /// <summary>The report of a background command, in the form a sub-agent's has.</summary>
    public static string Report(string id, string state, string command, string body) =>
        $"<background-result kind=\"shell\" id=\"{id}\" state=\"{state}\" command=\"{Line(command).Replace('"', '\'')}\">\n{body}\n</background-result>";

    /// <summary>A command on one short line.</summary>
    public static string Line(string command)
    {
        var line = command.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..117] + "...";
    }

    /// <summary>A length of time in words: <c>45 s</c>, <c>2 min</c>, <c>1 h</c>.</summary>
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
    public string? Stop { get; init; }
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
