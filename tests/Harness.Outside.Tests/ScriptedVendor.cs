using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Hosting;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Tests;

/// <summary>What the scripted vendor's program is asked to open a session with.</summary>
internal sealed record ScriptedOpen(string? Session, string Url, string Secret, string Instructions, IReadOnlyList<OptionSet> Options);

internal sealed record ScriptedRequest(long Id, string Method, ScriptedOpen Params)
{
    public string Jsonrpc => "2.0";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScriptedRequest))]
[JsonSerializable(typeof(AcpCall<ScriptedOpen>))]
internal sealed partial class ScriptedJson : JsonSerializerContext;

/// <summary>A vendor of the tests' own.</summary>
internal sealed class ScriptedVendor(int protocol = 2) : IVendor
{
    public int Protocol => protocol;
    public bool SeesResults => protocol > 1;
    public IReadOnlySet<string> Harmless { get; } = new HashSet<string> { "look_around" };
    public IReadOnlyList<string>? Forget(string session) => protocol > 1 ? null : ["forget", session];
    public string Id => "scripted";
    public string Name => "Scripted";
    public IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string> { ["model"] = "large" };
    public IReadOnlySet<string> Idle { get; } = new HashSet<string> { "mode" };
    public string Server => "scripted.example";
    public PictureBudget Picture { get; } = new(28, 2700);
    public VendorProgram Start(OutsideOptions options, string home) => new("scripted", [], new Dictionary<string, string>());

    public byte[] Open(long id, SessionWish wish) => JsonSerializer.SerializeToUtf8Bytes(
        new ScriptedRequest(id, "session/open", new ScriptedOpen(wish.Session, wish.Door.Url, wish.Door.Secret, wish.Instructions, wish.Options)), ScriptedJson.Default.ScriptedRequest);

    public VendorTrouble Read(VendorError error) => error.Code switch { -32000 => VendorTrouble.SignedOut, -32003 => VendorTrouble.OutOfUsage, _ => VendorTrouble.Other };
}

/// <summary>What a script does in a turn: it writes, and calls the tools it was lent by the door it was given.</summary>
internal sealed class Acting(ScriptedProgram program, string session, ScriptedOpen setup, string prompt)
{
    private static readonly HttpClient Http = new();
    private int _calls;

    public string Prompt => prompt;
    public string Instructions => setup.Instructions;
    public ScriptedOpen Setup => setup;

    public void Say(string text, string message = "m1") => program.Update(session,
        $$$"""{"sessionUpdate":"agent_message_chunk","messageId":"{{{message}}}","content":{"type":"text","text":{{{Quoted(text)}}}}}""");

    /// <summary>Tells of a call as a vendor does, whoever ran it.</summary>
    public void Tell(string id, string status) => program.Update(session, $$"""{"sessionUpdate":"tool_call_update","toolCallId":"{{id}}","status":"{{status}}","title":"{{id}}"}""");

    public async Task<DoorCalled> CallAsync(string tool, string arguments = "{}", CancellationToken cancellationToken = default)
    {
        var id = "v" + Interlocked.Increment(ref _calls);
        Tell(id, "pending");
        var said = await PostAsync($$$"""{"jsonrpc":"2.0","id":"{{{id}}}","method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""", setup.Secret, cancellationToken);
        var called = JsonSerializer.Deserialize(said.Body, DoorJson.Default.DoorAnswerOfDoorCalled)!.Result!;
        Tell(id, called.IsError ? "failed" : "completed");
        return called;
    }

    public async Task<(int Status, string Body)> PostAsync(string body, string secret, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, setup.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var answer = await Http.SendAsync(request, cancellationToken);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(cancellationToken));
    }

    private static string Quoted(string text) => "\"" + JsonEncodedText.Encode(text) + "\"";
}

/// <summary>
/// The vendor's program, played: it answers the few requests there are, and each message to it runs the script. Every run of it
/// is a new one, and its sessions outlive it, as a real one's do.
/// </summary>
internal sealed class ScriptedProgram : IVendorStarter
{
    private readonly ConcurrentDictionary<string, ScriptedOpen> _sessions = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _working = new();
    private Line? _line;
    private int _made;

    /// <summary>What it does with a message. What it answers is the error its turn ends with, as the protocol writes one, or null.</summary>
    public Func<Acting, CancellationToken, Task<string?>> Script { get; set; } = (acting, _) => { acting.Say("ok"); return Task.FromResult<string?>(null); };

