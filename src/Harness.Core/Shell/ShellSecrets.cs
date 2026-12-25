using System.Diagnostics;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Search;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Shell;

/// <summary>A key the harness holds itself, by the name of the setting that gives it.</summary>
/// <param name="Setting">The setting, as an environment variable names it: <c>Llm__LlamaCpp__ApiKey</c>.</param>
/// <param name="Value">The key.</param>
public sealed record HarnessKey(string Setting, string Value);

/// <summary>What else of this host's settings is a key, beside those of the core: a host registers one for its own.</summary>
public interface IHarnessKeys
{
    IEnumerable<HarnessKey> Keys();
}

/// <summary>
/// The values a host with a shell hides from its assistant: the harness's own keys, the environment variables an operator names
/// (<see cref="ShellOptions.Secrets"/>), and what the <c>.env</c> files of the project (<see cref="ShellOptions.Directory"/>) hold.
/// A value is replaced by its mark where the text comes in, so the model, the record, every screen and the file with a command's
/// output hold the same.
/// </summary>
/// <remarks>
/// It guards against accidents: a command that encodes a value, or sends it away, passes by. No value is ever logged.
/// </remarks>
internal sealed partial class ShellSecrets
{
    /// <summary>What a surface shows beside a call that was not run because it held a mark.</summary>
    public const string Outcome = "it holds a hidden value";

    // More folders than a project has; a home or a disk named as the project has more, and the nearest are looked into first.
    private const int MostFolders = 5_000;

    private const int MostBytes = 1024 * 1024;

    // How long git may take over all the examples it is asked for at once.
    private static readonly TimeSpan GitPatience = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The whole values a <c>.env</c> file commonly holds that are no secret and stand in much of what a command prints. One that only
    /// begins or ends with such a word is hidden.
    /// </summary>
    internal static IReadOnlySet<string> Ordinary { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "127.0.0.1", "development", "production", "postgres", "postgresql", "information",
    };

