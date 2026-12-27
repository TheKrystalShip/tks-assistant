using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Native;

/// <summary>
/// The harness's C interface (<c>docs/native-interface.md</c>): the host gives its engine, opens the harness,
/// and makes every call of <see cref="LocalHarness"/> through <c>tks_harness_call</c> with a method name and a
/// JSON request, answered with a JSON reply. Strings are UTF-8 and NUL-terminated; what the harness returns,
/// the host frees with <c>tks_harness_free</c>.
/// </summary>
public static unsafe class NativeApi
{
    private static EngineFunctions? _engine;
    private static ServiceProvider? _services;
    private static LocalHarness? _harness;

    /// <summary>Gives the host's engine. Called once, before <c>tks_harness_open</c>.</summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_set_engine")]
    public static void SetEngine(EngineFunctions* functions) => _engine = *functions;

    private static EmbedderFunctions? _embedder;

    /// <summary>
    /// Gives the host's embedder. Optional, and called before <c>tks_harness_open</c>: a harness opened without one finds the
    /// memory by its words alone.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_set_embedder")]
    public static void SetEmbedder(EmbedderFunctions* functions) => _embedder = *functions;

    private static ReaderFunctions? _reader;

    /// <summary>
    /// Gives the host's image reader of its own. Optional, and called before <c>tks_harness_open</c>: a harness given none
    /// has the language model read pictures, when it reads them.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_set_reader")]
    public static void SetReader(ReaderFunctions* functions) => _reader = *functions;

    private static DirectoryFunctions? _directories;

    /// <summary>
    /// Gives the host's directories: the app lists, states and reads the files of a directory it adds to an agent's
    /// knowledge, which the process cannot reach by path. Optional, and called before <c>tks_harness_open</c>: a harness
    /// given none reads directories from the filesystem.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_set_directories")]
    public static void SetDirectories(DirectoryFunctions* functions) => _directories = *functions;

    private static FilesFunctions? _files;

    /// <summary>
    /// Gives the host's files. Optional, and called before <c>tks_harness_open</c>: the harness makes the agent's storage
    /// calls outside any turn (reading a picture's bytes), and the host answers them here as it answers the same calls
    /// during a turn. A harness given none cannot reach the files of a mount an app serves outside a turn.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_set_files")]
    public static void SetFiles(FilesFunctions* functions) => _files = *functions;

    /// <summary>
    /// Opens the harness with a <see cref="NativeOpen"/>, or opens it again with new settings, replacing the one
    /// open. Returns null, or an error to free.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_open")]
    public static byte* Open(byte* openJson)
    {
        try
        {
            if (_engine is not { } engine)
                return Utf8("tks_harness_set_engine was not called before tks_harness_open.");
            var open = JsonSerializer.Deserialize(Text(openJson), NativeJsonContext.Default.NativeOpen)!;
            // sqlite-vec, linked into this library on Android, before the first connection opens; elsewhere the index
            // loads it from its file.
            if (!TheKrystalShip.Embedding.SqliteVec.RegisterLinked())
                Log.Write(Log.Info, "sqlite-vec is not linked into this library; the index loads it from its file.");
            // Opening again replaces the harness with one built from the new settings: the host does it
            // between turns, when a setting the harness reads only as it opens has changed.
            var previous = _services;
            _harness = null;
            NativeCalls.CloseReaders();
            previous?.Dispose();
            _services = NativeCalls.Build(open, engine, _embedder, _reader, _files, _directories);
            _harness = _services.GetRequiredService<LocalHarness>();
            NativeMonitors.Open(_services.GetRequiredService<TheKrystalShip.Harness.Monitors.MonitorBook>(), _harness);
            NativeCalls.ToolSwitches = _services.GetRequiredService<Profiles.ToolSwitchBook>();
            NativeCalls.Hooks = _services.GetRequiredService<Harness.Hooks.HookBook>();
            NativeCalls.Voice = _services.GetRequiredService<Voice.VoiceDesk>();
            NativeCalls.Voice.Listen();
            return null;
        }
        catch (Exception e)
        {
            Log.Write(Log.Error, e.ToString());
            return Utf8(e.Message);
        }
    }

    /// <summary>One call of the harness: <paramref name="method"/> with its JSON request; answers its JSON reply.</summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_call")]
    public static byte* Call(byte* method, byte* requestJson)
    {
        var name = Text(method);
        try
        {
            if (_harness is not { } harness)
                return Utf8(NativeCalls.Refused("not-open", "The harness is not open."));
            return Utf8(NativeCalls.Dispatch(harness, name, Text(requestJson)).GetAwaiter().GetResult());
        }
        catch (Exception e)
        {
            Log.Write(Log.Error, $"{name}: {e}");
            return Utf8(NativeCalls.Refused("native-failed", e.Message));
        }
    }

    /// <summary>A chunk of an engine answer, which the host gives while its send runs.</summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_engine_chunk")]
    public static void EngineChunk(long send, byte* chunkJson) => NativeEngine.Deliver(send, Text(chunkJson));

    /// <summary>Frees what the harness returned.</summary>
    [UnmanagedCallersOnly(EntryPoint = "tks_harness_free")]
    public static void Free(byte* value) => NativeMemory.Free(value);

    private static string Text(byte* value) => Marshal.PtrToStringUTF8((nint)value) ?? string.Empty;

    private static byte* Utf8(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(native, bytes.Length));
        return native;
    }
}

