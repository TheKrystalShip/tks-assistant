using System.Diagnostics;
using TheKrystalShip.Discord.Voice;
using TheKrystalShip.Speech;
using Whisper.net;
using Whisper.net.LibraryLoader;

// Two commands, because synthesis lives on hotrod and the card being measured may not:
//   clips <dir>                          synthesise the test windows into <dir> (needs kgsm-speech)
//   probe <dir> <model> <libwhisper.so> [config]  read them with each scan-processor configuration, or one
//   lane <dir> <socket>                  put them through a daemon's scan lane, alone and against reads
// Usage: ../README.md.

const int Rate = 16000;

switch (args.ElementAtOrDefault(0))
{
    case "clips": await Clips(args[1]); break;
    case "probe": await Probe(args[1], args[2], args[3], args.ElementAtOrDefault(4)); break;
    case "lane": await Lane(args[1], args[2]); break;
    default: Console.Error.WriteLine("clips <dir> | probe <dir> <model> <libwhisper.so> [config] | lane <dir> <socket>"); return 2;
}
return 0;

static async Task Lane(string dir, string socket)
{
    using var client = new SpeechClient(socket);
    var clips = Directory.GetFiles(dir, "*.pcm").OrderBy(f => f)
        .Select(f => (Name: Path.GetFileNameWithoutExtension(f).Split('.')[0], At: int.Parse(Path.GetFileNameWithoutExtension(f).Split('.')[1]), Pcm: File.ReadAllBytes(f)))
        .ToList();

    SpeechStatus? before = await client.StatusAsync();
    Console.WriteLine($"scan lane: available={before?.Scanning.Available} detail=\"{before?.Scanning.Detail}\"");

    Console.WriteLine("\n== scans, alone ==");
    foreach (var clip in clips)
    {
        var ms = new List<long>();
        SpeechScan last = SpeechScan.Empty;
        SpeechProtocol.Outcome outcome = default;
        for (int i = 0; i < 6; i++)
        {
            var sw = Stopwatch.StartNew();
            (outcome, last) = await client.ScanAsync(clip.Pcm);
            ms.Add(sw.ElapsedMilliseconds);
        }
        int hey = last.Text.IndexOf("Hey", StringComparison.OrdinalIgnoreCase);
        string start = hey < 0 ? "no trigger" : $"capture from {last.StartOf(hey)}ms (real {clip.At}ms)";
        Console.WriteLine($"  {clip.Name,-16} {outcome} median {ms.Order().ElementAt(3)}ms  {start}  \"{last.Text.Trim()}\"");
    }

    Console.WriteLine("\n== reads while two scanners run back to back ==");
    byte[] command = clips.First(c => c.Name == "trigger-at-300").Pcm;
    var alone = new List<long>();
    for (int i = 0; i < 6; i++) { var sw = Stopwatch.StartNew(); await client.TranscribeAsync(command); alone.Add(sw.ElapsedMilliseconds); }

    using var stop = new CancellationTokenSource();
    int done = 0, busy = 0;
    async Task Scanner()
    {
        using var own = new SpeechClient(socket);
        while (!stop.IsCancellationRequested)
        {
            var (o, _) = await own.ScanAsync(clips[0].Pcm);
            if (o == SpeechProtocol.Outcome.Busy) { Interlocked.Increment(ref busy); await Task.Delay(20); }
            else Interlocked.Increment(ref done);
        }
    }
    Task scanners = Task.WhenAll(Scanner(), Scanner());
    await Task.Delay(1000);

    var contended = new List<long>();
    for (int i = 0; i < 12; i++)
    {
        var sw = Stopwatch.StartNew();
        await client.TranscribeAsync(command);
        contended.Add(sw.ElapsedMilliseconds);
        await Task.Delay(400);
    }
    stop.Cancel();
    await scanners;

    Console.WriteLine($"  read alone:          median {alone.Order().ElementAt(3)}ms  max {alone.Max()}ms");
    Console.WriteLine($"  read while scanning: median {contended.Order().ElementAt(6)}ms  max {contended.Max()}ms");
    Console.WriteLine($"  scans meanwhile: {done} done, {busy} busy");

    SpeechStatus? after = await client.StatusAsync();
    var lane = after!.Scanning;
    Console.WriteLine($"\nstatus scan lane: done={lane.Done} rejected={lane.Rejected} failed={lane.Failed} mean={lane.MeanMilliseconds}ms p95={lane.P95Milliseconds}ms");
    Console.WriteLine($"status hear lane: done={after.Hearing.Done} rejected={after.Hearing.Rejected} mean={after.Hearing.MeanMilliseconds}ms");
}

