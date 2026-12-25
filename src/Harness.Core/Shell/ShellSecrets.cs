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

/// <summary>A line of a project's <c>.env</c> file that holds a mark in a value's place.</summary>
/// <param name="Value">The value the file had there before; null for one that was never read.</param>
internal sealed record MarkedLine(string File, string Name, string? Value);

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

    // What the name of the password inside a variable's value ends in: "DATABASE_URL.password".
    private const string Inside = ".password";

    // How much of the time a text that arrives meanwhile may take to have the files read again.
    private const int LeastBetweenReads = 20;

    private readonly ShellOptions _options;
    private readonly ILogger<ShellSecrets> _logger;
    private readonly List<(string Name, string Value)> _fixed = [];
    private readonly HashSet<string> _own;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Text, IReadOnlyList<EnvVariable> Variables)> _read = new(StringComparer.Ordinal);
    // What was decided of each value of the project's files, by its name: whether it is hidden. It is decided once, when the value
    // is first read, so that nothing written later can show one that was hidden.
    private readonly Dictionary<(string Name, string Value), bool> _decided = [];
    private readonly List<(string Name, string Value)> _hidden = [];
    // What each file set a hidden variable to when it was last read with a value there.
    private readonly Dictionary<(string File, string Name), string> _had = [];
    private volatile Known _known = new(SecretSet.Empty, [], []);
    private bool _toldOfMore;
    private long _next;

    // The values as they were last read, the variables behind those of the project's files, each with its file, and the lines of those
    // files that hold a mark in a value's place.
    private sealed record Known(SecretSet Set, IReadOnlyList<(string File, EnvVariable Variable)> Project, IReadOnlyList<MarkedLine> Marked);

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
                    _fixed.AddRange(WithPasswords([new EnvVariable(name, value, value)]).SelectMany(Named));
            }
        }

        _own = [.. own.Select(k => k.Setting)];
        _known = new Known(new SecretSet(_fixed), [], []);
    }

    /// <summary>The values as they were last read.</summary>
    public SecretSet Current => _known.Set;

    /// <summary>
    /// The values for text that arrives while a command runs, which may be writing one: read again once a second at most, and more
    /// seldom where that takes long.
    /// </summary>
    public SecretSet Recent => Stopwatch.GetTimestamp() < Interlocked.Read(ref _next) ? Current : Refresh();

    /// <summary>The values as they are now: the project's files are read again where they changed.</summary>
    public SecretSet Refresh()
    {
        if (!_options.Offered)
            return SecretSet.Empty;

        lock (_gate)
        {
            var began = Stopwatch.GetTimestamp();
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
            var project = variables.SelectMany(f => f.Variables.Select(v => (f.File, Variable: v))).ToList();
            // A mark is no value, whoever wrote it there.
            var marked = project.Where(v => SecretSet.MarksIn(v.Variable.Value).Count > 0).ToList();
            project.RemoveAll(marked.Contains);
            Decide([.. project.Select(v => v.Variable)], files);
            project.RemoveAll(v => !_decided[(v.Variable.Name, v.Variable.Value)]);
            foreach (var (file, variable) in project.Where(v => !v.Variable.Unset))
                _had[(file, variable.Name)] = variable.Value;
            if (!project.SequenceEqual(_known.Project) || marked.Count + _known.Marked.Count > 0)
            {
                // The names the files give now come first: a value that has another name than it had is had by the new one.
                var set = project.SequenceEqual(_known.Project) ? _known.Set : new SecretSet(_fixed.Concat(project.SelectMany(v => Named(v.Variable))).Concat(_hidden));
                _known = new Known(set, project, [.. marked.Where(v => !v.Variable.Unset).Select(v => new MarkedLine(v.File, v.Variable.Name, _had.GetValueOrDefault((v.File, v.Variable.Name)))).Distinct()]);
            }

            var took = Stopwatch.GetTimestamp() - began;
            Interlocked.Exchange(ref _next, Stopwatch.GetTimestamp() + Math.Max(Stopwatch.Frequency, took * LeastBetweenReads));
            return _known.Set;
        }
    }

    /// <summary>The lines of the project's <c>.env</c> files that hold a mark where a value belongs, as they were last read.</summary>
    public IReadOnlyList<MarkedLine> Marked => _known.Marked;

    private static (string Name, string Value)[] Named(EnvVariable variable) => [(variable.Name, variable.Written), (variable.Name, variable.Value)];

    // The variables, and the password inside each whose value holds one: a program may print it alone, or in an address of its own. Of a
    // variable that is named a secret, so is each long random part; those stand last, since a value goes by the first name it has.
    private static List<EnvVariable> WithPasswords(IReadOnlyList<EnvVariable> variables) =>
        [.. variables.SelectMany(v => (EnvVariable[])[v, .. Addresses.Passwords(v.Value).Select(p => new EnvVariable(v.Name + Inside, p.Read, p.Written, Unset: true))]),
            .. variables.Where(v => PlainValues.NamesASecret(v.Name)).SelectMany(v => PlainValues.Keys(v.Value).Select(k => new EnvVariable(v.Name + Inside, k, k, Unset: true)))];

    // Whether each value read for the first time is hidden: not one that is plainly no secret, nor one that an example of the project
    // shows under the same name, as the project's last commit holds that example. In the folder it may be a copy of the .env file itself.
    private void Decide(List<EnvVariable> variables, List<string> files)
    {
        var unknown = variables.Where(v => !_decided.ContainsKey((v.Name, v.Value))).ToList();
        if (unknown.Count == 0)
            return;

        bool Plain(EnvVariable variable) => PlainValues.Is(variable.Name, variable.Value, _options.WorkingDirectory);

        // One too short to be hidden needs no example.
        var examples = unknown.Any(v => v.Value.Length >= SecretSet.LeastLength && !Plain(v)) ? files.Where(f => EnvFile.IsTemplate(Path.GetFileName(f))) : [];
        var began = Stopwatch.GetTimestamp();
        var shown = examples
            .SelectMany(f => WithPasswords(EnvFile.Read(GitHead.Text(f, MostBytes, GitPatience - Stopwatch.GetElapsedTime(began)) ?? "")))
            .Select(v => (v.Name, v.Value)).ToHashSet();
        foreach (var variable in unknown)
        {
            var hide = !shown.Contains((variable.Name, variable.Value)) && !Plain(variable);
            _decided[(variable.Name, variable.Value)] = hide;
            if (hide)
                _hidden.AddRange(Named(variable));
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
    public ToolOutput? RefusalFor(LlmToolCall call)
    {
        var command = call.Name.Name == ShellTool.Name ? call.GetString("command") : null;
        return (call.Name.Name switch
        {
            ShellTool.Name => WhyNot(ShellTool.Name, command),
            FileTools.Write => WhyNot(FileTools.Write, call.GetString("content")),
            FileTools.Edit => WhyNot(FileTools.Edit, call.GetString("old_string"), call.GetString("new_string")),
            _ => null,
        }) is { } refusal
            ? ToolOutput.Failure(refusal) with { Refused = true, TurnedAway = true, Outcome = Outcome }
            : null;
    }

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

        // The password inside an address is had with the whole address, by its variable.
        bool HasIt(string name) => AName().IsMatch(name) && (Environment.GetEnvironmentVariable(name) is not null || GivenTo(name).Count > 0);
        var parts = usable.Where(n => n.EndsWith(Inside, StringComparison.Ordinal) && HasIt(n[..^Inside.Length])).ToList();
        var given = usable.Select(n => parts.Contains(n) ? n[..^Inside.Length] : n).Distinct(StringComparer.Ordinal).Where(HasIt).ToList();
        if (given.Count == 0)
            return $"{opening} Nothing sets {string.Join(" or ", usable)} now, so no command is given {(one ? "it" : "them")}. Leave {(one ? "it" : "them")} out.";

        if (parts.Count > 0)
            opening += string.Concat(parts.Select(p => $" {SecretSet.Mark(p)} is the password inside the value of {p[..^Inside.Length]}, so use that value whole."));
        var several = given.Where(n => GivenTo(n).Select(v => v.Value).Distinct(StringComparer.Ordinal).Count() > 1).ToList();
        var command = texts[0]!;
        var written = usable.GroupBy(n => MarkPlaces.Of(command, command.IndexOf(SecretSet.Mark(n), StringComparison.Ordinal)))
            .Select(g => (Place: g.Key, Names: g.Select(n => parts.Contains(n) ? n[..^Inside.Length] : n).Where(given.Contains).Distinct(StringComparer.Ordinal).ToList()))
            .Where(g => g.Names.Count > 0)
            .Select(g => InPlace(g.Place, g.Names));
        return $"{opening} {string.Join(" ", written)} The command is given the value. "
            + (several.Count == 0 ? "" : $"More than one file gives {string.Join(" and ", several)}, so load the one you mean first, in the same command: set -a; . ./.env; set +a. ")
            + "To change something else in a file that holds it, change only that line, with sed -i.";
    }

    // How the variables are written where the marks stand, so that what is said here, done to the letter, gives the value.
    private static string InPlace(MarkPlace place, List<string> names)
    {
        var (its, stands, it) = names.Count == 1 ? ("its", "it stands", "it") : ("their", "they stand", "them");
        string All(Func<string, string> written) => string.Join(" and ", names.Select(written));
        return place switch
        {
            MarkPlace.Single => $"Write {All(n => $"'\"${n}\"'")} in {its} place, with each of these quotes: {stands} in single quotes, which keep a variable as text, so close them before {it} and open them again behind {it}.",
            MarkPlace.Document => $"Write {All(n => $"${n}")} in {its} place, without quotes, since {stands} in a here-document.",
            MarkPlace.QuotedDocument => $"Write {All(n => $"${n}")} in {its} place, without quotes, and leave out the quotes around the word that ends the here-document, which keep a variable as text.",
            _ => $"Write {All(n => $"\"${n}\"")} in {its} place, in double quotes.",
        };
    }

    // What each of the project's files sets the variable to, the last line that sets it counting as it does for a program; and where a
    // mark took the value's place, what the file had there.
    private List<(string Folder, string Value)> GivenTo(string name)
    {
        var known = _known;
        var set = known.Project.Where(v => v.Variable.Name == name && !v.Variable.Unset).Select(v => (v.File, v.Variable.Value)).ToList();
        return [.. known.Marked.Where(m => m.Name == name && m.Value is not null && !set.Exists(s => s.File == m.File)).Select(m => (m.File, Value: m.Value!)).Concat(set)
            .GroupBy(v => v.File, StringComparer.Ordinal)
            .Select(g => (Path.GetDirectoryName(g.Key)!, g.Last().Value))];
    }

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
            // What a link leads to has a length of its own.
            var file = File.ResolveLinkTarget(path, returnFinalTarget: true) as FileInfo ?? new FileInfo(path);
            // Empty, or a pipe or a device, whose reading has no end.
            if (file.Length == 0)
                return [];
            if (file.Length > MostBytes)
            {
                _logger.LogWarning("{Path} is too large for a file of variables, so what it holds is not hidden", path);
                return [];
            }

            // Read each time: neither the time nor the length of a file says that it is the same.
            var text = File.ReadAllText(path);
            if (_read.TryGetValue(path, out var held) && held.Text == text)
                return held.Variables;
            var variables = WithPasswords(EnvFile.Read(text));
            _read[path] = (text, variables);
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

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex AName();
}
