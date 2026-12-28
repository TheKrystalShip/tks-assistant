using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>Two ends of one stream of bytes.</summary>
internal sealed class Duplex(Stream reads, Stream writes) : Stream
{
    /// <summary>A pair that is joined: what one writes the other reads.</summary>
    public static (Duplex, Duplex) Pair()
    {
        var (there, back) = (new Pipe(), new Pipe());
        return (new Duplex(back.Reader.AsStream(), there.Writer.AsStream()), new Duplex(there.Reader.AsStream(), back.Writer.AsStream()));
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => reads.ReadAsync(buffer, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => writes.WriteAsync(buffer, cancellationToken);
    public override Task FlushAsync(CancellationToken cancellationToken) => writes.FlushAsync(cancellationToken);
    public override void Flush() => writes.Flush();
    public override int Read(byte[] buffer, int offset, int count) => reads.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => writes.Write(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            writes.Dispose();
            reads.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>One connection the front opened to the harness, from the harness's end.</summary>
internal sealed class HarnessConnection(string agent, WebSocket socket)
{
    public string Agent { get; } = agent;

    /// <summary>Whose it was said to be.</summary>
    public AcpOpening? Opening { get; set; }

    /// <summary>Whether the front asked to be told what happens to the person.</summary>
    public bool Follows { get; set; }

    public Task TellAsync(PersonEvent happened) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(
        new AcpCall<PersonHappened>(AcpExtensions.Person, new PersonHappened { Event = happened }), AcpClientJsonContext.Default.AcpCallPersonHappened));

    public Task SendAsync(byte[] message) => socket.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>The harness ends it.</summary>
    public Task EndAsync() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
}

/// <summary>The harness's end of every connection the front opens: it answers as the harness does, and keeps what was asked.</summary>
internal sealed class HarnessConnections
{
    private readonly Lock _gate = new();
    private readonly List<HarnessConnection> _all = [];
    private readonly List<(string Agent, string Subject, AskAnswer Answer)> _answers = [];

    /// <summary>Whether there is a harness to reach.</summary>
    public bool Away { get; set; }

    /// <summary>What an answer to an ask is refused with; null takes it.</summary>
    public AcpError? RefusesAnswers { get; set; }

    public IReadOnlyList<HarnessConnection> All
    {
        get { lock (_gate) return [.. _all]; }
    }

    /// <summary>The connections that follow the person at the agent, in the order they were opened.</summary>
    public IReadOnlyList<HarnessConnection> Following(string agent, string subject) =>
        [.. All.Where(c => c.Follows && c.Agent == agent && c.Opening!.Subject == subject)];

    /// <summary>The answers to asks that were given, and whose.</summary>
    public IReadOnlyList<(string Agent, string Subject, AskAnswer Answer)> Answers
    {
        get { lock (_gate) return [.. _answers]; }
    }

    /// <summary>Tells the person's follower, once there is one.</summary>
    public async Task TellAsync(string agent, string subject, PersonEvent happened)
    {
        await Eventually.Holds(() => Following(agent, subject).Count > 0, $"the front follows {subject}");
        await Following(agent, subject)[^1].TellAsync(happened);
    }

    /// <summary>The front opens a connection.</summary>
    public Task<WebSocket> ConnectAsync(string agent, CancellationToken cancellationToken)
    {
        if (Away)
            throw new WebSocketException("There is no harness.");
        var (front, harness) = Duplex.Pair();
        var socket = WebSocket.CreateFromStream(harness, new WebSocketCreationOptions { IsServer = true });
        var connection = new HarnessConnection(agent, socket);
        lock (_gate)
            _all.Add(connection);
        _ = ServeAsync(connection, socket);
        return Task.FromResult(WebSocket.CreateFromStream(front, new WebSocketCreationOptions { IsServer = false }));
    }

    private async Task ServeAsync(HarnessConnection connection, WebSocket socket)
    {
        try
        {
            while (await WebSocketMessages.ReadAsync(socket, int.MaxValue, CancellationToken.None) is { } message)
            {
                if (message.Type == WebSocketMessageType.Binary)
                {
                    connection.Opening = JsonSerializer.Deserialize(message.Bytes, AgentContractsJsonContext.Default.AcpOpening);
                    continue;
                }

                var asked = JsonSerializer.Deserialize(message.Bytes, AcpClientJsonContext.Default.AcpHead)!;
                switch (asked.Method)
                {
                    case AcpExtensions.PersonFollow:
                        await connection.SendAsync(JsonSerializer.SerializeToUtf8Bytes(
                            new AcpAnswer<PersonStanding>(asked.Id, new PersonStanding()), AcpClientJsonContext.Default.AcpAnswerPersonStanding));
                        connection.Follows = true;
                        break;
                    case AcpExtensions.AskReply:
                        lock (_gate)
                            _answers.Add((connection.Agent, connection.Opening!.Subject, JsonSerializer.Deserialize(message.Bytes, AcpClientJsonContext.Default.AcpCallAskAnswer)!.Params));
                        await connection.SendAsync(Answer(asked.Id?.Number, RefusesAnswers));
                        break;
                    default:
                        await connection.SendAsync(Answer(asked.Id?.Number, null));
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    private static byte[] Answer(long? id, AcpError? error) => JsonSerializer.SerializeToUtf8Bytes(
        new AcpAnswer<AcpNothing>(id, error is null ? new AcpNothing() : null, error), AcpClientJsonContext.Default.AcpAnswerAcpNothing);
}
