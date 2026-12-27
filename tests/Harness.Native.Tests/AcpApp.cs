using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using FluentAssertions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// An app at its harness, as far as a test needs one: it holds conversations over the Agent Client Protocol, and takes the calls its
/// turns make.
/// </summary>
internal sealed class AcpApp(LocalHarness harness, string plugin, string subject)
{
    private static readonly NativeJsonContext Json = NativeJsonContext.Default;

    private readonly Queue<string> _next = [];
    private readonly Dictionary<string, string> _conversations = [];
    private long? _connection;
    private int _lastId = 1000;
    private AcpSurface? _surface;

    /// <summary>How a turn ended: its reply as it is kept, its record in the history, and the reason.</summary>
    public sealed record TurnEnd(string Text, long RecordId, string? Reason);

    private async Task<TReply> CallAsync<TCall, TReply>(string method, TCall call, JsonTypeInfo<TCall> request, JsonTypeInfo<TReply> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    /// <summary>What the app is told and may ask, its connection opened at first use.</summary>
    public async Task<AcpSurface> SurfaceAsync()
    {
        if (_surface is null)
            await OpenAsync();
        return _surface!;
    }

    /// <summary>Opens the connection, or says its opening again.</summary>
    public async Task OpenAsync(string? timeZone = null)
    {
        // An app says what it knows and leaves the rest out, the person's name among it.
        var zone = timeZone is null ? "" : $$""" ,"timeZone":"{{timeZone}}" """;
        var again = _connection is null ? "" : $$""" ,"connection":{{_connection}} """;
        var opening = $$"""{"plugin":"{{plugin}}","opening":{"subject":"{{subject}}","surface":true,"source":"Pocket"{{zone}}}{{again}}}""";
        var opened = JsonSerializer.Deserialize(await NativeCalls.Dispatch(harness, "acp.open", opening), Json.AcpOpenReply)!;
        opened.Error.Should().BeNull();
        _connection = opened.Connection;
        if (_surface is not null)
            return;
        _surface = new AcpSurface(new AcpClient(SayAsync, NextAsync));
        await _surface.Client.HelloAsync("test", CancellationToken.None);
    }

    private async Task SayAsync(byte[] message, CancellationToken cancellationToken) =>
        (await CallAsync("acp.send", new AcpSendCall(_connection!.Value, Encoding.UTF8.GetString(message)), Json.AcpSendCall, Json.DoneReply)).Error.Should().BeNull();

    private async Task<byte[]?> NextAsync(CancellationToken cancellationToken)
    {
        while (_next.Count == 0)
        {
            var told = await CallAsync("acp.next", new AcpNextCall(_connection!.Value, 20000), Json.AcpNextCall, Json.AcpNextReply);
            foreach (var message in told.Messages ?? [])
                _next.Enqueue(message);
            if (_next.Count == 0 && (told.Ended || told.Error is not null))
                return null;
        }

        return Encoding.UTF8.GetBytes(_next.Dequeue());
    }

    public async Task CloseAsync()
    {
        await CallAsync("acp.close", new AcpCloseCall(_connection!.Value), Json.AcpCloseCall, Json.DoneReply);
        await _surface!.Over.WaitAsync(Eventually.Ceiling);
    }

    /// <summary>Asks for something, with its parameters as JSON, and gives the answer as it was written.</summary>
    public async Task<string> RequestAsync(string method, string parameters)
    {
        var (surface, id) = (await SurfaceAsync(), ++_lastId);
        var request = $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""";
        return Encoding.UTF8.GetString(await surface.Client.AskRawAsync(Encoding.UTF8.GetBytes(request), id, CancellationToken.None));
    }

    /// <summary>Sends a message, which opens a turn.</summary>
    /// <returns>The turn.</returns>
    public async Task<string> SendAsync(string conversation, string message, string prompt)
    {
        var sent = await (await SurfaceAsync()).SendAsync(conversation, prompt, CancellationToken.None, message);
        sent.Held.Should().BeFalse();
        _conversations[sent.TurnId!] = conversation;
        return sent.TurnId!;
    }

    /// <summary>Has a turn told that something else began: work the app started, or a voice session.</summary>
    public async Task FollowAsync(string conversation, string turnId)
    {
        await (await SurfaceAsync()).ShowAsync(conversation, turnId, CancellationToken.None);
        _conversations[turnId] = conversation;
    }

    /// <summary>Starts the turn of an input that waits, and follows it.</summary>
    public async Task<string> StartAsync(QueuedWork work)
    {
        var started = await CallAsync("work.start", new StartWorkCall(plugin, work), Json.StartWorkCall, Json.StartWorkReply);
        started.Error.Should().BeNull();
        await FollowAsync(work.ConversationId, started.TurnId!);
        return started.TurnId!;
    }

    /// <summary>The turn once <paramref name="holds"/>.</summary>
    public async Task<AcpToldTurn> UntilAsync(string turnId, Func<AcpToldTurn, bool> holds)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        return await (await SurfaceAsync()).Turn(turnId, _conversations[turnId]).UntilAsync(holds, ceiling.Token);
    }

    /// <summary>Waits for the turn's end.</summary>
    public async Task<TurnEnd> EndAsync(string turnId)
    {
        var told = await UntilAsync(turnId, t => t.StopReason is not null);
        return new TurnEnd(told.Reply, told.End.RecordId ?? 0, told.StopReason);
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
}
