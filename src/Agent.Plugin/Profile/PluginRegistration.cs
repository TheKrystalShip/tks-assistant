using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The plugin's profile and the hash the harness holds it under. A turn names the hash; a harness that
/// restarted no longer holds it and answers <c>profile-unknown</c>, which <see cref="WithProfileAsync{T}"/>
/// heals by registering again and trying once more; <see cref="PluginRegistrationService"/> notices the loss without waiting for a turn.
/// </summary>
public sealed class PluginRegistration
{
    private readonly HarnessClient _harness;
    private readonly ILogger<PluginRegistration> _logger;
    private readonly IReadOnlyList<IPluginTool> _tools;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AssistantPluginOptions _settings;
    private volatile string? _hash;
    private volatile PluginProfile _profile;

    public PluginRegistration(
        IOptions<AssistantPluginOptions> options, IEnumerable<IPluginTool> tools, HarnessClient harness,
        ILogger<PluginRegistration> logger, ProfileDeclarations declarations)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.PluginId))
            throw new InvalidOperationException("The plugin has no id; set AssistantPluginOptions.PluginId.");

        _settings = settings;
        _harness = harness;
        _logger = logger;
        _tools = [.. tools];
        _profile = settings.Profile is { } given
            ? given with { Id = settings.PluginId }
            : Compose(settings, declarations);
    }

    /// <summary>The profile this plugin registers.</summary>
    public PluginProfile Profile => _profile;

    /// <summary>
    /// The profile of a plugin: the prompt and the skills read from a directory, the tools, guards and
    /// speech declared in code. A plugin declares each in one place: a file beside code that declares the
    /// same part is a defect, and is refused rather than merged.
    /// </summary>
    private static PluginProfile Compose(AssistantPluginOptions settings, ProfileDeclarations declarations)
    {
        var directory = settings.TuneFrom.Length > 0 ? settings.TuneFrom : settings.Directory;
        var declared = declarations.Tools.Count > 0 || declarations.Guards is not null || declarations.Speech is not null;

        // A plugin that declares its whole profile in code may have no directory at all.
        var profile = directory.Length == 0 && declared
            ? new PluginProfile { Version = settings.Version }
            : PluginProfileLoader.Load(directory, settings.PluginId, settings.Version);

        // Tools declared in code and tools in tools.json make one catalog, so a plugin can move its tools
        // into code a few at a time; a name in both is a defect.
        if (declarations.Tools.Count > 0)
        {
            var clash = declarations.Tools.Select(t => t.Name).Intersect(profile.Tools.Select(t => t.Name), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (clash.Count > 0)
                throw new InvalidOperationException(
                    $"The tool(s) {string.Join(", ", clash)} are declared in code and also in {PluginProfileLoader.ToolsFile}; delete the entries from the file.");

            profile.Tools = [.. declarations.Tools, .. profile.Tools];
        }

        if (declarations.Guards is { } guards)
        {
            RequireNoFile(directory, PluginProfileLoader.GuardsFile, "guards");
            profile.Guards = guards;
        }

        if (declarations.Speech is { } speech)
        {
            RequireNoFile(directory, PluginProfileLoader.SpeechFile, "speech");
            profile.Speech = speech;
        }

        return profile with { Id = settings.PluginId };
    }

    private static void RequireNoFile(string directory, string file, string part)
    {
        if (directory.Length > 0 && File.Exists(Path.Combine(directory, file)))
            throw new InvalidOperationException(
                $"The {part} of the plugin are declared in code and also in {Path.Combine(directory, file)}; delete the file.");
    }

    /// <summary>
    /// Reads <c>prompt.md</c> and the skills again from <see cref="AssistantPluginOptions.TuneFrom"/>,
    /// keeps the tools, guards and speech the plugin was built with, and registers the result. A profile
    /// that cannot be read or that the harness refuses leaves the one in force as it was.
    /// </summary>
    /// <exception cref="InvalidDataException">A file under the directory is not what its name says it is.</exception>
    /// <exception cref="HarnessException">The harness refused the profile or could not be reached.</exception>
    internal async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        var read = PluginProfileLoader.Load(_settings.TuneFrom, _settings.PluginId, _settings.Version);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = _profile;
            var next = current with { PromptAppendix = read.PromptAppendix, Skills = read.Skills };
            var hash = await _harness.RegisterProfileAsync(next, cancellationToken);
            _profile = next;
            _hash = hash;
            _logger.LogInformation("Tuning: registered the profile of {Plugin} as {Hash}", next.Id, hash);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The hash the harness holds the profile under, or null before the first registration.</summary>
    public string? Hash => _hash;

    /// <summary>
    /// Fails when the catalog and the tools the plugin can run disagree. A tool in the catalog with no
    /// handler is offered to the model and fails the turn it is called on; a handler no catalog entry
    /// names is a tool the model is never offered.
    /// </summary>
    /// <exception cref="InvalidOperationException">Names every tool that disagrees.</exception>
    public void RequireAgreement()
    {
        var duplicates = _tools.GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
            throw new InvalidOperationException(
                $"Tool handler(s) registered more than once: {string.Join(", ", duplicates.Order(StringComparer.Ordinal))}.");

        var declared = Profile.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var handled = _tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var unhandled = declared.Except(handled).Order(StringComparer.Ordinal).ToList();
        var undeclared = handled.Except(declared).Order(StringComparer.Ordinal).ToList();
        if (unhandled.Count == 0 && undeclared.Count == 0)
            return;

        var problems = new List<string>();
        if (unhandled.Count > 0)
            problems.Add($"the catalog lists tool(s) with no handler: {string.Join(", ", unhandled)}");
        if (undeclared.Count > 0)
            problems.Add($"handler(s) the catalog does not list: {string.Join(", ", undeclared)}");
        throw new InvalidOperationException($"The tools of plugin '{Profile.Id}' disagree with its catalog: {string.Join("; ", problems)}.");
    }

    /// <summary>The hash to open turns with, registering the profile first when it has not been.</summary>
    public async Task<string> HashAsync(CancellationToken cancellationToken = default) =>
        _hash ?? await RegisterAsync(null, cancellationToken);

    /// <summary>
    /// Registers the profile again, unless another caller already replaced <paramref name="stale"/>.
    /// Registering a profile the harness already holds changes nothing there.
    /// </summary>
    public async Task<string> RegisterAsync(string? stale, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_hash is { } current && current != stale)
                return current;

            var hash = await _harness.RegisterProfileAsync(Profile, cancellationToken);
            _hash = hash;
            _logger.LogInformation("Registered the profile of {Plugin} as {Hash}", Profile.Id, hash);
            return hash;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Registers the profile when the harness does not list it under this plugin's hash: before the first
    /// registration, or after the harness lost it. A harness that cannot be reached is a
    /// <see cref="HarnessException"/>.
    /// </summary>
    public async Task EnsureHeldAsync(CancellationToken cancellationToken = default)
    {
        if (_hash is not { } hash)
        {
            await RegisterAsync(null, cancellationToken);
            return;
        }

        var status = await _harness.StatusAsync(cancellationToken);
        if (status.Profiles.Any(p => p.Plugin == Profile.Id && p.Hash == hash))
            return;

        _logger.LogInformation("The harness does not hold the profile of {Plugin}; registering it again", Profile.Id);
        await RegisterAsync(hash, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the profile's hash. When the harness answers
    /// <c>profile-unknown</c> the profile is registered again and the action runs once more with the new
    /// hash; a second refusal is the caller's.
    /// </summary>
    public async Task<T> WithProfileAsync<T>(Func<string, Task<T>> action, CancellationToken cancellationToken = default)
    {
        var hash = await HashAsync(cancellationToken);
        try
        {
            return await action(hash);
        }
        catch (HarnessException ex) when (ex.IsProfileUnknown)
        {
            _logger.LogInformation("The harness does not hold the profile of {Plugin}; registering it again", Profile.Id);
            return await action(await RegisterAsync(hash, cancellationToken));
        }
    }
}

/// <summary>
/// Checks the tools at startup and keeps the profile registered for as long as the plugin runs: it
/// registers it, then asks the harness on an interval whether it still holds it, and registers it
/// again when it does not. The wait between attempts grows while the harness is unreachable. The plugin
/// starts either way: a turn opened before the registration succeeded registers it first.
/// </summary>
internal sealed class PluginRegistrationService(
    PluginRegistration registration, IOptions<AssistantPluginOptions> options, ILogger<PluginRegistrationService> logger)
    : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        registration.RequireAgreement();

        // One attempt before the host reports itself started. A harness that is reachable and refuses the
        // profile is refusing a defect of this build, which no retry repairs, so the host does not start
        // and the operator reads the harness's reasons in the failure. A harness that cannot be reached,
        // or is slow, is retried in the background.
        using var first = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        first.CancelAfter(options.Value.RegistrationStartupWait);
        try
        {
            await registration.HashAsync(first.Token);
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.ProfileInvalid)
        {
            throw new InvalidOperationException(
                $"The harness refused the profile of plugin '{registration.Profile.Id}': {string.Join("; ", ex.Problems)}.", ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (HarnessException ex)
        {
            logger.LogWarning(
                "Registering the profile of {Plugin} failed ({Error}); trying again in the background",
                registration.Profile.Id, ex.Error);
        }

        _loop = Task.Run(RunAsync, CancellationToken.None);
    }

    private async Task RunAsync()
    {
        var settings = options.Value;
        var retry = settings.RegistrationRetryInitial;
        var down = false;
        while (!_stopping.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await registration.EnsureHeldAsync(_stopping.Token);
                if (down)
                    logger.LogInformation("The harness is reachable again and holds the profile of {Plugin}", registration.Profile.Id);

                down = false;
                retry = settings.RegistrationRetryInitial;
                wait = settings.RegistrationWatchInterval;
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (HarnessException ex) when (ex.Error == HarnessErrors.ProfileInvalid)
            {
                // A harness that came up after the plugin and refuses its profile: the plugin is running
                // without an assistant, which the operator needs to read.
                logger.LogCritical(
                    "The harness refused the profile of {Plugin}: {Problems}. The assistant is unavailable until the profile is fixed",
                    registration.Profile.Id, string.Join("; ", ex.Problems));
                return;
            }
            catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
            {
                if (!down)
                    logger.LogWarning(
                        "The harness cannot be reached or refused the profile of {Plugin} ({Reason}); trying again every {Wait} at most",
                        registration.Profile.Id, ex is HarnessException h ? h.Error : "timeout", settings.RegistrationRetryMax);

                down = true;
                wait = retry;
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, settings.RegistrationRetryMax.Ticks));
            }

            try
            {
                await Task.Delay(wait, _stopping.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _loop.WaitAsync(cancellationToken);
    }
}
