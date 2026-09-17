using System.Collections.Concurrent;
using System.Diagnostics;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TheKrystalShip.Discord.Voice;
using TheKrystalShip.Speech;

// Two-bot chime test. DEVICE (kgsm-bot account) runs the Discord.Voice pipeline against a speech
// socket. PERSON (moviebot account) speaks synthesised sentences into the channel and records what
// DEVICE sends back, exactly as Discord delivers it. Usage and gotchas: ../README.md.

const ulong GuildId = 385730677141929985;
string SpeechSocket = Environment.GetEnvironmentVariable("SPEECH_SOCKET") ?? "/run/kgsm-speech/speech.sock";

var clock = Stopwatch.StartNew();
double Now() => clock.Elapsed.TotalMilliseconds;

string lib = args.Length > 0 ? args[0] : "?";
string channelArg = args.Length > 1 ? args[1] : "";
int reps = args.Length > 2 ? int.Parse(args[2]) : 5;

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
builder.Services.AddDiscordVoice();
using IHost host = builder.Build();
await host.StartAsync();

IVoiceSessions sessions = host.Services.GetRequiredService<IVoiceSessions>();

// warm the recogniser with speech so neither encoder nor decoder is cold
byte[] Down(byte[] mono24k) => PcmDownsampler.ToMono16k(PcmUpsampler.ToStereo48k(mono24k));

async Task<byte[]> Say(string text)
{
    using var voice = new SpeechClient("/run/kgsm-speech/speech.sock");
    byte[]? a = await voice.SynthesizeAsync(text);
    if (a is null) throw new("synthesis failed: " + text);
    return Trim(a);
}

byte[] trigger = await Say("Hey assistant,");
byte[] request = await Say("is the factorio server running right now?");
byte[] gap = new byte[(int)(0.12 * 24000) * 2];
// lead-in, so the start of a talk spurt lost in transit is silence rather than the trigger
byte[] leadIn = new byte[(int)(0.2 * 24000) * 2];
trigger = [.. leadIn, .. trigger];
byte[] sentence = [.. trigger, .. gap, .. request];
double triggerEndMs = trigger.Length / 2 / 24.0;
byte[] shortSentence = [.. trigger, .. gap, .. await Say("pause it.")];
Console.WriteLine($"short sentence {shortSentence.Length / 2 / 24.0:F0}ms");
Console.WriteLine($"trigger {triggerEndMs:F0}ms, sentence {sentence.Length / 2 / 24.0:F0}ms");

(var warm, _) = await speechClient.TranscribeAsync(Down(sentence), "", false);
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
    Console.WriteLine($"recording stream for {user}");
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

// reference envelope of the chime
double[] reference = Envelope(VoiceChimes.Pcm(VoiceChime.Listening));
double refPeak = reference.Max();
double threshold = refPeak * 0.05;
int refAudible = reference.Count(r => r > threshold);
Console.WriteLine($"reference chime: {reference.Length} frames, {refAudible} audible");

var results = new List<string>();

