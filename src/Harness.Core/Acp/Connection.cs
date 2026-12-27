using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

/// <summary>A request that is answered with an error.</summary>
internal sealed class RpcException(int code, string message, ErrorData? data = null) : Exception(message)
{
    public RpcError Error { get; } = new(code, message, data);

    public static RpcException InvalidParams(string message) => new(ErrorCodes.InvalidParams, message);

    public static RpcException UnknownSession(string? id) => new(ErrorCodes.NotFound, "There is no such session.", new ErrorData(SessionId: id));

    public static RpcException Cancelled() => new(ErrorCodes.Cancelled, "Request cancelled");
}

/// <summary>JSON-RPC with the client. What it is told waits here until whoever carries the messages takes it.</summary>
internal sealed class Connection(ILogger logger)
{
    // A client that has left this much unread is taken for gone. A replay stops well before it, until some of it is read.
    private const long MostUnread = 64 * 1024 * 1024;
    private const long ReplaysBelow = 8 * 1024 * 1024;

    private static readonly AcpJsonContext Json = AcpJsonContext.Default;

    private readonly Channel<byte[]> _told = Channel.CreateUnbounded<byte[]>();
    private readonly CancellationTokenSource _ended = new();
    private readonly ConcurrentDictionary<long, Action<byte[]>> _asked = new();
    private TaskCompletionSource _taken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _unread;
    private long _lastId;

    /// <summary>What was done and went wrong. No line holds what was said.</summary>
    public ILogger Logger => logger;

    /// <summary>Cancelled once the connection is over.</summary>
    public CancellationToken Ended => _ended.Token;

    /// <summary>Tells the client nothing more. What it was told is still there to be taken.</summary>
    public void End()
    {
        _told.Writer.TryComplete();
        _ = _ended.CancelAsync();
    }

    /// <summary>What the client was told since the last call, waiting up to <paramref name="wait"/> when that is nothing yet.</summary>
    /// <returns>The messages in order, and whether nothing more will come.</returns>
    public async Task<(IReadOnlyList<byte[]> Messages, bool Over)> NextAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var messages = Told();
        if (messages.Count > 0)
            return (messages, false);

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(wait);
        try
        {
            return await _told.Reader.WaitToReadAsync(waiting.Token) ? (Told(), false) : ([], true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ([], false);
        }
    }

    private List<byte[]> Told()
    {
        var messages = new List<byte[]>();
        while (_told.Reader.TryRead(out var message))
            messages.Add(message);
        if (messages.Count > 0)
        {
            Interlocked.Add(ref _unread, -messages.Sum(m => (long)m.Length));
            Interlocked.Exchange(ref _taken, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        return messages;
    }

    /// <summary>Waits until the client has read enough for more of a replay, which has no pace of its own.</summary>
    public async Task RoomAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var taken = Volatile.Read(ref _taken).Task;
            if (Interlocked.Read(ref _unread) <= ReplaysBelow)
                return;
            await taken.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Takes the client's next message for <paramref name="agent"/>.</summary>
    public void Take(Agent agent, byte[] line)
    {
        if (line.AsSpan().Trim(" \t\r"u8).IsEmpty)
            return;

        Envelope? message = null;
        try
        {
            message = JsonSerializer.Deserialize(line, Json.Envelope);
        }
        catch (JsonException)
        {
        }

        if (message is null || message.Jsonrpc != "2.0")
            Fail(RequestId.Null, IsJson(line)
                ? new RpcError(ErrorCodes.InvalidRequest, "Invalid request")
                : new RpcError(ErrorCodes.ParseError, "Parse error"));
        else if (message.Method is not null)
            agent.Take(message, line);
        else if (message.Id.Kind == RequestIdKind.Number && _asked.TryRemove(message.Id.Number, out var answered))
            answered(line);
    }

    /// <summary>The parameters of a message.</summary>
    /// <exception cref="RpcException">They are missing, or not of the shape the method takes.</exception>
    public static T Params<T>(byte[] line, JsonTypeInfo<Incoming<T>> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(line, type)?.Params ?? throw RpcException.InvalidParams("params is missing.");
        }
        catch (JsonException ex)
        {
            throw RpcException.InvalidParams($"The parameters cannot be read at {ex.Path ?? "$"}.");
        }
    }

    public void Answer<T>(RequestId id, T result, JsonTypeInfo<Answer<T>> type) => Write(new Answer<T>(id, result), type);

    public void Fail(RequestId id, RpcError error) => Write(new Failure(id, error), Json.Failure);

    public void Tell(string sessionId, SessionUpdate update) =>
        Write(new Outgoing<UpdateParams>("session/update", new UpdateParams(sessionId, update)), Json.OutgoingUpdateParams);

    /// <summary>Tells the client that follows the person what happened to them.</summary>
    public void Tell(PersonEvent happened) =>
        Write(new Outgoing<PersonHappened>(AcpExtensions.Person, new PersonHappened { Event = happened }), Json.OutgoingPersonHappened);

    /// <summary>
    /// Asks the person, through the client. <paramref name="answered"/> is given their answer, or null for an error or an
    /// answer that cannot be read.
    /// </summary>
    /// <returns>The request's id, by which it is withdrawn.</returns>
    public long Ask(PermissionParams request, Action<PermissionResult?> answered)
    {
        var id = Interlocked.Increment(ref _lastId);
        _asked[id] = line => answered(ResultOf(line, Json.IncomingResultPermissionResult));
        Write(new Outgoing<PermissionParams>("session/request_permission", request) { Id = RequestId.Of(id) }, Json.OutgoingPermissionParams);
        return id;
    }

    /// <summary>
    /// Asks the person to fill in a form. <paramref name="answered"/> is given what they did with it, or null for an error or
    /// an answer that cannot be read.
    /// </summary>
    /// <returns>The request's id, by which it is withdrawn.</returns>
    public long Ask(FormParams form, Action<FormResult?> answered)
    {
        var id = Interlocked.Increment(ref _lastId);
        _asked[id] = line => answered(ResultOf(line, Json.IncomingResultFormResult));
        Write(new Outgoing<FormParams>("elicitation/create", form) { Id = RequestId.Of(id) }, Json.OutgoingFormParams);
        return id;
    }

    /// <summary>Says that an ask no longer waits for its answer. The answer the client still sends is dropped.</summary>
    public void Withdraw(long id)
    {
        if (_asked.TryUpdate(id, static _ => { }, _asked.GetValueOrDefault(id)!))
            Write(new Outgoing<CancelRequestParams>("$/cancel_request", new CancelRequestParams(RequestId.Of(id))), Json.OutgoingCancelRequestParams);
    }

    private static T? ResultOf<T>(byte[] line, JsonTypeInfo<IncomingResult<T>> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(line, type)?.Result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsJson(byte[] line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            while (reader.Read())
            {
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void Write<T>(T message, JsonTypeInfo<T> type)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (Interlocked.Add(ref _unread, bytes.Length) - bytes.Length > MostUnread)
            End();
        else
            _told.Writer.TryWrite(bytes);
    }
}
