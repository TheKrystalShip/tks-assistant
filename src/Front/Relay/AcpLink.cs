using System.Net.WebSockets;
using System.Threading.Channels;

using TheKrystalShip.Acp;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// The messages between one page and one person's agent, over one websocket after another. Each side counts what it was given,
/// and a page that comes back says its count: what it missed is sent again, and it sends again what never arrived. The agent
/// knows nothing of a socket that broke.
/// </summary>
internal sealed class AcpLink : IMessageLink
{
    /// <summary>How much is kept of what was sent, for a page that comes back. A page further behind than this begins anew.</summary>
    public const int KeptBytes = 8 * 1024 * 1024;

    /// <summary>The largest message a page sends. Files do not travel here.</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _ended = new();
    private readonly SemaphoreSlim _more = new(0, 1);
    private readonly Channel<byte[]> _incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true });
    private readonly List<byte[]> _kept = [];
    private long _keptBytes;
    private long _sent;
    private long _received;
    private (CancellationTokenSource Cut, Task Served)? _socket;

    /// <summary>Cancelled once the link is over, and with it all that its agent does for the page. Its turns go on at the harness.</summary>
    public CancellationToken Ended => _ended.Token;

    /// <summary>Whether a socket carries it now.</summary>
    public bool Attached => _socket is not null;

    // ---- the agent's side ---------------------------------------------------------------------

    public async ValueTask<byte[]?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public void Write(byte[] message)
    {
        lock (_gate)
        {
            _kept.Add(message);
            _keptBytes += message.Length;
            _sent++;
            // The oldest go in lots, so a long answer does not move the list at every word.
            if (_keptBytes > KeptBytes + KeptBytes / 4)
            {
                var gone = 0;
                while (gone < _kept.Count && _keptBytes > KeptBytes)
                    _keptBytes -= _kept[gone++].Length;
                _kept.RemoveRange(0, gone);
            }

            if (_more.CurrentCount == 0)
                _more.Release();
        }
    }

    // ---- the page's side ----------------------------------------------------------------------

    /// <summary>
    /// Lets go of the socket there is, for a page that was given <paramref name="had"/> messages.
    /// </summary>
    /// <returns>How many of the page's arrived, or null when what it missed is no longer kept.</returns>
    public async Task<long?> LetGoAsync(long had)
    {
        if (_socket is { } socket)
        {
            await socket.Cut.CancelAsync();
            await socket.Served;
        }

        lock (_gate)
            return _ended.IsCancellationRequested || had < _sent - _kept.Count || had > _sent ? null : _received;
    }

    /// <summary>
    /// Carries the messages over <paramref name="socket"/>, from the one after <paramref name="had"/>, until either side is gone,
    /// or <paramref name="cancellationToken"/> says that the page has to come back and sign in anew.
    /// </summary>
    public async Task ServeAsync(WebSocket socket, long had, CancellationToken cancellationToken)
    {
        using var cut = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _socket = (cut, served.Task);
        try
        {
            var ways = new[] { SendAsync(socket, had, cut.Token), ReceiveAsync(socket, cut.Token) };
            await Task.WhenAny(ways);
            await cut.CancelAsync();
            await Task.WhenAll(ways);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            _socket = null;
            served.SetResult();
        }
    }

    public void End()
    {
        _ended.Cancel();
        _incoming.Writer.TryComplete();
    }

    private async Task SendAsync(WebSocket socket, long at, CancellationToken cancellationToken)
    {
        while (true)
        {
            byte[]? next;
            lock (_gate)
            {
                var index = at - (_sent - _kept.Count);
                // The page takes less than the agent says: what it is to be given next is no longer kept.
                if (index < 0)
                    return;
                next = index < _kept.Count ? _kept[(int)index] : null;
            }

            if (next is null)
            {
                await _more.WaitAsync(cancellationToken);
                continue;
            }

            await socket.SendAsync(next, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            at++;
        }
    }

    private async Task ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (part.MessageType == WebSocketMessageType.Close || message.Length + part.Count > MaxMessageBytes)
                return;
            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage)
                continue;
            await _incoming.Writer.WriteAsync(message.ToArray(), cancellationToken);
            lock (_gate)
                _received++;
            message.SetLength(0);
        }
    }
}