    private readonly ShellOptions _options;
    private readonly ILogger<ShellSecrets> _logger;
    private readonly List<(string Name, string Value)> _fixed = [];
    private readonly HashSet<string> _own;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTime Written, long Length, IReadOnlyList<EnvVariable> Variables)> _read = new(StringComparer.Ordinal);
    // What was decided of each value of the project's files, by its name: whether it is hidden. It is decided once, when the value
    // is first read, so that nothing written later can show one that was hidden.
    private readonly Dictionary<(string Name, string Value), bool> _decided = [];
    private readonly List<(string Name, string Value)> _hidden = [];
    private volatile Known _known = new(SecretSet.Empty, []);
    private bool _toldOfMore;

    // The values as they were last read, and the variables behind those of the project's files, each with its file.
    private sealed record Known(SecretSet Set, IReadOnlyList<(string File, EnvVariable Variable)> Project);

    public ShellSecrets(
        IOptions<HarnessOptions> options, IOptions<LlamaCppOptions> model, IOptions<WebSearchOptions> search, IEnumerable<IHarnessKeys> more,
        ILogger<ShellSecrets> logger)
    {
        _options = options.Value.Shell;
        _logger = logger;
        var own = new List<HarnessKey>();
        void Add(string setting, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                own.Add(new HarnessKey(setting, value));
        }

        if (_options.Offered)
        {
            Add($"{LlamaCppOptions.Section.Replace(":", "__", StringComparison.Ordinal)}__ApiKey", model.Value.ApiKey);
            foreach (var (provider, i) in search.Value.Providers.Select((p, i) => (p, i)))
            {
                Add($"{WebSearchOptions.Section}__Providers__{i}__ApiKey", provider.ApiKey);
                Add($"{WebSearchOptions.Section}__Providers__{i}__Token", provider.Token);
            }

            own.AddRange(more.SelectMany(m => m.Keys()).Where(k => !string.IsNullOrWhiteSpace(k.Value)));
            _fixed.AddRange(own.Select(k => (k.Setting, k.Value)));
            foreach (var name in _options.Secrets.Select(n => n.Trim()).Where(n => n.Length > 0))
            {
                if (Environment.GetEnvironmentVariable(name) is not { Length: > 0 } value)
                    _logger.LogWarning("Harness:Shell:Secrets names {Variable}, which the harness's environment does not hold: nothing is hidden for it", name);
                else if (value.Trim().Length < SecretSet.LeastLength)
                    _logger.LogWarning("The value of {Variable} is shorter than {Least} characters, so it is not hidden", name, SecretSet.LeastLength);
                else
                    _fixed.Add((name, value));
            }
        }

        _own = [.. own.Select(k => k.Setting)];
        _known = new Known(new SecretSet(_fixed), []);
    }

    /// <summary>The values as they were last read, for text that arrives while a command runs.</summary>
    public SecretSet Current => _known.Set;

    /// <summary>The values as they are now: the project's files are read again where they changed.</summary>
    public SecretSet Refresh()
    {
        if (!_options.Offered)
            return SecretSet.Empty;

        lock (_gate)
        {
            var files = EnvFile.Under(_options.WorkingDirectory, MostFolders, out var whole);
            if (!whole && !_toldOfMore)
            {
                _toldOfMore = true;
                _logger.LogWarning(
                    "{Directory} holds more than {Most} folders: the .env files of the nearest ones are known, and what the others hold is not hidden",
                    _options.WorkingDirectory, MostFolders);
            }

            foreach (var gone in _read.Keys.Except(files).ToList())
                _read.Remove(gone);
            var variables = files.Where(f => !EnvFile.IsTemplate(Path.GetFileName(f))).Select(f => (File: f, Variables: VariablesOf(f))).ToList();
            var project = variables.SelectMany(f => f.Variables.Select(v => (f.File, Variable: v)))
                .Where(v => !Ordinary.Contains(v.Variable.Value))
                .ToList();
            Decide([.. project.Select(v => v.Variable)], files);
            project.RemoveAll(v => !_decided[(v.Variable.Name, v.Variable.Value)]);
            if (!project.SequenceEqual(_known.Project))
            {
                // The names the files give now come first: a value that has another name than it had is had by the new one.
                var now = project.SelectMany(v => new[] { (v.Variable.Name, v.Variable.Written), (v.Variable.Name, v.Variable.Value) });
                _known = new Known(new SecretSet(_fixed.Concat(now).Concat(_hidden)), project);
            }

            return _known.Set;
        }
    }

    // Whether each value read for the first time is hidden. One that an example of the project shows under the same name is not, as
    // the project's last commit holds that example: in the folder it may be a copy of the .env file itself.
    private void Decide(List<EnvVariable> variables, List<string> files)
    {
        var unknown = variables.Where(v => !_decided.ContainsKey((v.Name, v.Value))).ToList();
        if (unknown.Count == 0)
            return;

        // One too short to be hidden needs no example.
        var examples = unknown.Any(v => v.Value.Length >= SecretSet.LeastLength) ? files.Where(f => EnvFile.IsTemplate(Path.GetFileName(f))) : [];
        var began = Stopwatch.GetTimestamp();
        var shown = examples
            .SelectMany(f => EnvFile.Read(GitHead.Text(f, MostBytes, GitPatience - Stopwatch.GetElapsedTime(began)) ?? ""))
            .Select(v => (v.Name, v.Value)).ToHashSet();
        foreach (var variable in unknown)
        {
            var hide = !shown.Contains((variable.Name, variable.Value));
            _decided[(variable.Name, variable.Value)] = hide;
            if (hide)
                _hidden.AddRange([(variable.Name, variable.Written), (variable.Name, variable.Value)]);
        }
    }

    /// <summary>
    /// The project's variables <paramref name="command"/> asks for by name, for its environment: a value the model saw as a mark is
    /// had by writing <c>$NAME</c>, whether or not anything loaded the file it stands in. One already in the harness's own
    /// environment, or one two files give different values, is not among them.
    /// </summary>
    public IReadOnlyDictionary<string, string> VariablesFor(string command, string directory)
    {
        var wanted = AVariable().Matches(command).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        return wanted.Where(name => Environment.GetEnvironmentVariable(name) is null)
            .Select(name => (Key: name, Value: ValueIn(GivenTo(name), directory)))
            .Where(v => v.Value is not null)
            .ToDictionary(v => v.Key, v => v.Value!, StringComparer.Ordinal);
    }

    /// <summary>
    /// The answer to a call of the shell or of a file tool that would write a mark where the value belongs; null for any other.
    /// </summary>
    public ToolOutput? RefusalFor(LlmToolCall call) =>
        (call.Name.Name switch
        {
            ShellTool.Name => WhyNot(ShellTool.Name, call.GetString("command")),
            FileTools.Write => WhyNot(FileTools.Write, call.GetString("content")),
            FileTools.Edit => WhyNot(FileTools.Edit, call.GetString("old_string"), call.GetString("new_string")),
            _ => null,
        }) is { } refusal
            ? ToolOutput.Failure(refusal) with { Refused = true, TurnedAway = true, Outcome = Outcome }
            : null;

    private string? WhyNot(string tool, params string?[] texts)
    {
        if (!_options.Offered || texts.SelectMany(t => SecretSet.MarksIn(t ?? "")).Distinct(StringComparer.Ordinal).ToList() is not { Count: > 0 } names)
            return null;

        Refresh();
        var marks = string.Join(" and ", names.Select(SecretSet.Mark));
        var one = names.Count == 1;
        var opening = $"{(tool == ShellTool.Name ? "Nothing was run" : "Nothing was written")}: {marks} {(one ? "stands for a hidden value and is" : "stand for hidden values and are")} not the text itself.";
        var usable = names.Where(n => !_own.Contains(n)).ToList();
        if (usable.Count == 0)
            return $"{opening} {(one ? "It is a key" : "They are keys")} of the assistant's own, which no command is given. Leave {(one ? "it" : "them")} out.";

        if (tool != ShellTool.Name)
            return $"{opening} Leave that line of the file as it is, and change only the others with {FileTools.Edit}.";

        var given = usable.Where(n => Environment.GetEnvironmentVariable(n) is not null || GivenTo(n).Count > 0).ToList();
        if (given.Count == 0)
            return $"{opening} Nothing sets {string.Join(" or ", usable)} now, so no command is given {(one ? "it" : "them")}. Leave {(one ? "it" : "them")} out.";

        var variables = string.Join(" and ", given.Select(n => $"\"${n}\""));
        var several = given.Where(n => GivenTo(n).Select(v => v.Value).Distinct(StringComparer.Ordinal).Count() > 1).ToList();
        return $"{opening} Write {variables} in {(given.Count == 1 ? "its" : "their")} place, in double quotes: the command is given the value. "
            + (several.Count == 0 ? "" : $"More than one file gives {string.Join(" and ", several)}, so load the one you mean first, in the same command: set -a; . ./.env; set +a. ")
            + "To change something else in a file that holds it, change only that line, with sed -i.";
    }

    // What each of the project's files sets the variable to, the last line that sets it counting as it does for a program.
    private List<(string Folder, string Value)> GivenTo(string name) =>
        [.. _known.Project.Where(v => v.Variable.Name == name && !v.Variable.Commented)
            .GroupBy(v => v.File, StringComparer.Ordinal)
            .Select(g => (Path.GetDirectoryName(g.Key)!, g.Last().Variable.Value))];

    // The value a command run in the folder is meant to have: the one there is, or that of the nearest file above it.
    private static string? ValueIn(List<(string Folder, string Value)> given, string directory)
    {
        if (given.Select(v => v.Value).Distinct(StringComparer.Ordinal).Count() == 1)
            return given[0].Value;
        var nearest = given.Where(v => directory == v.Folder || directory.StartsWith(v.Folder + "/", StringComparison.Ordinal))
            .GroupBy(v => v.Folder.Length).MaxBy(g => g.Key)?.Select(v => v.Value).Distinct(StringComparer.Ordinal).ToList();
        return nearest is [var only] ? only : null;
    }

    private IReadOnlyList<EnvVariable> VariablesOf(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (_read.TryGetValue(path, out var held) && held.Written == file.LastWriteTimeUtc && held.Length == file.Length)
                return held.Variables;
            // Empty, or a pipe or a device, whose reading has no end.
            if (file.Length == 0)
                return [];
            if (file.Length > MostBytes)
            {
                _logger.LogWarning("{Path} is too large for a file of variables, so what it holds is not hidden", path);
                return [];
            }

            var variables = EnvFile.Read(File.ReadAllText(path));
            _read[path] = (file.LastWriteTimeUtc, file.Length, variables);
            return variables;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed meanwhile, or not this account's to read: then no command of its reads it either.
            _read.Remove(path);
            return [];
        }
    }

    [GeneratedRegex(@"\$\{?([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex AVariable();
}
