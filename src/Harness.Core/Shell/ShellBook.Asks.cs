using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell.Commands;
using TheKrystalShip.Harness.Subagents;

namespace TheKrystalShip.Harness.Shell;

internal sealed partial class ShellBook
{
    // Of a command that meets several rules, the one its ask is under: what cannot be undone goes first.
    private static readonly string[] Gravest =
        [AlwaysAskRules.Disk, AlwaysAskRules.Delete, AlwaysAskRules.Download, AlwaysAskRules.Source, AlwaysAskRules.Publish, AlwaysAskRules.Push, AlwaysAskRules.Unclear];

    private readonly DownloadBook _downloads = new();

    /// <summary>A command as it was read before it may run.</summary>
    /// <param name="Ask">What the person is asked; null for one that runs without asking.</param>
    /// <param name="Reading">What it was read to do, whose downloads <see cref="KeepDownloads"/> takes once it may run.</param>
    /// <param name="Directory">The folder it was read in, and runs in.</param>
    /// <param name="Gone">The folder it would have run in, where that is no longer there.</param>
    internal readonly record struct Asked(PermissionAskPost? Ask, CommandReading Reading, string Directory, string? Gone);

    internal async Task<Asked> AskForAsync(string command, SubagentScope scope, CancellationToken cancellationToken, bool every = false)
    {
        var directory = DirectoryOf(scope, out var gone);
        if (_options.Ask == ShellAsk.None && !every)
            return new Asked(null, new CommandReading([], [], []), directory, gone);

        var reading = Read(command, directory, scope);
        return new Asked(AskFor(command, await StandingAsync(reading.Met, scope, cancellationToken), every), reading, directory, gone);
    }

    /// <summary>
    /// Keeps with the conversation what a command of it that may run downloads, so that a later one that runs it is known. A
    /// download the person let run is none any more, until it is made again.
    /// </summary>
    internal void KeepDownloads(SubagentScope scope, CommandReading reading) => _downloads.Keep(DownloadsOf(scope), reading, HostDisk.Instance);

    // A sub-agent works in its parent's folders, so what one of them fetches the other may run: they have one list.
    private string DownloadsOf(SubagentScope scope) => DownloadsOf(scope.Plugin, scope.Subject, scope.ParentId ?? scope.ConversationId);

    private string DownloadsOf(string plugin, string subject, string conversationId) => FolderOf(plugin, subject, conversationId) + ".downloads";

    private PermissionAskPost? AskFor(string command, IReadOnlyList<CommandFinding> met, bool every)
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

        return _options.Ask != ShellAsk.Every && !every ? null : new PermissionAskPost
        {
            Permission = ShellTool.Name,
            Patterns = [command],
            EveryTime = every,
            // "Always" saves this command alone. A rule reads * and ? as wildcards, so one that holds them can be allowed only once.
            Always = command.AsSpan().IndexOfAny('*', '?') >= 0 ? [] : null,
            Title = $"Run {ShellTool.Line(command)}",
            Summary = command,
        };
    }

    private CommandReading Read(string command, string directory, SubagentScope scope)
    {
        _secrets.Refresh();
        var given = _secrets.VariablesFor(command, directory);
        var place = new CommandPlace(
            _options.WorkingDirectory, directory,
            Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            name => given.TryGetValue(name, out var value) ? value : ShellProcess.Withholds(name) ? null : Environment.GetEnvironmentVariable(name))
        {
            Downloaded = _downloads.Of(DownloadsOf(scope)),
            Disk = HostDisk.Instance,
        };
        try
        {
            return CommandRules.Of(command, place);
        }
        catch (Exception ex)
        {
            // A fault of the reading's own is no reason to run what was not read, nor to run nothing.
            _logger.LogError(ex, "A command could not be read for what always asks, so it asks");
            return CommandReading.Unclear;
        }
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

    // Whether the folder is the project's, or lies in it and is of its repository. A link on the way there may lead to another's, and so
    // may a folder that is not there before the command runs; one with a ".git" of its own is another repository.
    private bool InProject(string? folder)
    {
        if (!Directory.Exists(folder))
            return false;
        string[] project = [_options.WorkingDirectory, HostDisk.Instance.Real(_options.WorkingDirectory)];
        for (; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (project.Contains(folder))
                return true;
            if (new DirectoryInfo(folder).LinkTarget is not null || Path.Exists(Path.Combine(folder, ".git")))
                return false;
        }

        return false;
    }
}
