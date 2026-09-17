using System.Collections.Concurrent;
using System.Diagnostics;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TheKrystalShip.Discord.Voice;
using TheKrystalShip.Speech;

// Two-bot voice test. DEVICE (kgsm-bot account) runs the Discord.Voice pipeline against a speech
// socket. PERSON (moviebot account) talks into the channel without pausing, as an open microphone does,
// and records what DEVICE sends back exactly as Discord delivers it. Usage and gotchas: ../README.md.

const ulong GuildId = 385730677141929985;
string SpeechSocket = Environment.GetEnvironmentVariable("SPEECH_SOCKET") ?? "/run/kgsm-speech/speech.sock";

var clock = Stopwatch.StartNew();
double Now() => clock.Elapsed.TotalMilliseconds;

string channelArg = args.Length > 1 ? args[1] : "";
int reps = args.Length > 2 ? int.Parse(args[2]) : 3;
string only = args.Length > 3 ? args[3] : "";

string deviceToken = Environment.GetEnvironmentVariable("DEVICE_TOKEN") ?? throw new("DEVICE_TOKEN");
string personToken = Environment.GetEnvironmentVariable("PERSON_TOKEN") ?? throw new("PERSON_TOKEN");

var events = new ConcurrentQueue<(double At, string Line)>();
Harness.Note = m => events.Enqueue((Now(), "[recogniser] " + m));

DiscordSocketConfig Config() => new()
{
    GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates,
    EnableVoiceDaveEncryption = true,
    LogLevel = LogSeverity.Warning,
};

var device = new DiscordSocketClient(Config());
var person = new DiscordSocketClient(Config());
device.Log += m => { Console.WriteLine($"[device] {m}"); return Task.CompletedTask; };
person.Log += m => { Console.WriteLine($"[person] {m}"); return Task.CompletedTask; };

async Task LoginAsync(DiscordSocketClient c, string token)
{
    var ready = new TaskCompletionSource();
    c.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
    await c.LoginAsync(TokenType.Bot, token);
    await c.StartAsync();
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
}

await Task.WhenAll(LoginAsync(device, deviceToken), LoginAsync(person, personToken));

SocketGuild pguild = person.GetGuild(GuildId);
foreach (var vc in pguild.VoiceChannels.OrderBy(v => v.Position))
    Console.WriteLine($"voice channel {vc.Id} \"{vc.Name}\" users: {string.Join(", ", vc.ConnectedUsers.Select(u => u.Username))}");

if (channelArg.Length == 0)
{
    await device.StopAsync(); await person.StopAsync();
    return;
}

ulong channelId = ulong.Parse(channelArg);
if (pguild.GetVoiceChannel(channelId).ConnectedUsers.Count > 0)
    throw new InvalidOperationException("channel is not empty");

// ---- DEVICE host -------------------------------------------------------------------------------
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("TheKrystalShip", LogLevel.Debug);
builder.Logging.AddProvider(new CaptureProvider((cat, line) =>
{
    events.Enqueue((Now(), $"{cat.Split('.').Last()}: {line}"));
}));

builder.Services.AddSingleton(device);
builder.Services.AddOptions<DiscordVoiceOptions>().Configure(o =>
{
    o.Enabled = true;
    o.Triggers = "hey assistant";
    o.LeaveWhenAlone = false;
    o.Speak = true;
    o.Interruptible = true;
    o.Chimes = true;
    o.LogTranscripts = true;
});
var speechClient = new SpeechClient(SpeechSocket);
builder.Services.AddSingleton(speechClient);
builder.Services.AddSingleton<ISpeechEngine, Engine>();
builder.Services.AddSingleton<ISpeechToText, Recogniser>();
builder.Services.AddSingleton<IVoiceCommandHandler>(new Handler(events, Now));
builder.Services.AddSingleton<IVoiceCommandCompleteness, Verbs>();
builder.Services.AddDiscordVoice();
using IHost host = builder.Build();
await host.StartAsync();

IVoiceSessions sessions = host.Services.GetRequiredService<IVoiceSessions>();
IVoiceTally tally = host.Services.GetRequiredService<IVoiceTally>();

byte[] Down(byte[] mono24k) => PcmDownsampler.ToMono16k(PcmUpsampler.ToStereo48k(mono24k));

async Task<byte[]> Say(string text)
{
    using var voice = new SpeechClient("/run/kgsm-speech/speech.sock");
    byte[]? a = await voice.SynthesizeAsync(text);
    if (a is null) throw new("synthesis failed: " + text);
    return Trim(a);
}

// Silence between clips is written as zeros: an open microphone keeps sending frames.
byte[] Pause(double seconds) => new byte[(int)(seconds * 24000) * 2];

byte[] chat1 = await Say("So anyway I was telling him about the thing at work yesterday and he just laughed at me.");
byte[] chat2 = await Say("Did you see the part where the ship turned around, I honestly thought they were all going to die.");
byte[] chat3 = await Say("I think the best bit was when they figured out the fuel problem, that was so clever.");
byte[] trigger = await Say("Hey assistant,");
byte[] pauseIt = await Say("pause it.");
byte[] request = await Say("is the factorio server running right now?");