/// <summary>What the C interface's calls do: build the harness, and answer each method.</summary>
/// <summary>
/// The monitors the app drives: a round fires the clocks and ends that are due, and the polls it hands out wait here until
/// the app reads them with <c>work</c>, calls each read tool and answers with <c>monitors.answer</c>.
/// </summary>
internal sealed class NativeMonitors
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LocalHarness, NativeMonitors> Opened = [];

    private readonly List<TheKrystalShip.Harness.Monitors.MonitorPoll> _due = [];

    private NativeMonitors(TheKrystalShip.Harness.Monitors.MonitorBook book) => Book = book;

    public TheKrystalShip.Harness.Monitors.MonitorBook Book { get; }

    /// <summary>The monitors of <paramref name="harness"/>; null while the app drives none.</summary>
    public static NativeMonitors? Of(LocalHarness harness) => Opened.TryGetValue(harness, out var monitors) ? monitors : null;

    public static void Open(TheKrystalShip.Harness.Monitors.MonitorBook book, LocalHarness harness)
    {
        Opened.AddOrUpdate(harness, new NativeMonitors(book));
        harness.Drive(book);
    }

    /// <summary>One round as of <paramref name="now"/>; answers when the next thing falls due, or now while polls wait.</summary>
    public async Task<DateTimeOffset?> RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var round = await Book.RoundAsync(now, cancellationToken);
        lock (_due)
        {
            _due.AddRange(round.Polls);
            return _due.Count > 0 ? now : round.NextAt;
        }
    }

    /// <summary>A round, then every poll waiting for <paramref name="plugin"/>, taken.</summary>
    public async Task<IReadOnlyList<TheKrystalShip.Harness.Monitors.MonitorPoll>> TakeAsync(
        string plugin, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await RunAsync(now, cancellationToken);
        lock (_due)
        {
            List<TheKrystalShip.Harness.Monitors.MonitorPoll> taken = [.. _due.Where(p => p.Plugin == plugin)];
            _due.RemoveAll(p => p.Plugin == plugin);
            return taken;
        }
    }
}

internal static class NativeCalls
{
    private const string AndroidRoots = "/system/etc/security/cacerts";

    /// <summary>Who the phone's one person is to the knowledge's marks (who added a directory, who took a file out).</summary>
    private const string Owner = "owner";

    private static readonly ConcurrentDictionary<long, TurnReader> Readers = new();
    private static readonly ConcurrentDictionary<long, AcpConnection> Clients = new();
    private static long _nextReader;

    internal static ServiceProvider Build(
        NativeOpen open, EngineFunctions engine, EmbedderFunctions? embedder, ReaderFunctions? reader, FilesFunctions? files,
        DirectoryFunctions? directories = null) =>
        Build(
            open, new NativeEngine(engine), embedder: embedder is { } given ? new NativeEmbedder(given, open.EmbedsPictures) : null,
            reader: reader is { } read ? new NativeImageReader(read) : null, files: files is { } host ? new NativeMountHost(host) : null,
            directories: directories is { } dirs ? new NativeDirectories(new NativeDirectoryHost(dirs)) : null);