static async Task Clips(string dir)
{
    Directory.CreateDirectory(dir);
    using var voice = new SpeechClient("/run/kgsm-speech/speech.sock");
    async Task<byte[]> Say(string text) =>
        PcmDownsampler.ToMono16k(PcmUpsampler.ToStereo48k(await voice.SynthesizeAsync(text) ?? throw new("synth " + text)));

    byte[] chat = await Say("So anyway I was telling him about the thing at work yesterday and he just laughed at me.");
    byte[] chat2 = await Say("Did you see the part where the ship turned around, I honestly thought they were all going to die.");
    byte[] trig = await Say("Hey MovieBot, pause.");
    byte[] longChat = [.. chat, .. chat2, .. chat];

    // The trigger's audible start inside its own clip; kokoro leads with silence.
    int onset = Onset(trig);
    Console.WriteLine($"trigger clip {trig.Length / 32000.0:F2}s, onset {onset * 1000 / Rate}ms");

    // Windows of 3 s whose trigger starts at a known point: chat up to it, then the trigger.
    foreach (int at in new[] { 300, 800, 1300, 1800 })
    {
        byte[] joined = [.. longChat, .. trig, .. chat2];
        int trigStart = longChat.Length / 2 + onset;              // sample index of the audible trigger
        int windowStart = trigStart - at * Rate / 1000;
        Write(dir, $"trigger-at-{at}", joined.AsSpan(windowStart * 2, 3 * Rate * 2).ToArray(), at);
    }
    Write(dir, "chat-a", chat.AsSpan(chat.Length - 3 * Rate * 2).ToArray(), -1);
    Write(dir, "chat-b", chat2.AsSpan(chat2.Length / 2 - 3 * Rate).ToArray()[..(3 * Rate * 2)], -1);
    Write(dir, "silence", new byte[3 * Rate * 2], -1);
    var rng = new Random(7);
    var hiss = new byte[3 * Rate * 2];
    for (int i = 0; i < hiss.Length; i += 2) BitConverter.TryWriteBytes(hiss.AsSpan(i), (short)rng.Next(-300, 300));
    Write(dir, "hiss", hiss, -1);

    static void Write(string dir, string name, byte[] pcm, int triggerAtMs)
    {
        File.WriteAllBytes(Path.Combine(dir, $"{name}.{triggerAtMs}.pcm"), pcm);
        Console.WriteLine($"  {name}: {pcm.Length / 32000.0:F2}s");
    }

    static int Onset(byte[] pcm)
    {
        for (int i = 0; i + 320 * 2 <= pcm.Length; i += 320 * 2)
        {
            double sum = 0;
            for (int j = 0; j < 320; j++) { short s = BitConverter.ToInt16(pcm, i + j * 2); sum += s * (double)s; }
            if (Math.Sqrt(sum / 320) > 500) return i / 2;
        }
        return 0;
    }
}