// Each scenario: its audio, and where in it the trigger ends (negative when there is none).
var scenarios = new List<(string Name, byte[] Audio, double TriggerEndMs, bool Occupy)>();
void Add(string name, bool occupy, params byte[][] parts)
{
    byte[] audio = [.. Pause(0.2), .. parts.SelectMany(p => p)];
    int at = 0; double triggerEnd = -1; int offset = Pause(0.2).Length;
    foreach (byte[] p in parts) { if (ReferenceEquals(p, trigger)) triggerEnd = (offset + at + p.Length) / 2 / 24.0; at += p.Length; }
    scenarios.Add((name, audio, triggerEnd, occupy));
}

// The 16:09 incident: the trigger five seconds into talk that never stops, then more talk.
Add("mid-talk", false, chat1, Pause(0.15), trigger, Pause(0.1), pauseIt, Pause(0.15), chat2, Pause(0.15), chat3);
Add("one-breath", false, chat1, Pause(0.15), trigger, Pause(0.1), request);
Add("no-trigger", false, chat1, Pause(0.15), chat2, Pause(0.15), chat3, Pause(0.15), chat1);
Add("bare-then-request", false, trigger, Pause(1.5), request);
Add("busy", true, chat1, Pause(0.15), trigger, Pause(0.1), pauseIt, Pause(0.15), chat2);

(var warm, _) = await speechClient.TranscribeAsync(Down([.. trigger, .. request]), "", false);
Console.WriteLine($"warm-up: {warm}");

// ---- join -----------------------------------------------------------------------------------------
var joined = await sessions.JoinAsync(GuildId, channelId);
if (joined.IsFailure) throw new(joined.Error);
IAudioClient paudio = await pguild.GetVoiceChannel(channelId).ConnectAsync(selfDeaf: false, selfMute: false);
Console.WriteLine("both joined");

var frames = new ConcurrentQueue<(double At, ulong User, double Rms)>();
var pumping = new ConcurrentDictionary<AudioInStream, bool>(ReferenceEqualityComparer.Instance);
void Pump(ulong user, AudioInStream s)
{
    if (!pumping.TryAdd(s, true)) return;
    _ = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                RTPFrame f = await s.ReadFrameAsync(CancellationToken.None);
                frames.Enqueue((Now(), user, Rms(f.Payload)));
            }
        }
        catch (Exception ex) { Console.WriteLine($"pump {user} ended: {ex.GetType().Name}"); }
    });
}
paudio.StreamCreated += (u, s) => { Pump(u, s); return Task.CompletedTask; };
foreach (var (u, s) in paudio.GetStreams()) Pump(u, s);

using AudioOutStream mouth = paudio.CreatePCMStream(AudioApplication.Voice, bufferMillis: 100);
await Task.Delay(5000);

double[] reference = Envelope(VoiceChimes.Pcm(VoiceChime.Listening));
double threshold = reference.Max() * 0.05;

var results = new List<string>();

async Task Trial(string name, byte[] audio24k, double triggerEnd, bool occupy)
{
    events.Clear();
    frames.Clear();
    VoiceCounts before = tally.Read();
    byte[] pcm = PcmUpsampler.ToStereo48k(audio24k);
    double spokenMs = audio24k.Length / 2 / 24.0;

    double t0 = Now();
    Task writing = Task.Run(async () =>
    {
        await mouth.WriteAsync(pcm);
        await mouth.FlushAsync();
    });
    if (occupy) _ = Task.Run(async () => { await Task.Delay(Math.Max(0, (int)triggerEnd - 1500)); await Occupy(); });
    await writing;
    await Task.Delay(4000);

    ulong deviceId = device.CurrentUser.Id;
    var loud = frames.Where(f => f.User == deviceId && f.At >= t0 && f.Rms > threshold).OrderBy(f => f.At).ToList();
    var bursts = new List<List<(double At, ulong User, double Rms)>>();
    foreach (var f in loud)
    {
        if (bursts.Count == 0 || f.At - bursts[^1][^1].At > 300) bursts.Add([]);
        bursts[^1].Add(f);
    }

    double zero = triggerEnd >= 0 ? triggerEnd : 0;
    string tones = bursts.Count == 0
        ? "no tone"
        : string.Join(", ", bursts.Select(b => $"tone at {b[0].At - t0 - zero:+0;-0}ms ({b.Count} frames)"));
    var commands = events.Where(e => e.At >= t0 && e.Line.StartsWith("[handler]"))
        .Select(e => $"{e.Line[10..]} at {e.At - t0 - zero:+0;-0}ms").ToList();
    int cut = events.Count(e => e.At >= t0 && e.Line.Contains("stopped part-way"));
    VoiceCounts after = tally.Read();

    string line = $"{name}: spoke {spokenMs:F0}ms, trigger ends {(triggerEnd >= 0 ? $"{triggerEnd:F0}ms" : "never")}; "
        + $"{tones}; {(commands.Count == 0 ? "no command" : string.Join("; ", commands))}; tone cut {cut}; "
        + $"scans {after.Scanned - before.Scanned} busy {after.ScanBusy - before.ScanBusy} "
        + $"early {after.CompletedEarly - before.CompletedEarly}";
    results.Add(line);
    Console.WriteLine(line);
    foreach (var e in events.Where(e => e.At >= t0))
        Console.WriteLine($"      {e.At - t0,7:F0}ms {e.Line}");
    await Task.Delay(3000);
}

