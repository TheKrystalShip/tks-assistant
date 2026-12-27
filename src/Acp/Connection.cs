using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Acp;

/// <summary>A request that is answered with an error.</summary>
internal sealed class RpcException(int code, string message, ErrorData? data = null) : Exception(message)
{
    public RpcError Error { get; } = new(code, message, data);

    public static RpcException InvalidParams(string message) => new(ErrorCodes.InvalidParams, message);

    public static RpcException UnknownSession(string? id) => new(ErrorCodes.NotFound, "There is no such session.", new ErrorData(SessionId: id));

    public static RpcException Cancelled() => new(ErrorCodes.Cancelled, "Request cancelled");
}

/// <summary>What the client sent, once it is known to be a message.</summary>
internal interface IMessages
{
    /// <summary>
    /// Takes a request or a notification. Called for one message at a time, in the order they were sent: what depends on that
    /// order is done before this returns.
    /// </summary>
    void Take(Envelope message, byte[] line);
}

/// <summary>What answers a client, and tells it what happens at the harness.</summary>
internal interface IAgent : IMessages
{
    /// <summary>Follows the person's events until the connection ends.</summary>
    Task FollowAsync();
}

/// <summary>Carries whole messages to and from the client.</summary>
internal interface IMessageLink
{
    /// <summary>The client's next message; null when it is gone for good.</summary>
    ValueTask<byte[]?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Takes a message for the client. Called for one at a time. One the client can no longer be given is dropped.</summary>
    void Write(byte[] message);
}

/// <summary>Messages over two streams, one a line. Nothing but messages is written to the output.</summary>
internal sealed class LineLink(Stream input, Stream output) : IMessageLink
{
    private readonly StreamReader _reader = new(input, new UTF8Encoding(false));

    public async ValueTask<byte[]?> ReadAsync(CancellationToken cancellationToken) =>
        await _reader.ReadLineAsync(cancellationToken) is { } text ? Encoding.UTF8.GetBytes(text) : null;

    public void Write(byte[] message)
    {
        try
        {
            output.Write(message);
            output.WriteByte((byte)'\n');
            output.Flush();
        }
        catch (IOException)
        {
            // The client is gone. Its input ends as well, which ends the program.
        }
    }
}

/// <summary>JSON-RPC with the client, over whatever carries the messages.</summary>
internal sealed class Connection(IMessageLink link)
{
    private static readonly AcpJsonContext Json = AcpJsonContext.Default;

    private readonly Lock _writing = new();
    private readonly ConcurrentDictionary<long, Action<byte[]>> _asked = new();
    private long _lastId;

    /// <summary>Reads until the client is gone.</summary>
    public async Task ReadAsync(IMessages messages, CancellationToken cancellationToken)
    {
        while (await link.ReadAsync(cancellationToken) is { } line)
        {
            if (line.AsSpan().Trim(" \t\r"u8).IsEmpty)
                continue;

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
                messages.Take(message, line);
            else if (message.Id.Kind == RequestIdKind.Number && _asked.TryRemove(message.Id.Number, out var answered))
                answered(line);
        }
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
        lock (_writing)
            link.Write(bytes);
    }
}