    internal static ServiceProvider Build(
        NativeOpen open, ILiteRtLmEngine engine, TimeProvider? clock = null, ITextEmbedder? embedder = null, ILlmImageReader? reader = null,
        Tools.IMountHost? files = null, Knowledge.IKnowledgeSources? directories = null)
    {
        Directory.CreateDirectory(open.StateDirectory);
        // TLS (web search, page fetch) checks certificates against the system's roots. Android keeps them as
        // PEM files in one directory, which OpenSSL reads when the process's environment names it: setenv,
        // since .NET's own Environment changes only its copy.
        if (Directory.Exists(AndroidRoots) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSL_CERT_DIR")))
            Libc.SetEnvironment("SSL_CERT_DIR", AndroidRoots, overwrite: 0);

        var settings = new Dictionary<string, string?>
        {
            ["Llm:Provider"] = "LiteRtLm",
            // A phone draws no pictures: no image daemon, and the image tools are never offered.
            ["Images:Enabled"] = "false",
            // The phone has one engine, which serves one request at a time: the turns of a conversation's sub-agents and its own
            // wait their turn for it, as many as can be running at once, and none is refused as busy.
            ["Llm:Scheduler:MaxQueuePerSlot"] = "64",
            ["Llm:ContextWindow"] = open.ContextWindow.ToString(CultureInfo.InvariantCulture),
            ["Conversation:DatabasePath"] = Path.Combine(open.StateDirectory, "harness.db"),
            ["Harness:PromptsDirectory"] = open.PromptsDirectory,
            // The app seals a private entry with a key of the device's and opens it when recall asks (memory.open).
            ["Harness:PrivateMemory"] = "true",
            // The app's process is its voice session's life: no call has to prove the page is still there.
            ["Harness:VoiceGone"] = "00:00:00",
            // A reading is done on the device's own battery, once.
            ["Harness:MemorySecondReadings"] = "0",
            // The phone's one engine has no slot for a reading of past conversations: the model's tool searches them.
            ["Harness:PastConversations:Reading"] = "false",
        };
        foreach (var (key, value) in open.Settings ?? [])
            settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new LogProvider()).SetMinimumLevel(LogLevel.Information));
        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddSingleton(engine);
        services.AddSingleton(new Models.HostJobs(open.Jobs ?? []));
        if (embedder is not null)
            services.AddSingleton(embedder);
        if (reader is not null)
            services.AddSingleton(reader);
        if (files is not null)
            services.AddSingleton(files);
        if (directories is not null)
            services.AddSingleton(directories);
        if (clock is not null)
            services.AddSingleton(clock);
        services.AddHarnessCore(configuration);
        return services.BuildServiceProvider();
    }

    internal static async Task<string> Dispatch(LocalHarness harness, string method, string json)
    {
        var none = CancellationToken.None;
        switch (method)
        {
            case "profiles.register":
            {
                var call = Read(json, NativeJsonContext.Default.RegisterProfileCall);
                var answer = await harness.RegisterProfileAsync(call.Plugin, call.Profile, none);
                return Reply(new RegisterProfileReply(answer.Value, answer.Refusal), NativeJsonContext.Default.RegisterProfileReply);
            }
            case "acp.open":
            {
                var call = Read(json, NativeJsonContext.Default.AcpOpenCall);
                // One person manages the device's own knowledge.
                var opened = harness.OpenAcp(call.Plugin, call.Opening with { MayManageKnowledge = true });
                if (opened.Value is not { } client)
                    return Reply(new AcpOpenReply(null, opened.Refusal), NativeJsonContext.Default.AcpOpenReply);
                var id = Interlocked.Increment(ref _nextReader);
                Clients[id] = client;
                return Reply(new AcpOpenReply(id, null), NativeJsonContext.Default.AcpOpenReply);
            }
            case "acp.send":
            {
                var call = Read(json, NativeJsonContext.Default.AcpSendCall);
                if (!Clients.TryGetValue(call.Connection, out var client))
                    return Reply(new DoneReply(Refusal(HarnessErrors.NotFound)), NativeJsonContext.Default.DoneReply);
                client.Send(System.Text.Encoding.UTF8.GetBytes(call.Message));
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "acp.next":
            {
                var call = Read(json, NativeJsonContext.Default.AcpNextCall);
                if (!Clients.TryGetValue(call.Connection, out var client))
                    return Reply(new AcpNextReply(null, false, Refusal(HarnessErrors.NotFound)), NativeJsonContext.Default.AcpNextReply);
                var told = await client.NextAsync(TimeSpan.FromMilliseconds(Math.Max(call.WaitMs, 0)), none);
                return Reply(
                    new AcpNextReply([.. told.Messages.Select(System.Text.Encoding.UTF8.GetString)], told.Ended, null), NativeJsonContext.Default.AcpNextReply);
            }
            case "acp.close":
            {
                if (Clients.TryRemove(Read(json, NativeJsonContext.Default.AcpCloseCall).Connection, out var client))
                    client.Dispose();
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "turns.start":
            {
                var call = Read(json, NativeJsonContext.Default.StartTurnCall);
                // One person manages the phone's own knowledge.
                call.Request.MayManageKnowledge = true;
                var answer = await harness.StartTurnAsync(call.Plugin, call.Request, none);
                return Reply(
                    new StartTurnReply(answer.Value?.TurnId, answer.Refusal, answer.Value?.Held), NativeJsonContext.Default.StartTurnReply);
            }
            case "turns.follow":
            {
                var call = Read(json, NativeJsonContext.Default.FollowCall);
                if (harness.Follow(call.Plugin, call.TurnId, call.After) is not { } reader)
                    return Reply(new FollowReply(null, Refusal(HarnessErrors.TurnUnknown)), NativeJsonContext.Default.FollowReply);
                var id = Interlocked.Increment(ref _nextReader);
                Readers[id] = reader;
                return Reply(new FollowReply(id, null), NativeJsonContext.Default.FollowReply);
            }
            case "turns.next":
            {
                var call = Read(json, NativeJsonContext.Default.NextCall);
                if (!Readers.TryGetValue(call.Reader, out var reader))
                    return Reply(new NextReply(null, false, Refusal(HarnessErrors.TurnUnknown)), NativeJsonContext.Default.NextReply);
                var read = await reader.NextAsync(TimeSpan.FromMilliseconds(Math.Max(call.WaitMs, 0)), none);
                return Reply(new NextReply(read.Frames, read.Finished, null), NativeJsonContext.Default.NextReply);
            }
            case "turns.close":
            {
                if (Readers.TryRemove(Read(json, NativeJsonContext.Default.CloseCall).Reader, out var reader))
                    reader.Dispose();
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "turns.cancel":
            {
                var call = Read(json, NativeJsonContext.Default.CancelCall);
                var refusal = harness.Cancel(call.Plugin, call.TurnId) ? null : Refusal(HarnessErrors.TurnUnknown);
                return Reply(new DoneReply(refusal), NativeJsonContext.Default.DoneReply);
            }
            case "tools.answer":
            {
                var call = Read(json, NativeJsonContext.Default.AnswerToolCall);
                return Reply(new DoneReply(harness.AnswerTool(call.Plugin, call.TurnId, call.CallId, call.Result)), NativeJsonContext.Default.DoneReply);
            }
            case "tools.progress":
            {
                var call = Read(json, NativeJsonContext.Default.ProgressCall);
                return Reply(new DoneReply(harness.ReportProgress(call.Plugin, call.TurnId, call.CallId, call.Text)), NativeJsonContext.Default.DoneReply);
            }
            case "tools.ask":
            {
                var call = Read(json, NativeJsonContext.Default.AskCall);
                var answer = await harness.AskAsync(call.Plugin, call.TurnId, call.CallId, call.Ask, none);
                return Reply(new AskReply(answer.Value, answer.Refusal), NativeJsonContext.Default.AskReply);
            }
            case "permissions.reply":
            {
                var call = Read(json, NativeJsonContext.Default.ReplyCall);
                var refusal = await harness.ReplyAsync(call.Plugin, call.Subject, call.TurnId, call.RequestId, call.Reply, none);
                return Reply(new DoneReply(refusal), NativeJsonContext.Default.DoneReply);
            }
            case "conversations.compact":
            {
                var call = Read(json, NativeJsonContext.Default.CompactCall);
                var answer = await harness.CompactAsync(call.Plugin, call.Subject, call.ConversationId, call.ProfileHash, none);
                return Reply(new CompactReply(answer.Value, answer.Refusal), NativeJsonContext.Default.CompactReply);
            }
            case "conversations.branch":
            {
                var call = Read(json, NativeJsonContext.Default.BranchCall);
                var answer = await harness.BranchConversationAsync(call.Plugin, call.Subject, call.ConversationId, call.Branch, none);
                return Reply(
                    new BranchReply(answer.Value?.Conversation, answer.Value?.Created ?? false, answer.Refusal),
                    NativeJsonContext.Default.BranchReply);
            }
            case "conversations.list":
            {
                var call = Read(json, NativeJsonContext.Default.ListConversationsCall);
                var answer = await harness.ListConversationsAsync(call.Plugin, call.Subject, includeHidden: true, none);
                return Reply(new ListConversationsReply(answer.Value, answer.Refusal), NativeJsonContext.Default.ListConversationsReply);
            }
            case "conversations.read":
            {
                var call = Read(json, NativeJsonContext.Default.ReadConversationCall);
                var answer = await harness.ReadConversationAsync(call.Plugin, call.Subject, call.ConversationId, harness.Now, none);
                return Reply(new ReadConversationReply(answer.Value, answer.Refusal), NativeJsonContext.Default.ReadConversationReply);
            }
            case "context.breakdown":
            {
                var call = Read(json, NativeJsonContext.Default.ContextCall);
                var answer = await harness.ReadContextAsync(call.Plugin, call.Subject, call.ConversationId, none);
                return Reply(new ContextReply(answer.Value, answer.Refusal), NativeJsonContext.Default.ContextReply);
            }
            case "conversations.warm":
            {
                var call = Read(json, NativeJsonContext.Default.WarmCall);
                var answer = await harness.WarmConversationAsync(call.Plugin, call.Subject, call.ConversationId, none);
                return Reply(new WarmReply(answer.Value, answer.Refusal), NativeJsonContext.Default.WarmReply);
            }
            case "conversations.hide":
            {
                var call = Read(json, NativeJsonContext.Default.HideCall);
                var refusal = await harness.DeleteConversationAsync(call.Plugin, call.Subject, call.ConversationId, none);
                return Reply(new DoneReply(refusal), NativeJsonContext.Default.DoneReply);
            }
            case "turns.rate":
            {
                var call = Read(json, NativeJsonContext.Default.RateCall);
                var refusal = await harness.RateTurnAsync(call.Plugin, call.Subject, call.ConversationId, call.RecordId, call.Feedback, none);
                return Reply(new DoneReply(refusal), NativeJsonContext.Default.DoneReply);
            }
            case "attachments.upload":
            {
                var call = Read(json, NativeJsonContext.Default.UploadCall);
                var answer = await harness.UploadAttachmentAsync(call.Plugin, call.Subject, call.Name, call.Bytes, none);
                return Reply(new UploadReply(answer.Value, answer.Refusal), NativeJsonContext.Default.UploadReply);
            }
            case "memories.list":
            {
                var listed = Read(json, NativeJsonContext.Default.MemoriesCall);
                var answer = await harness.ListMemoriesAsync(listed.Plugin, listed.Subject, none);
                return Reply(new MemoriesReply(answer.Value, answer.Refusal), NativeJsonContext.Default.MemoriesReply);
            }
            case "memories.write":
            {
                var call = Read(json, NativeJsonContext.Default.WriteMemoryCall);
                var answer = await harness.WriteMemoryAsync(call.Plugin, call.Subject, call.Key, call.Write, none);
                return Reply(new MemoryReply(answer.Value, answer.Refusal), NativeJsonContext.Default.MemoryReply);
            }
            case "memories.forget":
            {
                var call = Read(json, NativeJsonContext.Default.ForgetMemoryCall);
                return Reply(new DoneReply(await harness.ForgetMemoryAsync(call.Plugin, call.Subject, call.Key, none)), NativeJsonContext.Default.DoneReply);
            }
            case "memories.read":
            {
                var call = Read(json, NativeJsonContext.Default.ReadMemoryCall);
                var answer = await harness.ReadMemoryAsync(call.Plugin, call.Subject, call.Key, none);
                return Reply(new MemoryReply(answer.Value, answer.Refusal), NativeJsonContext.Default.MemoryReply);
            }
            case "knowledge.list":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeCall);
                return Reply(new KnowledgeSourcesReply(await harness.KnowledgeAsync(call.Plugin, call.Plugin, none), null), NativeJsonContext.Default.KnowledgeSourcesReply);
            }
            case "knowledge.browse":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeBrowseCall);
                var answer = await harness.KnowledgeBrowseAsync(call.Plugin, call.Path, none);
                return Reply(new KnowledgeBrowseReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeBrowseReply);
            }
            case "knowledge.add":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeAddCall);
                var answer = await harness.KnowledgeAddDirectoryAsync(call.Plugin, Owner, call.Add, none);
                return Reply(new KnowledgeSourceReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeSourceReply);
            }
            case "knowledge.removeSource":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                return Reply(new DoneReply(await harness.KnowledgeRemoveSourceAsync(call.Plugin, call.Source, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.read":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                return Reply(new DoneReply(await harness.KnowledgeReadAgainAsync(call.Plugin, call.Source, call.Path, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.entries":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeEntriesCall);
                var answer = await harness.KnowledgeEntriesAsync(call.Plugin, call.Source, call.Path, call.Offset, call.Limit, none);
                return Reply(new KnowledgeEntriesReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeEntriesReply);
            }
            case "knowledge.document":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                var answer = await harness.KnowledgeDocumentAsync(call.Plugin, call.Source, call.Path, none);
                return Reply(new KnowledgeDocumentReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeDocumentReply);
            }
            case "knowledge.labels":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeLabelsCall);
                return Reply(new DoneReply(await harness.KnowledgeLabelsAsync(call.Plugin, call.Source, call.Labels, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.remove":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                return Reply(new DoneReply(await harness.KnowledgeRemoveAsync(call.Plugin, Owner, call.Source, call.Path, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.putBack":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                return Reply(new DoneReply(await harness.KnowledgePutBackAsync(call.Plugin, call.Source, call.Path, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.describe":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeDescribeCall);
                return Reply(new DoneReply(await harness.KnowledgeDescribeAsync(call.Plugin, call.Source, call.Description, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.forgetDescription":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeSourceCall);
                return Reply(new DoneReply(await harness.KnowledgeForgetDescriptionAsync(call.Plugin, call.Source, call.Path, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.newFolder":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgePathCall);
                return Reply(new DoneReply(await harness.KnowledgeNewFolderAsync(call.Plugin, call.Path, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.newDocument":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeDocumentCall);
                var answer = await harness.KnowledgeNewDocumentAsync(call.Plugin, Owner, call.Write, none);
                return Reply(new KnowledgeRowReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeRowReply);
            }
            case "knowledge.edit":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeDocumentCall);
                var answer = await harness.KnowledgeEditDocumentAsync(call.Plugin, Owner, call.Write, none);
                return Reply(new KnowledgeRowReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeRowReply);
            }
            case "knowledge.upload":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeUploadCall);
                var answer = await harness.KnowledgeUploadAsync(call.Plugin, Owner, call.Folder, call.Name, call.Bytes, none);
                return Reply(new KnowledgeRowReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeRowReply);
            }
            case "knowledge.drafts":
            {
                var call = Read(json, NativeJsonContext.Default.KnowledgeCall);
                var answer = await harness.KnowledgeDraftsAsync(call.Plugin, none);
                return Reply(new KnowledgeDraftsReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeDraftsReply);
            }
            case "knowledge.write":
            {
                var call = Read(json, NativeJsonContext.Default.WriteKnowledgeCall);
                var answer = await harness.WriteKnowledgeAsync(call.Plugin, call.Key, call.Write, none);
                return Reply(new KnowledgeSectionReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeSectionReply);
            }
            case "knowledge.confirm":
            {
                var call = Read(json, NativeJsonContext.Default.WriteUpCall);
                var answer = await harness.ConfirmWriteUpAsync(call.Plugin, call.Id, call.Folder ?? "", none);
                return Reply(new KnowledgeRowReply(answer.Value, answer.Refusal), NativeJsonContext.Default.KnowledgeRowReply);
            }
            case "knowledge.discard":
            {
                var call = Read(json, NativeJsonContext.Default.WriteUpCall);
                return Reply(new DoneReply(await harness.DiscardWriteUpAsync(call.Plugin, call.Id, none)), NativeJsonContext.Default.DoneReply);
            }
            case "knowledge.run":
            {
                // One bounded pass, for the phone's idle time: sources read, passages embedded, up to the asked pictures described.
                var call = Read(json, NativeJsonContext.Default.KnowledgeRunCall);
                var pass = await harness.KnowledgePassAsync(call.Plugin, call.Pictures, null, none);
                return Reply(new KnowledgePassReply(pass.Embedded, pass.Described, pass.Waiting, null), NativeJsonContext.Default.KnowledgePassReply);
            }
            case "models.list":
                return Reply(new ModelsReply(await harness.ModelsAsync(none), null), NativeJsonContext.Default.ModelsReply);
            case "memories.embed":
            {
                var call = Read(json, NativeJsonContext.Default.EmbedMemoriesCall);
                var answer = await harness.EmbedMemoriesAsync(call.Plugin, call.Subject, call.Limit, none);
                return Reply(
                    new EmbedMemoriesReply(answer.Value?.Embedded ?? 0, answer.Value?.Waiting ?? 0, answer.Refusal),
                    NativeJsonContext.Default.EmbedMemoriesReply);
            }
            case "past.read":
            {
                var call = Read(json, NativeJsonContext.Default.PastCall);
                var answer = harness.PastConversations(call.Plugin, call.Subject);
                return Reply(new PastReply(answer.Value, answer.Refusal), NativeJsonContext.Default.PastReply);
            }
            case "past.set":
            {
                var call = Read(json, NativeJsonContext.Default.SetPastCall);
                var answer = harness.SetPastConversations(call.Plugin, call.Subject, call.On);
                return Reply(new PastReply(answer.Value, answer.Refusal), NativeJsonContext.Default.PastReply);
            }
            case "past.index":
            {
                var call = Read(json, NativeJsonContext.Default.IndexPastCall);
                var answer = await harness.IndexPastConversationsAsync(call.Plugin, call.Subject, call.Limit, none);
                return Reply(new IndexPastReply(answer.Value.Indexed, answer.Value.Waiting, answer.Refusal), NativeJsonContext.Default.IndexPastReply);
            }
            case "memories.proposal":
            {
                var call = Read(json, NativeJsonContext.Default.AnswerMemoryProposalCall);
                var answer = await harness.AnswerMemoryProposalAsync(
                    call.Plugin, call.Subject, call.Key, new MemoryProposalAnswer { Accept = call.Accept }, none);
                return Reply(new MemoryReply(answer.Value, answer.Refusal), NativeJsonContext.Default.MemoryReply);
            }
            case "memories.file":
            {
                var call = Read(json, NativeJsonContext.Default.MemoryFileCall);
                var answer = await harness.ReadMemoryFileAsync(call.Plugin, call.Subject, call.Key, call.FileId, none);
                return Reply(new MemoryFileReply(answer.Value?.MimeType, answer.Value?.Bytes, answer.Refusal), NativeJsonContext.Default.MemoryFileReply);
            }
            case "memories.sealed":
            {
                var call = Read(json, NativeJsonContext.Default.SealedMemoryCall);
                var answer = await harness.ReadSealedMemoryAsync(call.Plugin, call.Subject, call.Key, none);
                return Reply(new SealedMemoryReply(answer.Value, answer.Refusal), NativeJsonContext.Default.SealedMemoryReply);
            }
            case "memories.open":
            {
                var call = Read(json, NativeJsonContext.Default.OpenMemoryCall);
                return Reply(new DoneReply(harness.OpenMemory(call.Plugin, call.TurnId, call.CallId, call.Opening)), NativeJsonContext.Default.DoneReply);
            }
            case "person.read":
            {
                var call = Read(json, NativeJsonContext.Default.PersonCall);
                var answer = await harness.ReadPersonAsync(call.Plugin, call.Subject, none);
                return Reply(new PersonReply(answer.Value, answer.Refusal), NativeJsonContext.Default.PersonReply);
            }
            case "person.write":
            {
                var call = Read(json, NativeJsonContext.Default.WritePersonFactCall);
                var answer = await harness.WritePersonFactAsync(call.Plugin, call.Subject, call.Key, call.Write, none);
                return Reply(new PersonFactReply(answer.Value, answer.Refusal), NativeJsonContext.Default.PersonFactReply);
            }
            case "person.clear":
            {
                var call = Read(json, NativeJsonContext.Default.ClearPersonFactCall);
                return Reply(new DoneReply(await harness.ClearPersonFactAsync(call.Plugin, call.Subject, call.Key, none)), NativeJsonContext.Default.DoneReply);
            }
            case "inbox.list":
            {
                var call = Read(json, NativeJsonContext.Default.InboxCall);
                return Reply(new InboxReply(harness.InboxOf(call.Plugin, call.Subject, call.ConversationId), null), NativeJsonContext.Default.InboxReply);
            }
            case "inbox.change":
            {
                var call = Read(json, NativeJsonContext.Default.InboxCall);
                var changed = InputDeliveries.IsKnown(call.Delivery)
                    && harness.ChangeInput(call.Plugin, call.Subject, call.ConversationId, call.InputId ?? "", call.Delivery!);
                return Reply(new DoneReply(changed ? null : Refusal(HarnessErrors.InputUnknown)), NativeJsonContext.Default.DoneReply);
            }
            case "inbox.cancel":
            {
                var call = Read(json, NativeJsonContext.Default.InboxCall);
                harness.CancelInput(call.Plugin, call.Subject, call.ConversationId, call.InputId ?? "");
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "work":
            {
                var call = Read(json, NativeJsonContext.Default.WorkCall);
                var polls = NativeMonitors.Of(harness) is { } driven ? await driven.TakeAsync(call.Plugin, harness.Now, none) : [];
                return Reply(new WorkReply(await harness.WorkAsync(call.Plugin, none), null) { Polls = polls }, NativeJsonContext.Default.WorkReply);
            }
            case "monitors.round":
            {
                var call = Read(json, NativeJsonContext.Default.MonitorRoundCall);
                var driven = NativeMonitors.Of(harness)!;
                var next = await driven.RunAsync(call.At, none);
                var polls = await driven.TakeAsync(call.Plugin, call.At, none);
                return Reply(new MonitorRoundReply(polls, next, null), NativeJsonContext.Default.MonitorRoundReply);
            }
            case "monitors.answer":
            {
                var call = Read(json, NativeJsonContext.Default.MonitorAnswerCall);
                await NativeMonitors.Of(harness)!.Book.AnswerAsync(
                    call.Plugin, call.MonitorId, new TheKrystalShip.Harness.Monitors.MonitorRead(call.Result.Text, call.Result.IsError), call.At ?? harness.Now, none);
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "monitors.list":
            {
                var call = Read(json, NativeJsonContext.Default.MonitorsCall);
                var list = call.ConversationId is { } conversationId
                    ? await harness.ConversationMonitorsAsync(call.Plugin, call.Subject, conversationId, none)
                    : await harness.MonitorsAsync(call.Plugin, call.Subject, none);
                return Reply(new MonitorsReply(list, null), NativeJsonContext.Default.MonitorsReply);
            }
            case "monitors.stop":
            {
                var call = Read(json, NativeJsonContext.Default.StopMonitorCall);
                return Reply(new DoneReply(await harness.StopMonitorAsync(call.Plugin, call.Subject, call.MonitorId, none)), NativeJsonContext.Default.DoneReply);
            }
            case "voice.open":
            {
                var call = Read(json, NativeJsonContext.Default.VoiceOpenCall);
                var opened = await Voice.OpenAsync(call.Plugin, call.Subject, call.Open, none);
                return Reply(new VoiceSessionReply(opened.Value, opened.Refusal), NativeJsonContext.Default.VoiceSessionReply);
            }
            case "voice.get":
            {
                var call = Read(json, NativeJsonContext.Default.VoiceCall);
                var session = Voice.Get(call.Plugin, call.Subject);
                return Reply(
                    new VoiceSessionReply(session, session is null ? Refusal(HarnessErrors.VoiceClosed) : null), NativeJsonContext.Default.VoiceSessionReply);
            }
            case "voice.close":
            {
                var call = Read(json, NativeJsonContext.Default.VoiceCall);
                Voice.Close(call.Plugin, call.Subject);
                return Reply(new DoneReply(null), NativeJsonContext.Default.DoneReply);
            }
            case "voice.utterance":
            {
                var call = Read(json, NativeJsonContext.Default.VoiceUtteranceCall);
                if (call.Utterance.Text is null && call.Utterance.Continues is null && call.Utterance.Unheard != true && call.Utterance.Muted != true)
                    return Reply(
                        new VoiceOutcomeReply(null, Refusal(HarnessErrors.BadRequest, "The utterance is neither text, unheard nor a settle.")),
                        NativeJsonContext.Default.VoiceOutcomeReply);
                var heard = await Voice.HearAsync(call.Plugin, call.Subject, call.Utterance, none);
                return Reply(new VoiceOutcomeReply(heard.Value, heard.Refusal), NativeJsonContext.Default.VoiceOutcomeReply);
            }
            case "tools.switches":
            {
                var call = Read(json, NativeJsonContext.Default.ToolSwitchesCall);
                return Reply(SwitchesOf(await ToolSwitches.ListAsync(call.Plugin, none)), NativeJsonContext.Default.ToolSwitchesReply);
            }
            case "tools.switch":
            {
                var call = Read(json, NativeJsonContext.Default.SwitchToolCall);
                var refusal = await ToolSwitches.SetAsync(call.Plugin, call.Tool, call.On, call.Subject, none) switch
                {
                    Profiles.ToolSwitchOutcome.NoProfile => Refusal(HarnessErrors.NotFound, "The agent has registered no profile."),
                    Profiles.ToolSwitchOutcome.UnknownTool => Refusal(HarnessErrors.NotFound, $"The assistant has no tool called {call.Tool}."),
                    Profiles.ToolSwitchOutcome.Fixed => Refusal(HarnessErrors.BadRequest, $"{call.Tool} is never switched off."),
                    _ => null,
                };
                return Reply(refusal is null ? SwitchesOf(await ToolSwitches.ListAsync(call.Plugin, none)) : new ToolSwitchesReply(null, refusal),
                    NativeJsonContext.Default.ToolSwitchesReply);
            }
            case "hooks.list":
            {
                var call = Read(json, NativeJsonContext.Default.HooksCall);
                return HooksOf(call.Plugin, null);
            }
            case "hooks.set":
            {
                var call = Read(json, NativeJsonContext.Default.SetHookCall);
                return HooksOf(call.Plugin, () => Hooks.Set(call.Plugin, call.Name, call.On, call.Subject));
            }
            case "hooks.write":
            {
                var call = Read(json, NativeJsonContext.Default.WriteHookCall);
                return HooksOf(call.Plugin, () => Hooks.Write(call.Plugin, call.Name, call.Hook, call.Subject));
            }
            case "hooks.remove":
            {
                var call = Read(json, NativeJsonContext.Default.RemoveHookCall);
                return HooksOf(call.Plugin, () => Hooks.Remove(call.Plugin, call.Name));
            }
            case "clock.tick":
            {
                var next = await harness.TickClocksAsync(none);
                var monitorsNext = NativeMonitors.Of(harness) is { } driven ? await driven.RunAsync(harness.Now, none) : null;
                if (monitorsNext is { } m && (next is null || m < next))
                    next = m;
                return Reply(new TickReply(next, null), NativeJsonContext.Default.TickReply);
            }
            case "signals.next":
            {
                var call = Read(json, NativeJsonContext.Default.SignalsCall);
                var signals = await harness.NextSignalsAsync(TimeSpan.FromMilliseconds(Math.Max(call.WaitMs, 0)), none);
                return Reply(new SignalsReply(signals, null), NativeJsonContext.Default.SignalsReply);
            }
            case "notices.list":
            {
                var call = Read(json, NativeJsonContext.Default.NoticesCall);
                return Reply(new NoticesReply(harness.Notices(call.Plugin, call.Subject), null), NativeJsonContext.Default.NoticesReply);
            }
            case "notices.told":
            {
                var call = Read(json, NativeJsonContext.Default.NoticesCall);
                return Reply(new DoneReply(harness.NoticeTold(call.Plugin, call.Subject, call.NoticeId ?? "")), NativeJsonContext.Default.DoneReply);
            }
            case "approvals.list":
            {
                var call = Read(json, NativeJsonContext.Default.ApprovalsCall);
                return Reply(new ApprovalsReply(await harness.ListApprovalsAsync(call.Plugin, call.Subject, none), null), NativeJsonContext.Default.ApprovalsReply);
            }
            case "approvals.remove":
            {
                var call = Read(json, NativeJsonContext.Default.RemoveApprovalCall);
                return Reply(new DoneReply(await harness.RemoveApprovalAsync(call.Plugin, call.Subject, call.Id, none)), NativeJsonContext.Default.DoneReply);
            }
            case "rules.list":
            {
                var call = Read(json, NativeJsonContext.Default.ConversationRulesCall);
                return Reply(
                    new ConversationRulesReply(await harness.ListConversationRulesAsync(call.Plugin, call.Subject, call.ConversationId, none), null),
                    NativeJsonContext.Default.ConversationRulesReply);
            }
            case "rules.set":
            {
                var call = Read(json, NativeJsonContext.Default.SetConversationRuleCall);
                var set = await harness.SetConversationRuleAsync(call.Plugin, call.Subject, call.ConversationId, call.Rule, none);
                return Reply(new ConversationRulesReply(set.Value, set.Refusal), NativeJsonContext.Default.ConversationRulesReply);
            }
            default:
                return Reply(new DoneReply(Refusal("unknown-method", $"No method {method}.")), NativeJsonContext.Default.DoneReply);
        }
    }

    /// <summary>The switches of the agent's tools, from the harness open now.</summary>
    internal static Profiles.ToolSwitchBook ToolSwitches { get; set; } = null!;

    /// <summary>The voice session's operations, from the harness open now.</summary>
    internal static Voice.VoiceDesk Voice { get; set; } = null!;

    /// <summary>The agents' hooks, from the harness open now.</summary>
    internal static Harness.Hooks.HookBook Hooks { get; set; } = null!;

    // The agent's hooks after a change, or why it was refused.
    private static string HooksOf(string plugin, Func<Harness.Hooks.HookRefusal?>? change)
    {
        HooksReply reply;
        if (Hooks.List(plugin) is not { } standing)
            reply = new HooksReply(null, Refusal(HarnessErrors.NotFound, "The agent has registered no profile."));
        else if (change?.Invoke() is { } refused)
            reply = new HooksReply(null, Refusal(refused.Unknown ? HarnessErrors.NotFound : HarnessErrors.BadRequest, refused.Refusal));
        else
            reply = new HooksReply(change is null ? standing : Hooks.List(plugin), null);
        return Reply(reply, NativeJsonContext.Default.HooksReply);
    }

    private static ToolSwitchesReply SwitchesOf(ToolSwitchList? list) =>
        new(list, list is null ? Refusal(HarnessErrors.NotFound, "The agent has registered no profile.") : null);

    private static T Read<T>(string json, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(json, type) ?? throw new JsonException($"The request is not a {typeof(T).Name}.");

    private static string Reply<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.Serialize(value, type);

    internal static HarnessError Refusal(string code, string? message = null) => new() { Error = code, Message = message };

    /// <summary>Closes every open reader and connection, as a harness opened again begins with none.</summary>
    public static void CloseReaders()
    {
        foreach (var id in Readers.Keys)
            if (Readers.TryRemove(id, out var reader))
                reader.Dispose();
        foreach (var id in Clients.Keys)
            if (Clients.TryRemove(id, out var client))
                client.Dispose();
    }

    /// <summary>A reply that holds nothing but a refusal.</summary>
    public static string Refused(string code, string message) =>
        Reply(new DoneReply(Refusal(code, message)), NativeJsonContext.Default.DoneReply);

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}

/// <summary>The C library's own environment, which native code such as OpenSSL reads.</summary>
internal static partial class Libc
{
    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetEnvironment(string name, string value, int overwrite);
}

/// <summary>The harness's log lines, to Android's log under the tag <c>Harness</c>, or to standard error elsewhere.</summary>
internal static partial class Log
{
    public const int Info = 4;
    public const int Warn = 5;
    public const int Error = 6;

    [LibraryImport("log", EntryPoint = "__android_log_write", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int AndroidLog(int priority, string tag, string text);

    private static bool _noAndroidLog;

    public static void Write(int priority, string text)
    {
        if (!_noAndroidLog)
        {
            try
            {
                AndroidLog(priority, "Harness", text);
                return;
            }
            catch (DllNotFoundException)
            {
                _noAndroidLog = true;
            }
        }

        Console.Error.WriteLine(text);
    }
}

internal sealed class LogProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(categoryName[(categoryName.LastIndexOf('.') + 1)..]);

    public void Dispose()
    {
    }

    private sealed class Logger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var priority = logLevel switch
            {
                LogLevel.Warning => Native.Log.Warn,
                LogLevel.Error or LogLevel.Critical => Native.Log.Error,
                _ => Native.Log.Info,
            };
            Native.Log.Write(priority, $"{category}: {formatter(state, exception)}{(exception is null ? "" : " " + exception)}");
        }
    }
}