    public bool SignedIn { get; set; } = true;

    /// <summary>It opens no session.</summary>
    public bool TooOld { get; set; }

    /// <summary>Whether its server is reached.</summary>
    public bool Reached { get; set; } = true;

    /// <summary>What it says of the allowance, once it has a session.</summary>
    public string Allowance { get; set; } = """{"pools":[]}""";

    /// <summary>What was set in open sessions, as version 1 has it.</summary>
    public ConcurrentQueue<string> Changed { get; } = new();

    /// <summary>The program run beside the one that speaks: it deletes a session.</summary>
    public Task<int> RunAsync(VendorProgram program, CancellationToken cancellationToken)
    {
        Deleted.Enqueue(string.Join(' ', program.Arguments));
        return Task.FromResult(0);
    }

    private readonly ConcurrentDictionary<string, long> _unanswered = new();
    private int _version;

    public Task<bool> ReachesAsync(string server, CancellationToken cancellationToken) => Task.FromResult(Reached);

    /// <summary>It does not stop when it is asked to.</summary>
    public bool Stubborn { get; set; }

    public int Starts { get; private set; }
    public int Ends { get; private set; }
    public ConcurrentQueue<string> Prompts { get; } = new();

    /// <summary>The sessions opened, in order: a new one as <c>new</c>, one taken up by its id.</summary>
    public ConcurrentQueue<string> Opened { get; } = new();
    public ConcurrentQueue<string> Deleted { get; } = new();

    public IVendorLine Start(VendorProgram program)
    {
        Starts++;
        return _line = new Line(this);
    }

    /// <summary>The program dies.</summary>
    public void Die() => _line!.End();

    /// <summary>Its sessions are gone, as after it was installed anew.</summary>
    public void Forget() => _sessions.Clear();

