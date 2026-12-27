using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using FluentAssertions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// An app at its harness, as far as a test needs one: it holds conversations over the Agent Client Protocol, and takes the calls its
/// turns make.
/// </summary>
internal sealed class AcpApp(LocalHarness harness, string plugin, string subject)
{
    private static readonly NativeJsonContext Json = NativeJsonContext.Default;

    private readonly List<string> _told = [];
    private readonly Dictionary<string, StringBuilder> _written = [];
    private readonly Dictionary<string, TurnEnd> _ended = [];
    private long? _connection;
    private int _lastId;

    /// <summary>How a turn ended: its reply as it is kept, its record in the history, and the reason.</summary>
    public sealed record TurnEnd(string Text, long RecordId, string? Reason);

    /// <summary>Every message told so far.</summary>
    public IReadOnlyList<string> Told => _told;

    private async Task<TReply> CallAsync<TCall, TReply>(string method, TCall call, JsonTypeInfo<TCall> request, JsonTypeInfo<TReply> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    /// <summary>Opens the connection, or says its opening again.</summary>
    public async Task OpenAsync(string? timeZone = null)
    {
        var first = _connection is null;
        // An app says what it knows and leaves the rest out, the person's name among it.
        var zone = timeZone is null ? "" : $$""" ,"timeZone":"{{timeZone}}" """;
        var again = _connection is null ? "" : $$""" ,"connection":{{_connection}} """;
        var opening = $$"""{"plugin":"{{plugin}}","opening":{"subject":"{{subject}}","surface":true,"source":"Pocket"{{zone}}}{{again}}}""";
        var opened = JsonSerializer.Deserialize(await NativeCalls.Dispatch(harness, "acp.open", opening), Json.AcpOpenReply)!;
        opened.Error.Should().BeNull();
        _connection = opened.Connection;
        if (first)
            (await RequestAsync("initialize", """{"protocolVersion":2}""")).Error.Should().BeNull();
    }

    public async Task CloseAsync() => await CallAsync("acp.close", new AcpCloseCall(_connection!.Value), Json.AcpCloseCall, Json.DoneReply);

    /// <summary>Asks for something, with its parameters as JSON, and waits for the answer.</summary>
    public async Task<Line> RequestAsync(string method, string parameters)
    {
        if (_connection is null)
            await OpenAsync();
        var id = ++_lastId;
        await SayAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""");
        return await UntilAsync(line => line.Method is null && line.Id == id);
    }

    public async Task SayAsync(string message) =>
        (await CallAsync("acp.send", new AcpSendCall(_connection!.Value, message), Json.AcpSendCall, Json.DoneReply)).Error.Should().BeNull();

    /// <summary>Sends a message, which opens a turn.</summary>
    /// <returns>The turn.</returns>
    public async Task<string> SendAsync(string conversation, string message, string prompt)
    {
        var answer = await RequestAsync(
            "session/prompt",
            $$"""{"sessionId":"{{conversation}}","idempotencyKey":"{{message}}","prompt":[{"type":"text","text":{{JsonSerializer.Serialize(prompt, NativeTestJson.Default.String)}}}]}""");
        answer.Error.Should().BeNull();
        answer.Result!.Meta!.Held.Should().BeNull();
        return answer.Result.Meta.TurnId!;
    }

    /// <summary>Has a turn told that something else began: work the app started, or a voice session.</summary>
    public async Task FollowAsync(string conversation, string turnId) =>
        (await RequestAsync("session/resume", $$$"""{"sessionId":"{{{conversation}}}","_meta":{"thekrystalship.com/turnId":"{{{turnId}}}"}}""")).Error.Should().BeNull();

    /// <summary>Starts the turn of an input that waits, and follows it.</summary>
    public async Task<string> StartAsync(QueuedWork work)
    {
        var started = await CallAsync("work.start", new StartWorkCall(plugin, work), Json.StartWorkCall, Json.StartWorkReply);
        started.Error.Should().BeNull();
        await FollowAsync(work.ConversationId, started.TurnId!);
        return started.TurnId!;
    }

    /// <summary>Waits for the turn's end.</summary>
    public async Task<TurnEnd> EndAsync(string turnId)
    {
        while (!_ended.ContainsKey(turnId))
            await UntilAsync(_ => _ended.ContainsKey(turnId));
        return _ended[turnId];
    }

    /// <summary>The next call a turn makes to the app.</summary>
    public async Task<HostCall> NextCallAsync()
    {
        var reply = await CallAsync("calls.next", new CallsCall(plugin, 20000), Json.CallsCall, Json.CallsReply);
        reply.Error.Should().BeNull();
        return reply.Calls.Should().ContainSingle().Subject;
    }

    public async Task AnswerAsync(HostCall call, string text) =>
        (await CallAsync("tools.answer", new AnswerToolCall(plugin, call.TurnId, call.CallId, new ToolResultPost { Text = text }), Json.AnswerToolCall, Json.DoneReply))
            .Error.Should().BeNull();

    /// <summary>Reads what is told until a message is as it should be.</summary>
    public async Task<Line> UntilAsync(Func<Line, bool> wanted)
    {
        while (true)
        {
            var next = await CallAsync("acp.next", new AcpNextCall(_connection!.Value, 20000), Json.AcpNextCall, Json.AcpNextReply);
            (next.Error, next.Ended).Should().Be((null, false));
            next.Messages.Should().NotBeEmpty("something more is to be told");
            Line? found = null;
            foreach (var message in next.Messages!)
            {
                _told.Add(message);
                var line = JsonSerializer.Deserialize(message, NativeTestJson.Default.Line)!;
                Keep(line);
                if (wanted(line))
                    found ??= line;
            }

            if (found is not null)
                return found;
        }
    }

    private void Keep(Line line)
    {
        switch (line.Params?.Update)
        {
            case Written { Content.Text: { } text } written:
                (_written.TryGetValue(written.MessageId, out var reply) ? reply : _written[written.MessageId] = new StringBuilder()).Append(text);
                break;
            case Rewritten rewritten:
                _written.Remove(rewritten.MessageId);
                break;
            case State { Now: "idle", Meta: { TurnId: { } turnId } meta } ended:
                _ended[turnId] = new TurnEnd(
                    meta.Turn?.Text ?? (_written.TryGetValue($"{turnId}/reply", out var whole) ? whole.ToString() : ""), meta.Turn?.RecordId ?? 0, ended.StopReason);
                break;
        }
    }

    // ---- what is read of a message --------------------------------------------------------------

    public sealed record Line(long? Id, string? Method, Saying? Params, Answered? Result, Refused? Error);

    public sealed record Saying(string? SessionId, Update? Update, [property: JsonPropertyName("_meta")] Beside? Meta);

    public sealed record Answered([property: JsonPropertyName("_meta")] Beside? Meta);

    public sealed record Refused(int Code, string Message);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "sessionUpdate", IgnoreUnrecognizedTypeDiscriminators = true)]
    [JsonDerivedType(typeof(Written), "agent_message_chunk")]
    [JsonDerivedType(typeof(Rewritten), "agent_message")]
    [JsonDerivedType(typeof(State), "state_update")]
    public record Update;

    public sealed record Written(string MessageId, Words Content) : Update;

    public sealed record Rewritten(string MessageId) : Update;

    public sealed record State(
        [property: JsonPropertyName("state")] string Now, string? StopReason, [property: JsonPropertyName("_meta")] Beside? Meta) : Update;

    public sealed record Words(string? Text);

    public sealed record Beside
    {
        [JsonPropertyName("thekrystalship.com/turnId")]
        public string? TurnId { get; init; }

        [JsonPropertyName("thekrystalship.com/held")]
        public bool? Held { get; init; }

        [JsonPropertyName("thekrystalship.com/turn")]
        public Turned? Turn { get; init; }

        [JsonPropertyName("thekrystalship.com/ask")]
        public Asked? Ask { get; init; }
    }

    public sealed record Turned(long? RecordId, string? Text);

    public sealed record Asked(PermissionRequest Request);
}
