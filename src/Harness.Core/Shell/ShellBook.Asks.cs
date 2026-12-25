using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell.Commands;
using TheKrystalShip.Harness.Subagents;

namespace TheKrystalShip.Harness.Shell;

internal sealed partial class ShellBook
{
    // Of a command that meets several rules, the one its ask is under: what cannot be undone goes first.
    private static readonly string[] Gravest =
        [AlwaysAskRules.Disk, AlwaysAskRules.Delete, AlwaysAskRules.Download, AlwaysAskRules.Publish, AlwaysAskRules.Push, AlwaysAskRules.Unclear];

    // The most files a conversation is known to have downloaded, the last ones kept.
    private const int MostDownloads = 200;

    /// <summary>
    /// What the person is asked before <paramref name="command"/> runs, null for one that runs without asking; and the files it
    /// downloads, which <see cref="KeepDownloads"/> takes once it may run.
    /// </summary>
    internal async Task<(PermissionAskPost? Ask, IReadOnlyList<string> Downloads)> AskForAsync(
        string command, SubagentScope scope, CancellationToken cancellationToken)
    {
        if (_options.Ask == ShellAsk.None)
            return (null, []);

        var (found, downloads) = Read(command, scope);
        return (AskFor(command, await StandingAsync(found, scope, cancellationToken)), downloads);
    }

    /// <summary>Keeps with the conversation what a command of it downloads, so that a later one that runs it is known.</summary>
    internal void KeepDownloads(SubagentScope scope, IReadOnlyList<string> downloads)
    {
        if (downloads.Count == 0)
            return;
        Directory.CreateDirectory(FolderOf(scope));
        File.WriteAllLines(DownloadsOf(scope), DownloadedBy(scope).Concat(downloads.Where(d => !d.Contains('\n', StringComparison.Ordinal))).Distinct(StringComparer.Ordinal).TakeLast(MostDownloads));
    }

    private string DownloadsOf(SubagentScope scope) => Path.Combine(FolderOf(scope), "downloads");

    private string[] DownloadedBy(SubagentScope scope) => File.Exists(DownloadsOf(scope)) ? File.ReadAllLines(DownloadsOf(scope)) : [];

    private PermissionAskPost? AskFor(string command, IReadOnlyList<CommandFinding> met)
    {
        if (met.Count > 0)
        {
            var title = string.Join(" and ", met.Select((m, i) => i == 0 ? m.Title : char.ToLowerInvariant(m.Title[0]) + m.Title[1..]));
            return new PermissionAskPost
            {
                Permission = ShellTool.Name,
                Patterns = [command],
                EveryTime = true,
                Rule = met[0].Rule,
                // A folder named by a variable of the project's may be a hidden value.
                Title = _secrets.Current.Hide(title),
                Summary = command,
            };
        }

        return _options.Ask != ShellAsk.Every ? null : new PermissionAskPost
        {
            Permission = ShellTool.Name,
            Patterns = [command],
            // "Always" saves this command alone. A rule reads * and ? as wildcards, so one that holds them can be allowed only once.
            Always = command.AsSpan().IndexOfAny('*', '?') >= 0 ? [] : null,
            Title = $"Run {ShellTool.Line(command)}",
            Summary = command,
        };
    }

    private CommandReading Read(string command, SubagentScope scope)
    {
        _secrets.Refresh();
        var directory = DirectoryOf(scope, out _);
        var given = _secrets.VariablesFor(command, directory);
        var place = new CommandPlace(
            _options.WorkingDirectory, directory,
            Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            name => given.TryGetValue(name, out var value) ? value : ShellProcess.Withholds(name) ? null : Environment.GetEnvironmentVariable(name))
        {
            Downloaded = DownloadedBy(scope),
        };
        return CommandRules.Of(command, place);
    }

    // The rules met that ask, the gravest first: not a push the person let go from the project's folder.
    private async Task<IReadOnlyList<CommandFinding>> StandingAsync(
        IReadOnlyList<CommandFinding> found, SubagentScope scope, CancellationToken cancellationToken)
    {
        if (found.Any(f => f.Rule == AlwaysAskRules.Push)
            && AlwaysAskBook.PushesFreely(_options.WorkingDirectory, await _approvals.ListAsync(scope.Plugin, scope.Subject, cancellationToken)))
            found = [.. found.Where(f => f.Rule != AlwaysAskRules.Push || !InProject(f.Folder))];

        // What is known of a command says more than that some of it is not.
        var known = found.Where(f => f.Rule != AlwaysAskRules.Unclear).ToList();
        return [.. (known.Count > 0 ? known : found).OrderBy(f => Array.IndexOf(Gravest, f.Rule)).DistinctBy(f => f.Title)];
    }

    // Whether the folder is the project's or lies in it; a link on the way there may lead to another's.
    private bool InProject(string? folder)
    {
        for (; folder is not null && folder.StartsWith(_options.WorkingDirectory, StringComparison.Ordinal); folder = Path.GetDirectoryName(folder))
        {
            if (folder == _options.WorkingDirectory)
                return true;
            if (new DirectoryInfo(folder).LinkTarget is not null)
                return false;
        }

        return false;
    }
}