    public void Update(string session, string update) =>
        _line!.Out($$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{session}}}","update":{{{update}}}}}""");

    private void Take(byte[] message)
    {
        var head = JsonSerializer.Deserialize(message, AcpClientJsonContext.Default.AcpHead)!;
        void Answer(string result) => _line!.Out($$"""{"jsonrpc":"2.0","id":{{head.Id!.Value.Number}},"result":{{result}}}""");
        void Refuse(int code, string why) => _line!.Out($$$"""{"jsonrpc":"2.0","id":{{{head.Id!.Value.Number}}},"error":{"code":{{{code}}},"message":"{{{why}}}"}}""");
        switch (head.Method)
        {
            case "initialize":
                _version = Encoding.UTF8.GetString(message).Contains("\"protocolVersion\":1", StringComparison.Ordinal) ? 1 : 2;
                Answer($$"""{"protocolVersion":{{_version}}}""");
                break;
            case "auth/status" when _version == 1:
                Refuse(-32601, "Method not found");
                break;
            case "session/set_config_option":
                var change = JsonSerializer.Deserialize(message, VendorJson.Default.AcpCallOptionChange)!.Params;
                Changed.Enqueue(change.ConfigId + "=" + change.Value);
                Answer($$$"""{"configOptions":[{"id":"model","type":"select","category":"model","name":"Model","currentValue":"{{{change.Value}}}","options":[{"value":"large","name":"Large 2"},{"value":"small","name":"Small 1"}]}]}""");
                break;
            case "session/open" when TooOld:
                Refuse(-32603, "It is too old.");
                break;
            case "session/open" when _version == 1 && !SignedIn:
                Refuse(-32000, "Authentication required");
                break;
            case "auth/status":
                Answer(SignedIn ? """{"state":"authenticated","accounts":[{"label":"Scripted Pro","email":"una@example.com","active":true}]}""" : """{"state":"unauthenticated"}""");
                break;
            case "session/open":
                var setup = JsonSerializer.Deserialize(message, ScriptedJson.Default.AcpCallScriptedOpen)!.Params;
                if (setup.Session is { } old && !_sessions.ContainsKey(old))
                {
                    Refuse(-32002, "No such session.");
                    break;
                }

                var id = setup.Session ?? "s" + ++_made;
                _sessions[id] = setup;
                Opened.Enqueue(setup.Session ?? "new");
                if (_version == 1)
                {
                    Answer($$$"""{"sessionId":"{{{id}}}","configOptions":[{"id":"model","type":"select","category":"model","name":"Model","currentValue":"large","options":[{"value":"large","name":"Large 2"},{"value":"small","name":"Small 1"}]}]}""");
                    break;
                }

                var model = setup.Options.First(o => o.ConfigId == "model").Value;
                Answer($$$"""{"sessionId":"{{{id}}}","configOptions":[{"configId":"mode","type":"select","category":"mode","name":"Mode","currentValue":"ask","options":[]},{"configId":"quick","type":"boolean","category":"speed","name":"Quick","currentValue":false},{"configId":"model","type":"select","category":"model","name":"Model","currentValue":"{{{model}}}","options":[{"value":"large","name":"Large 2"},{"value":"small","name":"Small 1"}]},{"configId":"odd","type":"colour","currentValue":[1]}]}""");
                break;
            case "quota/status":
                Answer(_sessions.IsEmpty ? """{"pools":[]}""" : Allowance);
                break;
            case "session/prompt":
                var sent = JsonSerializer.Deserialize(message, VendorJson.Default.AcpCallPromptSent)!.Params;
                Prompts.Enqueue(string.Concat(sent.Prompt.Select(p => p.Text ?? $"[{p.MimeType}]")));
                if (_version == 1)
                {
                    // A message that comes while it works is taken in, and the one before is answered.
                    var works = _unanswered.TryGetValue(sent.SessionId, out var before);
                    _unanswered[sent.SessionId] = head.Id!.Value.Number;
                    if (works)
                        _line!.Out($$$"""{"jsonrpc":"2.0","id":{{{before}}},"result":{"stopReason":"end_turn"}}""");
                    else
                        _ = WorkAsync(sent.SessionId, sent.Prompt[0].Text!);
                    break;
                }

                Answer("""{"messageId":"u"}""");
                _ = WorkAsync(sent.SessionId, sent.Prompt[0].Text!);
                break;
            case "session/cancel":
                if (!Stubborn && _working.TryGetValue(JsonSerializer.Deserialize(message, VendorJson.Default.AcpCallOfSession)!.Params.SessionId, out var working))
                    working.Cancel();
                break;
            case "session/delete":
                var gone = JsonSerializer.Deserialize(message, VendorJson.Default.AcpCallOfSession)!.Params.SessionId;
                _sessions.TryRemove(gone, out _);
                Deleted.Enqueue(gone);
                Answer("{}");
                break;
        }
    }

    private async Task WorkAsync(string session, string prompt)
    {
        using var stop = _working[session] = new CancellationTokenSource();
        if (_version > 1)
            Update(session, """{"sessionUpdate":"state_update","state":"running"}""");
        string? error = null;
        var why = "end_turn";
        try
        {
            error = await Script(new Acting(this, session, _sessions[session], prompt), stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            why = "cancelled";
        }

        Update(session, """{"sessionUpdate":"something_new","of":[1,2]}""");
        Update(session, """{"sessionUpdate":"usage_update","used":1200,"size":200000}""");
        if (_version == 1)
        {
            _unanswered.TryRemove(session, out var last);
            _line!.Out(error is null ? $$$"""{"jsonrpc":"2.0","id":{{{last}}},"result":{"stopReason":"{{{why}}}"}}""" : $$"""{"jsonrpc":"2.0","id":{{last}},"error":{{error}}}""");
            return;
        }

        Update(session, $$"""{"sessionUpdate":"state_update","state":"idle","stopReason":"{{(error is null ? why : "error")}}"{{(error is null ? "" : ",\"error\":" + error)}}}""");
    }

    private sealed class Line(ScriptedProgram program) : IVendorLine
    {
        private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>();
        private int _over;

        public void Out(string line) => _out.Writer.TryWrite(Encoding.UTF8.GetBytes(line));

        public void End()
        {
            if (Interlocked.Exchange(ref _over, 1) == 1)
                return;
            program.Ends++;
            _out.Writer.TryComplete();
        }

        public Task SendAsync(byte[] message, CancellationToken cancellationToken)
        {
            if (_over == 1)
                throw new IOException("The program has ended.");
            program.Take(message);
            return Task.CompletedTask;
        }

        public async Task<byte[]?> NextAsync(CancellationToken cancellationToken) =>
            await _out.Reader.WaitToReadAsync(cancellationToken) && _out.Reader.TryRead(out var line) ? line : null;

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }
}
