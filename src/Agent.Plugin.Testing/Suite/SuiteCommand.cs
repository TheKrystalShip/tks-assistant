namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>What a suite's command line asked for.</summary>
public sealed class SuiteArguments
{
    public const string Usage = """
        <suite> [--cases <path>] [--filter <text>] [--list] [--live] [--results <dir>] [--timeout <secs>]
          --cases <path>     a case file, or a directory of them (default: cases/ beside the binary)
          --filter <text>    run the cases whose id or group contains the text
          --list             list the cases and stop
          --live             run the live cases (against the deployed plugin, read-only) instead of the others
          --results <dir>    where a run is written (default: suite-results/ in the current directory)
          --timeout <secs>   the longest one turn may take (default: 300)
        """;

    public bool Help { get; private set; }
    public bool List { get; private set; }
    public bool Live { get; private set; }
    public string? Filter { get; private set; }
    public string Cases { get; private set; } = Path.Combine(AppContext.BaseDirectory, "cases");
    public string Results { get; private set; } = Path.Combine(Directory.GetCurrentDirectory(), "suite-results");
    public int TimeoutSeconds { get; private set; } = 300;

    /// <summary>The arguments of a suite's command line; an argument it does not know is an <see cref="ArgumentException"/> carrying the usage.</summary>
    public static SuiteArguments Parse(string[] args)
    {
        var parsed = new SuiteArguments();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h": parsed.Help = true; break;
                case "--list": parsed.List = true; break;
                case "--live": parsed.Live = true; break;
                case "--filter": parsed.Filter = args[++i]; break;
                case "--cases": parsed.Cases = args[++i]; break;
                case "--results": parsed.Results = args[++i]; break;
                case "--timeout": parsed.TimeoutSeconds = int.Parse(args[++i]); break;
                default: throw new ArgumentException($"unknown argument '{args[i]}'\n{Usage}");
            }
        }

        return parsed;
    }
}

/// <summary>
/// The command line of a plugin's suite. A plugin's suite program reads its own arguments, builds a
/// <see cref="SuiteSetup"/> and calls this; the rest (the cases, the run, the report, the exit code) is
/// the same for every plugin.
/// </summary>
public static class SuiteCommand
{
    /// <summary>
    /// Runs the cases the arguments select and writes the report. The exit code is 0 when every case that
    /// ran passed, 1 when one failed and 2 when no case matched.
    /// </summary>
    /// <param name="args">The suite's arguments (<see cref="SuiteArguments.Usage"/>).</param>
    /// <param name="label">What the run is called in its report.</param>
    /// <param name="setup">The plugin's setup; built from the arguments' timeout.</param>
    public static async Task<int> RunAsync(string[] args, string label, Func<SuiteArguments, SuiteSetup> setup)
    {
        var options = SuiteArguments.Parse(args);
        if (options.Help)
        {
            Console.WriteLine(SuiteArguments.Usage);
            return 0;
        }

        var cases = SuiteCases.Load(options.Cases, options.Filter).Where(c => c.Live == options.Live).ToList();
        if (options.List)
        {
            foreach (var c in cases)
                Console.WriteLine($"{c.Id,-34} {c.Group,-18} {c.Title}");
            return 0;
        }

        if (cases.Count == 0)
        {
            Console.Error.WriteLine("No case matches.");
            return 2;
        }

        var started = DateTimeOffset.UtcNow;
        var runId = started.ToString("yyyyMMdd-HHmmss");
        var output = Path.Combine(options.Results, (options.Live ? "live-" : "run-") + runId);
        var runner = new SuiteRunner(setup(options), runId);
        var outcomes = new List<CaseOutcome>();

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

        foreach (var c in cases)
        {
            if (cancel.IsCancellationRequested)
                break;
            outcomes.Add(await Announce(c, () => runner.RunAsync(c, cancel.Token)));
        }

        var report = SuiteReport.Write(output, label, outcomes, started);
        Console.WriteLine();
        Console.WriteLine(string.Join('\n', report.Split('\n').TakeWhile(line => !line.StartsWith("| Case", StringComparison.Ordinal))));
        Console.WriteLine($"Report: {Path.Combine(output, "report.md")}");
        return outcomes.Any(o => !o.Skipped && !o.Passed) ? 1 : 0;
    }

    private static async Task<CaseOutcome> Announce(SuiteCase spec, Func<Task<CaseOutcome>> run)
    {
        CaseOutcome outcome;
        try
        {
            outcome = await run();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = new CaseOutcome { Id = spec.Id, Group = spec.Group, Title = spec.Title, Failures = [$"the case could not run: {ex.Message}"] };
        }

        var result = outcome.Skipped
            ? "skipped"
            : outcome.Passed ? $"pass  {outcome.Seconds,6:0.0}s" : $"FAIL  {outcome.Seconds,6:0.0}s  {outcome.Failures.FirstOrDefault()}";
        Console.WriteLine($"{spec.Id,-34} {result}");
        return outcome;
    }
}
