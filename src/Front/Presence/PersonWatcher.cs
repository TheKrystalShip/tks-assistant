using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Push;

namespace TheKrystalShip.Assistant.Front.Presence;

/// <summary>A person the front follows at the harness, under one agent.</summary>
internal sealed class WatchEntry
{
    public string Agent { get; set; } = "";

    public string Subject { get; set; } = "";

    /// <summary>When the front last signed the person in.</summary>
    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>The people the front follows, as the file in its data directory holds them.</summary>
internal sealed class WatchFile
{
    public List<WatchEntry> People { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WatchFile))]
internal sealed partial class WatchJsonContext : JsonSerializerContext;

/// <summary>The file the followed people are kept in; blank data directory keeps none.</summary>
internal sealed class WatchStore(IOptions<FrontOptions> options, ILogger<WatchStore> logger)
{
    private string? Path => string.IsNullOrWhiteSpace(options.Value.DataDirectory)
        ? null
        : System.IO.Path.Combine(options.Value.DataDirectory, "watch.json");

    public IReadOnlyList<WatchEntry> Load()
    {
        if (Path is not { } path || !File.Exists(path))
            return [];

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), WatchJsonContext.Default.WatchFile)?.People ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning("The file of followed people could not be read: {Reason}", ex.Message);
            return [];
        }
    }

    public void Save(IEnumerable<WatchEntry> people)
    {
        if (Path is not { } path)
            return;

        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new WatchFile { People = [.. people] }, WatchJsonContext.Default.WatchFile));
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException ex)
        {
            logger.LogWarning("The file of followed people could not be written: {Reason}", ex.Message);
        }
    }
}

/// <summary>
/// Follows each signed-in person at the harness, per agent, for as long as the front has seen them within
/// <see cref="FrontOptions.WatchRetention"/>. What the harness says it owes them reaches <see cref="Away"/>, which decides
/// whether the person has left. The people followed are kept across restarts.
/// </summary>
internal sealed class PersonWatcher(
    HarnessClient harness,
    Away away,
    WatchStore store,
    IOptions<FrontOptions> options,
    TimeProvider clock,
    ILogger<PersonWatcher> logger) : BackgroundService
{
    // A connection that ended is opened again after a moment, since a harness that restarts is back within a second or two; each attempt
    // that fails doubles the wait.
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(string Agent, string Subject), Watch> _watches = new();
    private readonly Lock _gate = new();
    private CancellationToken _running;
    private bool _started;

    /// <summary>The people followed now.</summary>
    public IReadOnlyList<(string Agent, string Subject)> Followed => [.. _watches.Keys];

    /// <summary>The front signed the person in: they are followed, from now on if they were not.</summary>
    public void Seen(string agent, string subject)
    {
        var watch = _watches.GetOrAdd((agent, subject), key => new Watch(new WatchEntry { Agent = key.Agent, Subject = key.Subject }));
        var isNew = watch.Entry.SeenAt == default;
        watch.Entry.SeenAt = clock.GetUtcNow();
        if (isNew)
            lock (_gate)
            {
                Persist();
                Start(watch);
            }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lock (_gate)
        {
            _running = stoppingToken;
            _started = true;
            foreach (var entry in store.Load())
                _watches.TryAdd((entry.Agent, entry.Subject), new Watch(entry));
            foreach (var watch in _watches.Values)
                Start(watch);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                Expire();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
                Persist();
        }
    }

    /// <summary>Stops following a person under an agent, whose things there are gone, until they are seen again.</summary>
    public void Forget(string agent, string subject)
    {
        lock (_gate)
        {
            if (_watches.TryGetValue((agent, subject), out var watch))
                Drop((agent, subject), watch);
            Persist();
        }
    }

    /// <summary>Stops following people not seen within the retention window.</summary>
    internal void Expire()
    {
        var cutoff = clock.GetUtcNow() - options.Value.WatchRetention;
        lock (_gate)
        {
            foreach (var (key, watch) in _watches.Where(w => w.Value.Entry.SeenAt < cutoff).ToList())
                Drop(key, watch);
            Persist();
        }
    }

    private void Start(Watch watch)
    {
        if (!_started || watch.Task is not null)
            return;

        watch.Task = Task.Run(() => FollowAsync(watch, _running), CancellationToken.None);
    }

    private void Drop((string Agent, string Subject) key, Watch watch)
    {
        _watches.TryRemove(key, out _);
        watch.Stop.Cancel();
    }

    private void Persist() => store.Save(_watches.Values.Select(w => w.Entry));

    private async Task FollowAsync(Watch watch, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, watch.Stop.Token);
        var ct = linked.Token;
        var (agent, subject) = (watch.Entry.Agent, watch.Entry.Subject);
        var delay = FirstBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await harness.FollowPersonAsync(
                    agent, subject,
                    () =>
                    {
                        delay = FirstBackoff;
                        // Whatever the harness owes the person is told, however long the front was not following them.
                        return away.FollowingAsync(agent, subject, ct);
                    },
                    happened => away.HandleAsync(agent, subject, happened, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HarnessException or IOException or WebSocketException)
            {
                logger.LogDebug("The connection that follows {Subject} under {Agent} broke: {Reason}", subject, agent, ex.Message);
                if (await GoneAsync(agent, ct))
                {
                    // The next time the person signs in they are followed again.
                    logger.LogInformation("Stopped following {Subject}: the harness serves no agent {Agent}", subject, agent);
                    lock (_gate)
                    {
                        Drop((agent, subject), watch);
                        Persist();
                    }

                    return;
                }
            }

            try
            {
                await Task.Delay(delay, clock, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay * 2 > MaxBackoff ? MaxBackoff : delay * 2;
        }
    }

    // Whether the harness is there and serves no such agent.
    private async Task<bool> GoneAsync(string agent, CancellationToken cancellationToken)
    {
        try
        {
            return (await harness.AgentsAsync(cancellationToken)).Agents.All(a => a.Id != agent);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class Watch(WatchEntry entry)
    {
        public WatchEntry Entry { get; } = entry;

        public CancellationTokenSource Stop { get; } = new();

        public Task? Task { get; set; }
    }
}