static async Task Probe(string dir, string model, string lib, string? only)
{
    RuntimeOptions.LibraryPath = lib;
    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan];
    int pid = Environment.ProcessId;

    var clips = Directory.GetFiles(dir, "*.pcm").OrderBy(f => f)
        .Select(f =>
        {
            string[] parts = Path.GetFileNameWithoutExtension(f).Split('.');
            return (Name: parts[0], At: int.Parse(parts[1]), Samples: ToFloat(File.ReadAllBytes(f)));
        }).ToList();

    Console.WriteLine($"gpu before load: {Gpu(pid)} MiB");
    using var factory = WhisperFactory.FromPath(model);
    Console.WriteLine($"gpu after factory: {Gpu(pid)} MiB");

    var configs = new (string Name, int Reps, Func<WhisperProcessorBuilder, WhisperProcessorBuilder> Set)[]
    {
        ("ctx200", 8, b => b.WithAudioContextSize(200)),
        ("ctx200 lean", 8, b => Lean(b.WithAudioContextSize(200))),
        ("ctx200 lean ts", 8, b => Lean(b.WithAudioContextSize(200)).WithTokenTimestamps()),
        ("ctx150 lean ts", 8, b => Lean(b.WithAudioContextSize(150)).WithTokenTimestamps()),
        ("ctx150", 4, b => b.WithAudioContextSize(150)),
    };
    static WhisperProcessorBuilder Lean(WhisperProcessorBuilder b) =>
        b.WithNoContext().WithSingleSegment().WithMaxTokensPerSegment(48).WithTemperatureInc(0);

    // All processors live at once, as a daemon with a command processor and a scan processor would.
    var processors = new List<WhisperProcessor>();
    foreach (var c in configs)
    {
        processors.Add(c.Set(factory.CreateBuilder().WithLanguage("en")).Build());
        Console.WriteLine($"gpu after building '{c.Name}': {Gpu(pid)} MiB");
    }

    for (int k = 0; k < configs.Length; k++)
    {
        var (name, reps, _) = configs[k];
        if (only is not null && name != only) continue;
        var processor = processors[k];
        Console.WriteLine($"\n== {name} ==");
        foreach (var clip in clips)
        {
            var ms = new List<long>();
            string text = "";
            string timing = "";
            for (int i = 0; i < reps; i++)
            {
                var sw = Stopwatch.StartNew();
                var sb = new System.Text.StringBuilder();
                var tokens = new List<WhisperToken>();
                await foreach (var seg in processor.ProcessAsync(clip.Samples))
                {
                    sb.Append(seg.Text);
                    if (seg.Tokens is not null) tokens.AddRange(seg.Tokens);
                }
                sw.Stop();
                if (i >= 2 || reps < 4) ms.Add(sw.ElapsedMilliseconds);
                text = sb.ToString().Trim();
                if (i == 0 && clip.At >= 0 && tokens.Count > 0) timing = Timing(tokens, clip.At);
            }
            var s = ms.OrderBy(x => x).ToList();
            Console.WriteLine($"  {clip.Name,-16} median {s[s.Count / 2],5}ms  max {s[^1],5}ms  {timing}  \"{text}\"");
        }
        Console.WriteLine($"  gpu now: {Gpu(pid)} MiB");
    }

    foreach (var p in processors) p.Dispose();

    // Where whisper puts the trigger's first word against where it really starts.
    static string Timing(List<WhisperToken> tokens, int atMs)
    {
        var words = tokens.Where(t => !t.Text.StartsWith("[_") && !t.Text.StartsWith("<|")).ToList();
        int hey = words.FindIndex(t => t.Text.Trim().StartsWith("Hey", StringComparison.OrdinalIgnoreCase));
        string all = string.Join(" ", words.Select(t => $"{t.Text.Trim()}@{t.Start * 10}-{t.End * 10}"));
        return hey < 0
            ? $"[no 'hey' token; trigger at {atMs}ms] {all}"
            : $"[hey at {words[hey].Start * 10}ms, real {atMs}ms, error {words[hey].Start * 10 - atMs:+#;-#;0}ms] {all}";
    }
}

static float[] ToFloat(byte[] pcm)
{
    var f = new float[pcm.Length / 2];
    for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;
    return f;
}

static string Gpu(int pid)
{
    var psi = new ProcessStartInfo("nvidia-smi", "--query-compute-apps=pid,used_memory --format=csv,noheader,nounits")
    { RedirectStandardOutput = true };
    using var p = Process.Start(psi)!;
    string output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return output.Split('\n').Select(l => l.Split(',')).FirstOrDefault(c => c[0].Trim() == pid.ToString())?[1].Trim() ?? "none";
}
