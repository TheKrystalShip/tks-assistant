using System.Globalization;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;

using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Hosting;
using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite;

/// <summary>What the runner's command line asked for.</summary>
public sealed class SuiteArguments
{
    public const string Usage = """
        tks-assistant-suite --world <url> --cases <dir> --agent <id> [--filter <text>] [--family <f> --variant <v>]
                            [--out <dir>] [--timeout <seconds>] [--knowledge <file>] [--embedding <model>]
                            [--directory <name>=<path>]... [--tool <name>=on|off]...
          --world <url>        the product's world server
          --cases <dir>        the product's cases: a directory of case files, or one file
          --agent <id>         the agent's id, which its conversations are filed under
          --filter <text>      run only the cases whose id or group holds the text
          --family, --variant  the model profile the harness runs (default gemma4 12b)
          --out <dir>          where a run is written (default suite-results beside the cases directory)
          --timeout <seconds>  the longest one turn may take (default 300)
          --knowledge <path>   the agent's knowledge: a directory of Markdown documents (a folder under it names the subject
                               of the documents in it), or a KnowledgeList file ({"sections": [...]}) made into documents
                               as the move of confirmed sections makes them; written into the agent's folder before the first case
          --directory <name>=<path>  a directory added to the agent's knowledge under that name, as an operator adds one:
                               read where it is, at /knowledge/<name>/; repeated for each directory
          --embedding <model>  the embedding model the harness finds memory and knowledge by meaning with, on the router
                               TKS_SUITE_EMBEDDING_ENDPOINT names (default http://127.0.0.1:8084), with the runner's key
                               of the router's own, read from the file TKS_SUITE_EMBEDDING_KEY_FILE names (default
                               ~/.config/tks-assistant-suite/embedding-key)
          --tool <name>=on|off whether the harness offers the tool, as the host's default of an operator's switch
                               (Harness:Tools:Defaults); repeated for each tool, the last naming a tool holding. A case
                               expecting a tool that is off is not run: its verdict is "not offered"
        The model server is Llm__Endpoint (default http://127.0.0.1:8081); its key is read from the file
        TKS_SUITE_MODEL_KEY_FILE names (default ~/.config/tks-assistant-suite/model-key).
        """;

    public string World { get; private set; } = "";

    public string Cases { get; private set; } = "";

    public string Agent { get; private set; } = "";

    public string? Filter { get; private set; }

    public string Family { get; private set; } = "gemma4";

    public string Variant { get; private set; } = "12b";

    public string? Out { get; private set; }

    public int TimeoutSeconds { get; private set; } = 300;

    public string? Knowledge { get; private set; }

    public string? Embedding { get; private set; }

    /// <summary>The directories added to the agent's knowledge, by the name each is added under.</summary>
    public Dictionary<string, string> Directories { get; } = new(StringComparer.Ordinal);

    public bool Help { get; private set; }

    /// <summary>The tools the run switches, by name: whether each is offered.</summary>
    public Dictionary<string, bool> Tools { get; } = new(StringComparer.Ordinal);

    /// <summary>The arguments of the command line.</summary>
    /// <exception cref="ArgumentException">An argument is unknown, lacks its value, or a required one is missing.</exception>
    public static SuiteArguments Parse(IReadOnlyList<string> args)
    {
        var parsed = new SuiteArguments();
        for (var i = 0; i < args.Count; i++)
        {
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--help" or "-h": parsed.Help = true; break;
                case "--world": parsed.World = Value(); break;
                case "--cases": parsed.Cases = Value(); break;
                case "--agent": parsed.Agent = Value(); break;
                case "--filter": parsed.Filter = Value(); break;
                case "--family": parsed.Family = Value(); break;
                case "--variant": parsed.Variant = Value(); break;
                case "--out": parsed.Out = Value(); break;
                case "--knowledge": parsed.Knowledge = Value(); break;
                case "--embedding": parsed.Embedding = Value(); break;
                case "--directory":
                    var (name, path) = NamedPath(Value());
                    parsed.Directories[name] = path;
                    break;
                case "--tool":
                    var (tool, on) = ToolSwitch(Value());
                    parsed.Tools[tool] = on;
                    break;
                case "--timeout":
                    parsed.TimeoutSeconds = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                        ? seconds
                        : throw new ArgumentException("--timeout takes a whole number of seconds");
                    break;
                default: throw new ArgumentException($"unknown argument '{args[i]}'");
            }
        }

