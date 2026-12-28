using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Hosting;

/// <summary>A request of the Agent Client Protocol was answered with an error, or its connection ended before an answer.</summary>
/// <param name="Status">The refusal's HTTP status, as the front's routes answer it; null when the error is the protocol's own.</param>
/// <param name="Code">One of <see cref="HarnessErrors"/>, or <c>unreachable</c>.</param>
internal sealed class AcpRefusedException(int? status, string code, string message) : Exception(message)
{
    /// <summary>The code of a request whose connection is gone.</summary>
    public const string Unreachable = "unreachable";

    public int? Status { get; } = status;

    public string Code { get; } = code;
}

/// <summary>A message the harness sent that is no answer: a notification, or a request of its own.</summary>
/// <param name="Id">What a request is answered by; null for a notification.</param>
/// <param name="Line">The whole message, to be read as what the method says it is.</param>
internal sealed record AcpMessage(string Method, AcpId? Id, byte[] Line)
{
    /// <summary>Its parameters.</summary>
    public T Params<T>(JsonTypeInfo<AcpCall<T>> type) => JsonSerializer.Deserialize(Line, type)!.Params;
}

/// <summary>What a request is answered by: a number, as this client gives them, or a text, as another program may.</summary>
[JsonConverter(typeof(AcpIdConverter))]
internal readonly record struct AcpId(long Number, string? Text = null)
{
    public static implicit operator AcpId(long number) => new(number);
}

internal sealed class AcpIdConverter : JsonConverter<AcpId>
{
    public override AcpId Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? new AcpId(0, reader.GetString()) : new AcpId(reader.GetInt64());

    public override void Write(Utf8JsonWriter writer, AcpId value, JsonSerializerOptions options)
    {
        if (value.Text is { } text)
            writer.WriteStringValue(text);
        else
            writer.WriteNumberValue(value.Number);
    }
}

internal sealed record AcpCall<T>(string Method, T Params)
{
    public string Jsonrpc => "2.0";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Id { get; init; }
}

internal sealed record AcpAnswer<T>(AcpId? Id, T? Result, AcpError? Error = null)
{
    public string Jsonrpc => "2.0";
}

internal sealed record AcpError(int Code, string Message, AcpErrorData? Data = null);

internal sealed record AcpErrorData(int? Status = null, string? Code = null);

/// <summary>What every message is read as first.</summary>
internal sealed record AcpHead(AcpId? Id, string? Method);

internal sealed record AcpHello(int ProtocolVersion, AcpProgram Info, AcpNothing Capabilities);

internal sealed record AcpProgram(string Name, string Version);

internal sealed record AcpNothing;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AcpHead))]
[JsonSerializable(typeof(AcpCall<AcpHello>))]
[JsonSerializable(typeof(AcpCall<AcpNothing>))]
[JsonSerializable(typeof(AcpCall<AskAnswer>))]
[JsonSerializable(typeof(AcpCall<PersonHappened>))]
[JsonSerializable(typeof(AcpAnswer<AcpNothing>))]
[JsonSerializable(typeof(AcpAnswer<PersonStanding>))]
internal sealed partial class AcpClientJsonContext : JsonSerializerContext;

/// <summary>
/// The other end of the harness's Agent Client Protocol, for a program of ours: it asks, and is told. The connection is read by
/// <see cref="ReadAsync"/>, which its owner runs for as long as it stands.
/// </summary>
/// <param name="send">Gives the harness a message.</param>
/// <param name="next">The harness's next message; null once it has ended the connection.</param>
internal sealed class AcpClient(Func<byte[], CancellationToken, Task> send, Func<CancellationToken, Task<byte[]?>> next)
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<byte[]>> _asked = new();
    private long _lastId;
    private volatile bool _over;

    public AcpClient(AcpSocket socket) : this(socket.SendAsync, socket.ReadAsync)
    {
    }

    /// <summary>Begins: nothing else is answered before.</summary>
    public Task HelloAsync(string name, CancellationToken cancellationToken) => AskAsync(
        "initialize", new AcpHello(2, new AcpProgram(name, "1"), new AcpNothing()),
        AcpClientJsonContext.Default.AcpCallAcpHello, AcpClientJsonContext.Default.AcpAnswerAcpNothing, cancellationToken);

    /// <summary>Asks the harness, and waits for its answer while <see cref="ReadAsync"/> runs.</summary>
    /// <exception cref="AcpRefusedException">It was refused, or the connection ended.</exception>
    public async Task<TResult> AskAsync<TParams, TResult>(
        string method, TParams parameters, JsonTypeInfo<AcpCall<TParams>> call, JsonTypeInfo<AcpAnswer<TResult>> answer, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _lastId);
        var answered = _asked[id] = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (_over)
                throw Gone();
            await send(JsonSerializer.SerializeToUtf8Bytes(new AcpCall<TParams>(method, parameters) { Id = id }, call), cancellationToken);
            var said = JsonSerializer.Deserialize(await answered.Task.WaitAsync(cancellationToken), answer)!;
            return said.Error is { } error
                ? throw new AcpRefusedException(error.Data?.Status, error.Data?.Code ?? $"rpc{error.Code}", error.Message)
                : said.Result!;
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a request as it is written, and gives its answer as it is written. Its id is none that <see cref="AskAsync"/> gives soon.</summary>
    public async Task<byte[]> AskRawAsync(byte[] request, long id, CancellationToken cancellationToken)
    {
        var answered = _asked[id] = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await send(request, cancellationToken);
        return await answered.Task.WaitAsync(cancellationToken);
    }

    public Task NotifyAsync<TParams>(string method, TParams parameters, JsonTypeInfo<AcpCall<TParams>> call, CancellationToken cancellationToken) =>
        send(JsonSerializer.SerializeToUtf8Bytes(new AcpCall<TParams>(method, parameters), call), cancellationToken);

    /// <summary>Answers a request of the harness's.</summary>
    public Task AnswerAsync<TResult>(AcpId id, TResult result, JsonTypeInfo<AcpAnswer<TResult>> type, CancellationToken cancellationToken) =>
        send(JsonSerializer.SerializeToUtf8Bytes(new AcpAnswer<TResult>(id, result), type), cancellationToken);

    /// <summary>Reads the connection to its end, giving <paramref name="told"/> every message that is no answer, one after another.</summary>
    public async Task ReadAsync(Func<AcpMessage, Task> told, CancellationToken cancellationToken)
    {
        try
        {
            while (await next(cancellationToken) is { } line)
            {
                var head = JsonSerializer.Deserialize(line, AcpClientJsonContext.Default.AcpHead)!;
                if (head.Method is { } method)
                    await told(new AcpMessage(method, head.Id, line));
                else if (head.Id is { Text: null } id && _asked.TryRemove(id.Number, out var waiting))
                    waiting.TrySetResult(line);
            }
        }
        finally
        {
            _over = true;
            foreach (var waiting in _asked.Values)
                waiting.TrySetException(Gone());
        }
    }

    private static AcpRefusedException Gone() => new(null, AcpRefusedException.Unreachable, "The harness's connection ended.");
}