async Task Occupy()
{
    // another speaker's commands, read back to back, holding the recogniser
    var client = new SpeechClient(SpeechSocket);
    byte[] other = Down([.. request, .. Pause(0.1), .. request, .. Pause(0.1), .. request]);
    double s = Now();
    for (int i = 0; i < 4; i++) await client.TranscribeAsync(other, "", false);
    events.Enqueue((s, $"[harness] recogniser held {Now() - s:F0}ms from here"));
}

for (int i = 1; i <= reps; i++)
    foreach (var s in scenarios.Where(s => only.Length == 0 || s.Name == only))
        await Trial($"{s.Name} #{i}", s.Audio, s.TriggerEndMs, s.Occupy);

Console.WriteLine("\n==== results ====");
foreach (var r in results) Console.WriteLine(r);

await paudio.StopAsync();
await pguild.GetVoiceChannel(channelId).DisconnectAsync();
await sessions.LeaveAsync(GuildId);
await host.StopAsync();
await device.StopAsync();
await person.StopAsync();

// ---- helpers --------------------------------------------------------------------------------------
static byte[] Trim(byte[] mono24k)
{
    int n = mono24k.Length / 2, first = 0, last = n - 1;
    short S(int i) => (short)(mono24k[2 * i] | (mono24k[2 * i + 1] << 8));
    while (first < n && Math.Abs((int)S(first)) < 400) first++;
    while (last > first && Math.Abs((int)S(last)) < 400) last--;
    return mono24k[(2 * first)..(2 * (last + 1))];
}

static double Rms(byte[] stereo48k)
{
    if (stereo48k.Length < 4) return 0;
    double sum = 0; int n = stereo48k.Length / 2;
    for (int i = 0; i < n; i++) { short v = (short)(stereo48k[2 * i] | (stereo48k[2 * i + 1] << 8)); sum += (double)v * v; }
    return Math.Sqrt(sum / n);
}

static double[] Envelope(byte[] stereo48k)
{
    var list = new List<double>();
    for (int at = 0; at + 3840 <= stereo48k.Length; at += 3840) list.Add(Rms(stereo48k[at..(at + 3840)]));
    return [.. list];
}

sealed class Engine(SpeechClient client) : ISpeechEngine
{
    public void Wake() => client.Wake();
}

sealed class Recogniser(SpeechClient client) : ISpeechToText
{
    public bool IsAvailable => client.IsProvisioned;

    public async Task<string?> TranscribeAsync(VoiceUtterance u, CancellationToken ct = default)
    {
        var (o, t) = await client.TranscribeAsync(u.Audio, "", false, ct);
        Harness.Note($"{(u.Partial ? "completion" : "command")} read of {u.Duration.TotalMilliseconds:F0}ms: \"{t.Trim()}\"");
        return o == SpeechProtocol.Outcome.Done ? SpokenTranscript.Clean(t) : null;
    }

    public async Task<VoiceScan> ScanAsync(VoiceUtterance u, CancellationToken ct = default)
    {
        var (o, scan) = await client.ScanAsync(u.Audio, ct);
        if (o == SpeechProtocol.Outcome.Busy) return VoiceScan.Busy;
        if (o != SpeechProtocol.Outcome.Done) { Harness.Note($"scan {o}"); return VoiceScan.Failed; }
        Harness.Note($"scan of {u.Duration.TotalMilliseconds:F0}ms: \"{scan.Text.Trim()}\"");
        return VoiceScan.Of(scan);
    }
}

sealed class Verbs : IVoiceCommandCompleteness
{
    public bool IsComplete(string request) =>
        request.Trim(' ', '.', ',', '!').ToLowerInvariant() is "pause it" or "pause" or "resume";
}

static class Harness
{
    public static Action<string> Note = _ => { };
}

sealed class Handler(ConcurrentQueue<(double, string)> events, Func<double> now) : IVoiceCommandHandler
{
    public ValueTask HandleAsync(VoiceCommand command, CancellationToken ct = default)
    {
        events.Enqueue((now(), $"[handler] \"{command.Text}\""));
        return ValueTask.CompletedTask;
    }
}

sealed class CaptureProvider(Action<string, string> sink) : ILoggerProvider
{
    public ILogger CreateLogger(string category) => new Capture(category, sink);
    public void Dispose() { }

    sealed class Capture(string category, Action<string, string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> fmt)
        {
            string m = fmt(state, ex);
            if (m.Contains("Decrypt") || m.Contains("Encrypt")) return;
            sink(category, m);
        }
    }
}