async Task Trial(string name, byte[] audio24k, double triggerEnd, Func<Task>? occupy)
{
    events.Clear();
    frames.Clear();
    byte[] pcm = PcmUpsampler.ToStereo48k(audio24k);
    // no trailing audio: a person who stops talking stops sending frames
    double t0 = Now();
    Task writing = Task.Run(async () =>
    {
        await mouth.WriteAsync(pcm);
        await mouth.FlushAsync();
    });
    if (occupy is not null) _ = Task.Run(async () => { await Task.Delay(1250); await occupy(); });
    await writing;
    await Task.Delay(4000);
    foreach (var g in pumping.Keys.Count > 0 ? frames.Where(f => f.At >= t0).GroupBy(f => f.User) : [])
        events.Enqueue((t0, $"[harness] frames from {g.Key}: {g.Count()}, loud {g.Count(f => f.Rms > threshold)}"));

    // group DEVICE's loud frames into bursts
    ulong deviceId = device.CurrentUser.Id;
    var loud = frames.Where(f => f.User == deviceId && f.At >= t0).OrderBy(f => f.At).ToList();
    var bursts = new List<List<(double At, ulong User, double Rms)>>();
    foreach (var f in loud)
    {
        if (f.Rms <= threshold) continue;
        if (bursts.Count == 0 || f.At - bursts[^1][^1].At > 300) bursts.Add([]);
        bursts[^1].Add(f);
    }

    string chime;
    if (bursts.Count == 0) chime = "NO CHIME";
    else
    {
        var b = bursts[0];
        // align received envelope to reference to find missing leading frames
        int first = loud.IndexOf(b[0]);
        double[] recv = loud.Skip(first).Take(reference.Length).Select(f => f.Rms).ToArray();
        (int lag, double score) = Align(reference, recv);
        chime = $"onset {b[0].At - t0 - triggerEnd,6:F0}ms after trigger end, audible {b.Count}/{refAudible} frames, "
              + $"leading frames missing {lag}, bursts {bursts.Count}";
    }
    var log = events.Where(e => e.At >= t0).Select(e => $"      {e.At - t0,7:F0}ms {e.Line}").ToList();
    string line = $"{name}: {chime}";
    results.Add(line);
    Console.WriteLine(line);
    foreach (var l in log) Console.WriteLine(l);
    await Task.Delay(name.StartsWith("alone") ? 12000 : 4000);
}

async Task Occupy()
{
    // another speaker's sentences, read back to back, holding the recogniser
    var client = new SpeechClient(SpeechSocket);
    byte[] other = Down([.. request, .. gap, .. request, .. gap, .. request]);
    double s = Now();
    for (int i = 0; i < 4; i++) await client.TranscribeAsync(other, "", false);
    events.Enqueue((s, $"[harness] recogniser held {Now() - s:F0}ms from here"));
}

for (int i = 1; i <= reps; i++) await Trial($"one-breath #{i}", sentence, triggerEndMs, null);
for (int i = 1; i <= reps; i++) await Trial($"short #{i}", shortSentence, triggerEndMs, null);
for (int i = 1; i <= reps; i++) await Trial($"busy #{i}", sentence, triggerEndMs, Occupy);
for (int i = 1; i <= Math.Max(2, reps / 2); i++) await Trial($"alone #{i}", trigger, triggerEndMs, null);

Console.WriteLine($"\n==== {lib} ====");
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

static (int Lag, double Score) Align(double[] reference, double[] received)
{
    int best = 0; double bestScore = double.MinValue;
    for (int lag = 0; lag < 30; lag++)
    {
        double dot = 0, a = 0, b = 0;
        for (int i = 0; i < received.Length && i + lag < reference.Length; i++)
        {
            dot += reference[i + lag] * received[i]; a += reference[i + lag] * reference[i + lag]; b += received[i] * received[i];
        }
        double score = a > 0 && b > 0 ? dot / Math.Sqrt(a * b) : 0;
        if (score > bestScore) { bestScore = score; best = lag; }
    }
    return (best, bestScore);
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
        return o == SpeechProtocol.Outcome.Done ? SpokenTranscript.Clean(t) : null;
    }

    public async Task<IdleReading> TranscribeIfIdleAsync(VoiceUtterance u, CancellationToken ct = default)
    {
        var (o, t) = await client.TranscribeAsync(u.Audio, "", true, ct);
        Harness.Note(o == SpeechProtocol.Outcome.Busy ? $"early read of {u.Duration.TotalMilliseconds:F0}ms: BUSY" : $"early read of {u.Duration.TotalMilliseconds:F0}ms: \"{t.Trim()}\"");
        return o == SpeechProtocol.Outcome.Busy ? IdleReading.Busy
            : IdleReading.Of(o == SpeechProtocol.Outcome.Done ? SpokenTranscript.Clean(t) : null);
    }
}

static class Harness
{
    public static Action<string> Note = _ => { };
}

sealed class Handler(ConcurrentQueue<(double, string)> events, Func<double> now) : IVoiceCommandHandler
{
    public ValueTask HandleAsync(VoiceCommand command, CancellationToken ct = default)
    {
        events.Enqueue((now(), $"[handler] command \"{command.Text}\""));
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