        if (parsed.Help)
            return parsed;
        if (parsed.World.Length == 0 || parsed.Cases.Length == 0 || parsed.Agent.Length == 0)
            throw new ArgumentException("--world, --cases and --agent are required");
        if (!Uri.TryCreate(parsed.World, UriKind.Absolute, out _))
            throw new ArgumentException($"--world '{parsed.World}' is not an address");
        return parsed;
    }

    private static (string Name, string Path) NamedPath(string value)
    {
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        return equals > 0 && equals < value.Length - 1
            ? (value[..equals], Path.GetFullPath(value[(equals + 1)..]))
            : throw new ArgumentException($"--directory '{value}' is not <name>=<path>");
    }

    private static (string Tool, bool On) ToolSwitch(string value)
    {
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        var tool = equals > 0 ? value[..equals] : "";
        return (tool, equals > 0 ? value[(equals + 1)..] : "") switch
        {
            ({ Length: > 0 }, "on") => (tool, true),
            ({ Length: > 0 }, "off") => (tool, false),
            _ => throw new ArgumentException($"--tool '{value}' is not <name>=on or <name>=off"),
        };
    }
}

/// <summary>The runner's command: loads the cases, runs them, writes the report and answers the exit code.</summary>
public static class SuiteCommand
{
    /// <summary>The model key's file unless <c>TKS_SUITE_MODEL_KEY_FILE</c> names another.</summary>
    public static string DefaultKeyFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "tks-assistant-suite", "model-key");

    /// <summary>The embedding router's key's file unless <c>TKS_SUITE_EMBEDDING_KEY_FILE</c> names another.</summary>
    public static string DefaultEmbeddingKeyFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "tks-assistant-suite", "embedding-key");

    /// <summary>0 when every case passed, 1 when one failed, 2 when the run could not start.</summary>
    /// <summary>
    /// The documents <paramref name="path"/> holds: every Markdown file of a directory, a folder below it naming the subject of
    /// the documents in it, or the documents a KnowledgeList file's sections are written as.
    /// </summary>
    internal static async Task<IReadOnlyList<KnowledgeDocumentFile>> ReadKnowledgeAsync(string path)
    {
        if (!Directory.Exists(path))
        {
            await using var read = File.OpenRead(path);
            var list = await JsonSerializer.DeserializeAsync(read, AgentContractsJsonContext.Default.KnowledgeList)
                ?? throw new JsonException("the file holds no knowledge list");
            return KnowledgeDocuments.Of(list.Sections.Where(s => !s.Draft));
        }

        var documents = new List<KnowledgeDocumentFile>();
        foreach (var file in Directory.EnumerateFiles(path, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            var parts = relative.Split('/');
            var subject = parts.Length > 1 ? parts[0] : "";
            documents.Add(new KnowledgeDocumentFile(
                parts.Length > 1 ? KnowledgeDocuments.FileName(parts[0]) : "", Path.GetFileNameWithoutExtension(file),
                await File.ReadAllTextAsync(file), subject, "", null, []));
        }

        return documents;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        SuiteArguments options;
        try
        {
            options = SuiteArguments.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"{ex.Message}\n\n{SuiteArguments.Usage}");
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(SuiteArguments.Usage);
            return 0;
        }

        List<SuiteCase> cases;
        try
        {
            cases = SuiteCases.Load(options.Cases, options.Filter);
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        if (cases.Count == 0)
        {
            Console.Error.WriteLine("No case matches.");
            return 2;
        }

        var keyFile = Environment.GetEnvironmentVariable("TKS_SUITE_MODEL_KEY_FILE") is { Length: > 0 } named ? named : DefaultKeyFile;
        string key;
        try
        {
            key = (await File.ReadAllTextAsync(keyFile)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"The model server's key could not be read from {keyFile}: {ex.Message}");
            return 2;
        }

        if (key.Length == 0)
        {
            Console.Error.WriteLine($"{keyFile} holds no key.");
            return 2;
        }

        string? embeddingKey = null;
        if (options.Embedding is { Length: > 0 })
        {
            var embeddingKeyFile = Environment.GetEnvironmentVariable("TKS_SUITE_EMBEDDING_KEY_FILE") is { Length: > 0 } file ? file : DefaultEmbeddingKeyFile;
            try
            {
                embeddingKey = (await File.ReadAllTextAsync(embeddingKeyFile)).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"The embedding router's key could not be read from {embeddingKeyFile}: {ex.Message}");
                return 2;
            }

            if (embeddingKey.Length == 0)
            {
                Console.Error.WriteLine($"{embeddingKeyFile} holds no key.");
                return 2;
            }
        }

        var casesDirectory = Directory.Exists(options.Cases) ? Path.GetFullPath(options.Cases) : Path.GetDirectoryName(Path.GetFullPath(options.Cases))!;
        var suiteDirectory = Path.GetDirectoryName(casesDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? casesDirectory;
        var worldUrl = new Uri(options.World.TrimEnd('/') + "/");
        var setup = new RunSetup(
            options.Agent, worldUrl,
            Environment.GetEnvironmentVariable("Llm__Endpoint") is { Length: > 0 } endpoint ? endpoint : "http://127.0.0.1:8081",
            key, options.Family, options.Variant, Path.Combine(suiteDirectory, "web-search"), TimeSpan.FromSeconds(options.TimeoutSeconds))
        {
            Tools = options.Tools,
            Directories = options.Directories,
            Embedding = options.Embedding is { Length: > 0 } model
                ? new EmbeddingSetup(
                    Environment.GetEnvironmentVariable("TKS_SUITE_EMBEDDING_ENDPOINT") is { Length: > 0 } at ? at : "http://127.0.0.1:8084",
                    model, embeddingKey!)
                : null,
        };
        if (options.Knowledge is { Length: > 0 } knowledgePath)
        {
            try
            {
                setup = setup with { Knowledge = await ReadKnowledgeAsync(knowledgePath) };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.Error.WriteLine($"The knowledge could not be read from {knowledgePath}: {ex.Message}");
                return 2;
            }
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        using var http = new HttpClient { BaseAddress = worldUrl, Timeout = TimeSpan.FromMinutes(2) };
        var world = new WorldClient(http);
        if (!await world.ReadyAsync(cancel.Token))
        {
            Console.Error.WriteLine($"The world server at {worldUrl} does not answer that it is ready.");
            return 2;
        }

        var started = DateTimeOffset.UtcNow;
        var runId = started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var output = Path.Combine(options.Out ?? Path.Combine(suiteDirectory, "suite-results"), "run-" + runId);
        var outcomes = new List<CaseOutcome>();

        string? profile;
        await using (var headers = await FakeHeaderSource.StartAsync(world, cancel.Token))
        await using (var run = new SuiteRun(setup, world, headers, runId))
        {
            foreach (var spec in cases)
            {
                if (cancel.IsCancellationRequested)
                    break;

                CaseOutcome outcome;
                try
                {
                    outcome = await run.RunAsync(spec, cancel.Token);
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException)
                {
                    outcome = new CaseOutcome { Id = spec.Id, Group = spec.Group, Title = spec.Title, Failures = [$"the case could not run: {ex.Message}"] };
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    break;
                }

                outcomes.Add(outcome);
                Console.WriteLine(outcome.NotOffered.Count > 0
                    ? $"{spec.Id,-40} not offered: {string.Join(", ", outcome.NotOffered)}"
                    : outcome.Passed
                        ? $"{spec.Id,-40} pass  {outcome.Seconds,6:0.0}s"
                        : $"{spec.Id,-40} FAIL  {outcome.Seconds,6:0.0}s  {outcome.Failures[0]}");
            }

            profile = run.ProfileName;
        }

        var report = SuiteReport.Write(output, options.Agent, profile ?? $"{options.Family} {options.Variant}", outcomes, started, options.Tools);
        Console.WriteLine();
        Console.WriteLine(string.Join('\n', report.Split('\n').TakeWhile(line => !line.StartsWith("| Case", StringComparison.Ordinal))).TrimEnd());
        Console.WriteLine($"Report: {Path.Combine(output, "report.md")}");
        return outcomes.Count == cases.Count && outcomes.All(o => o.Passed) ? 0 : 1;
    }
}

/// <summary>The runner's entry point.</summary>
public static class Program
{
    public static Task<int> Main(string[] args) => SuiteCommand.RunAsync(args);
}
