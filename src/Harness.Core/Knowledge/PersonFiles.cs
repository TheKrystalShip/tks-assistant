using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// The folders a person gave the assistant on the computer the harness runs on (<see cref="HarnessOptions.PersonFiles"/>): what the index holds of
/// them, and the run that gives their passages their vectors. A few passages get theirs by themselves (<see cref="KnowledgeRunner"/>); more
/// wait for the person, since the model that makes them takes the card while it does.
/// </summary>
public sealed class PersonFiles : IDisposable
{
    /// <summary>The most files named that could not be read.</summary>
    private const int MostUnread = 200;

    private readonly EmbeddingEngine _engine;
    private readonly AgentKnowledge _knowledge;
    private readonly KnowledgeRunner _runner;
    private readonly TimeProvider _clock;
    private readonly ILogger<PersonFiles> _logger;
    private readonly Lock _gate = new();
    private Run? _run;

    internal PersonFiles(EmbeddingEngine engine, AgentKnowledge knowledge, KnowledgeRunner runner, TimeProvider clock, ILogger<PersonFiles> logger)
    {
        _engine = engine;
        _knowledge = knowledge;
        _runner = runner;
        _clock = clock;
        _logger = logger;
    }

    // One run: how many passages waited as it began, and how it ended. A person starts one, stops it, and starts the next.
    private sealed class Run(int of, long began)
    {
        public readonly CancellationTokenSource Ending = new();
        public readonly int Of = of;
        public readonly long Began = began;
        public Task Work = Task.CompletedTask;
        public TimeSpan? Took;
        public int Left;
        public string? Problem;
    }

    /// <summary>What the index holds of the agent's folders, and how the run stands.</summary>
    public async Task<KnowledgeFiles> StandingAsync(string agent, CancellationToken cancellationToken)
    {
        await _knowledge.FolderAsync(agent, cancellationToken);
        var folders = _engine.ListCollections(agent).Where(c => c.Spec.Name != KnowledgeSourceKinds.FolderId).ToList();
        var waiting = _engine.WaitingForVector;
        Run? run;
        lock (_gate)
            run = _run;
        return new KnowledgeFiles
        {
            Folders =
            [
                .. folders.OrderBy(f => f.Spec.Root, StringComparer.OrdinalIgnoreCase).Select(f =>
                {
                    var progress = _engine.Progress(agent, f.Spec.Name);
                    return new KnowledgeFilesFolder
                    {
                        Source = f.Spec.Name,
                        Path = PathForm.Shown(f.Spec.Root),
                        Files = f.Files,
                        CloudOnly = progress?.CloudOnly ?? 0,
                        Missing = !Directory.Exists(f.Spec.Root),
                        New = f.LastReconciled is null,
                        Looked = progress?.Running == true ? progress.Done : null,
                        ToLook = progress?.Running == true ? progress.Total : null,
                    };
                }),
            ],
            Files = folders.Sum(f => f.Files),
            WithText = folders.Sum(f => f.TextFiles),
            Waiting = folders.Sum(f => f.TextFilesWaiting),
            WaitingPassages = waiting,
            Passages = folders.Sum(f => f.Passages),
            Unread = [.. _engine.ListUnread(agent, MostUnread).Select(u => new KnowledgeFilesUnread { Path = PathForm.Shown(u.Path), Why = u.Why })],
            Index = run is null
                ? null
                : new KnowledgeIndexRun
                {
                    Running = run.Took is null,
                    Of = run.Of,
                    Done = Math.Max(0, run.Of - (run.Took is null ? waiting : run.Left)),
                    Seconds = (run.Took ?? _clock.GetElapsedTime(run.Began)).TotalSeconds,
                    Problem = run.Problem,
                },
        };
    }

    /// <summary>
    /// How near in meaning a passage has to come to a message to stand beside it, from now on.
    /// Each model has a measure of its own, so it is the person's to say; <see cref="HarnessOptions.KnowledgeMatchFloor"/> is what holds at the start.
    /// </summary>
    public void Match(double floor)
    {
        var options = _engine.Options;
        _engine.Options = options with
        {
            KindFloors = new Dictionary<string, double>(options.KindFloors ?? new Dictionary<string, double>()) { [ItemKinds.KnowledgePassage] = Math.Clamp(floor, 0, 1) },
        };
    }

    /// <summary>Begins the run, unless one is at it.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_run is { Took: null })
                return;
            var run = new Run(_engine.WaitingForVector, _clock.GetTimestamp());
            run.Work = Task.Run(() => WorkAsync(run));
            _run = run;
        }
    }

    /// <summary>Ends the run and waits for its end; what it has done stays.</summary>
    public async Task StopAsync()
    {
        Run? run;
        lock (_gate)
            run = _run;
        if (run is null)
            return;
        await run.Ending.CancelAsync();
        await run.Work;
    }

    private async Task WorkAsync(Run run)
    {
        try
        {
            run.Problem = await _runner.IndexAsync(run.Ending.Token);
        }
        catch (OperationCanceledException) when (run.Ending.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing the person's files ended");
            run.Problem = KnowledgeIndexProblems.Failed;
        }

        run.Left = _engine.WaitingForVector;
        run.Took = _clock.GetElapsedTime(run.Began);
        _logger.LogInformation("Indexed {Done} of {Of} passages in {Seconds:0} s{Problem}", run.Of - run.Left, run.Of, run.Took.Value.TotalSeconds, run.Problem is null ? "" : ": " + run.Problem);
    }

    /// <summary>Ends the run without waiting for it.</summary>
    public void Dispose()
    {
        lock (_gate)
            _run?.Ending.Cancel();
    }
}
