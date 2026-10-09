using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Tuning mode. With <see cref="AssistantPluginOptions.TuneFrom"/> set, it watches <c>prompt.md</c> and
/// <c>skills/</c> under that directory and registers the profile again when they change, so a prompt or a
/// skill is edited and tried without a build or a restart. The harness holds the new profile within one
/// registration watch of the plugin. Without <c>TuneFrom</c> it does nothing.
/// </summary>
internal sealed class ProfileTuner(
    PluginRegistration registration, IOptions<AssistantPluginOptions> options, ILogger<ProfileTuner> logger)
    : IHostedService, IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _pending;
    private Task _last = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var directory = options.Value.TuneFrom;
        if (directory.Length == 0)
            return Task.CompletedTask;

        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Assistant:TuneFrom names '{directory}', which does not exist.");

        _watcher = new FileSystemWatcher(Path.GetFullPath(directory))
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = false,
        };
        _watcher.Changed += (_, e) => Changed(e.FullPath);
        _watcher.Created += (_, e) => Changed(e.FullPath);
        _watcher.Deleted += (_, e) => Changed(e.FullPath);
        _watcher.Renamed += (_, e) => { Changed(e.OldFullPath); Changed(e.FullPath); };
        _watcher.EnableRaisingEvents = true;
        logger.LogWarning("Tuning mode: reading the prompt and skills from {Directory} and registering them whenever they change", directory);
        return Task.CompletedTask;
    }

    private void Changed(string path)
    {
        var relative = Path.GetRelativePath(options.Value.TuneFrom, path).Replace('\\', '/');
        if (relative != PluginProfileLoader.PromptFile
            && !relative.StartsWith(PluginProfileLoader.SkillsDirectory + "/", StringComparison.Ordinal))
            return;

        CancellationTokenSource mine;
        lock (_gate)
        {
            _pending?.Cancel();
            mine = _pending = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            _last = ReloadAfterQuietAsync(mine);
        }
    }

    private async Task ReloadAfterQuietAsync(CancellationTokenSource mine)
    {
        try
        {
            await Task.Delay(options.Value.TuneDebounce, mine.Token);
            await registration.ReloadAsync(_stopping.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a later change, or the plugin is stopping.
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HarnessException)
        {
            // The profile in force stays; the next change tries again.
            logger.LogError("Tuning: the changed profile was not registered: {Reason}", ex is HarnessException h
                ? $"{h.Error} {string.Join("; ", h.Problems)}"
                : ex.Message);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher?.Dispose();
        await _stopping.CancelAsync();
        Task last;
        lock (_gate)
            last = _last;
        try
        {
            await last.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _stopping.Dispose();
    }
}
