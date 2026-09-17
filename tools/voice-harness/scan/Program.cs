using System.Diagnostics;
using TheKrystalShip.Discord.Voice;
using TheKrystalShip.Speech;

// Measures whisper read cost for sliding-window trigger scanning. Args: <live socket> <scan socket>.
// live is read only when idle, so a room using it is never delayed; scan is a second daemon started
// with a smaller AudioContextFrames. Usage: ../README.md.

string live = args[0], scan = args[1];
var detector = new WakeWordDetector(["hey moviebot", "hey movie bot"]);

using var voice = new SpeechClient("/run/kgsm-speech/speech.sock");
async Task<byte[]> Say(string text)
{
    byte[] mono24k = await voice.SynthesizeAsync(text) ?? throw new("synth " + text);
    return PcmDownsampler.ToMono16k(PcmUpsampler.ToStereo48k(mono24k));
}
static byte[] Last(byte[] pcm, double seconds) { int n = (int)(seconds * 16000) * 2; return pcm.Length <= n ? pcm : pcm[^n..]; }
static byte[] First(byte[] pcm, double seconds) { int n = (int)(seconds * 16000) * 2; return pcm.Length <= n ? pcm : pcm[..n]; }
static byte[] Pad(byte[] pcm, double seconds) { int n = (int)(seconds * 16000) * 2; var o = new byte[Math.Max(n, pcm.Length)]; pcm.CopyTo(o, o.Length - pcm.Length); return o; }

byte[] chat = await Say("So anyway I was telling him about the thing at work yesterday and he just laughed at me.");
byte[] trig = await Say("Hey MovieBot, pause the film.");
byte[] trigOnly = await Say("Hey MovieBot, pause.");
var clips = new (string Name, byte[] Pcm)[]
{
    ("3s chat then trigger at end", Last([.. chat, .. trig], 3.0)),
    ("3s trigger at start", First([.. trigOnly, .. chat], 3.0)),
    ("3s chat, no trigger", Last(chat, 3.0)),
    ("1.5s trigger", Pad(First(trigOnly, 1.5), 1.5)),
    ("8s chat then trigger", Last([.. chat, .. chat, .. trig], 8.0)),
};
foreach (var c in clips) Console.WriteLine($"clip {c.Name}: {c.Pcm.Length / 32000.0:F2}s");

async Task<(long Ms, string Text, int Busy)> Read(string socket, byte[] pcm, bool ifIdle, string prime)
{
    using var client = new SpeechClient(socket);
    int busy = 0;
    while (true)
    {
        var sw = Stopwatch.StartNew();
        var (o, t) = await client.TranscribeAsync(pcm, prime, ifIdle);
        sw.Stop();
        if (o == SpeechProtocol.Outcome.Busy) { busy++; await Task.Delay(150); continue; }
        return (sw.ElapsedMilliseconds, SpokenTranscript.Clean(t), busy);
    }
}

static string Stats(List<long> ms)
{
    var s = ms.OrderBy(x => x).ToList();
    return $"median {s[s.Count / 2]}ms  p90 {s[(int)(s.Count * 0.9)]}ms  min {s[0]}ms  max {s[^1]}ms";
}

const int Reps = 12;
foreach (var (name, socket, ifIdle) in new[] { ("scan", scan, false), ("live", live, true) })
{
    Console.WriteLine($"\n== {name} ==");
    foreach (var c in clips)
    {
        if (socket == scan && c.Pcm.Length / 32000.0 > 3.5) continue;
        var ms = new List<long>(); string text = ""; int busy = 0;
        for (int i = 0; i < Reps; i++)
        {
            var r = await Read(socket, c.Pcm, ifIdle, "");
            if (i >= 2) ms.Add(r.Ms);
            text = r.Text; busy += r.Busy;
        }
        Console.WriteLine($"  {c.Name,-30} {Stats(ms)}  busy-skips {busy}  trigger={(detector.Match(text) is not null ? "YES" : "no")}  \"{text}\"");
    }
}

// Contention: scan instance reading back to back while live reads are timed.
Console.WriteLine("\n== contention: scan loop running, live reads of 8s clip ==");
var cts = new CancellationTokenSource();
int scanReads = 0; var scanMs = new List<long>();
var loop = Task.Run(async () =>
{
    using var client = new SpeechClient(scan);
    while (!cts.IsCancellationRequested)
    {
        var sw = Stopwatch.StartNew();
        await client.TranscribeAsync(clips[0].Pcm, "", false);
        lock (scanMs) scanMs.Add(sw.ElapsedMilliseconds);
        Interlocked.Increment(ref scanReads);
    }
});
var liveMs = new List<long>();
var wall = Stopwatch.StartNew();
for (int i = 0; i < 12; i++) { var r = await Read(live, clips[4].Pcm, true, ""); liveMs.Add(r.Ms); await Task.Delay(300); }
cts.Cancel(); await loop;
Console.WriteLine($"  live 8s reads while scanning: {Stats(liveMs)}");
lock (scanMs) Console.WriteLine($"  scan 3s reads while live reads ran: {Stats(scanMs)}  throughput {scanReads / wall.Elapsed.TotalSeconds:F2} reads/s over {wall.Elapsed.TotalSeconds:F0}s");

// Scan-only throughput, nothing else from this client.
Console.WriteLine("\n== scan instance alone, back to back for 15s ==");
int n = 0; var alone = new List<long>(); var w2 = Stopwatch.StartNew();
using (var client = new SpeechClient(scan))
    while (w2.Elapsed < TimeSpan.FromSeconds(15)) { var sw = Stopwatch.StartNew(); await client.TranscribeAsync(clips[0].Pcm, "", false); alone.Add(sw.ElapsedMilliseconds); n++; }
Console.WriteLine($"  {Stats(alone)}  throughput {n / w2.Elapsed.TotalSeconds:F2} reads/s");
