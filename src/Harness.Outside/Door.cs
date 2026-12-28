using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside;

/// <summary>Where a session finds its tools, and what lets it in.</summary>
internal sealed record DoorAddress(string Url, string Secret);

/// <summary>What stands behind the door for one session.</summary>
internal interface IBehindTheDoor
{
    /// <summary>The tools the session is lent.</summary>
    IReadOnlyList<LlmToolDefinition> Tools { get; }

    /// <summary>Runs a call of the session's. It throws nothing but its cancellation.</summary>
    Task<DoorAnswer> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>What a call came to, as the vendor's model is shown it.</summary>
internal sealed record DoorAnswer(IReadOnlyList<string> Texts, IReadOnlyList<LlmImage> Pictures, bool IsError);

/// <summary>
/// The way the harness's tools are lent to another company's agent: a server of the Model Context Protocol on an address of this computer
/// alone, at a port of its own, where a session comes in with a secret made for it. It holds no rule: what a call may do is said by
/// what is behind it, as for the language model's.
/// </summary>
internal sealed class Door(ILogger<Door> logger) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IBehindTheDoor> _behind = new(StringComparer.Ordinal);

    // The calls that run, by the secret and the id the session gave each.
    private readonly ConcurrentDictionary<(string Secret, string Id), CancellationTokenSource> _calls = new();
    private readonly SemaphoreSlim _opening = new(1, 1);
    private WebApplication? _app;
    private string _url = "";

    /// <summary>Lets a session in to <paramref name="behind"/>, until <see cref="Close"/>.</summary>
    public async Task<DoorAddress> OpenAsync(IBehindTheDoor behind, CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken);
        try
        {
            if (_app is null)
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                var app = builder.Build();
                app.Run(TakeAsync);
                await app.StartAsync(cancellationToken);
                (_app, _url) = (app, app.Urls.Single() + "/mcp");
            }
        }
        finally
        {
            _opening.Release();
        }

        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _behind[secret] = behind;
        return new DoorAddress(_url, secret);
    }

    public void Close(DoorAddress address) => _behind.TryRemove(address.Secret, out _);

    public async ValueTask DisposeAsync()
    {
        if (_app is { } app)
            await app.DisposeAsync();
    }

    private async Task TakeAsync(HttpContext http)
    {
        const string bearer = "Bearer ";
        var given = http.Request.Headers.Authorization.ToString();
        if (!given.StartsWith(bearer, StringComparison.Ordinal) || !_behind.TryGetValue(given[bearer.Length..], out var behind))
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // There is nothing to listen for: the door says nothing by itself.
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        DoorRequest? asked;
        try
        {
            asked = await JsonSerializer.DeserializeAsync(http.Request.Body, DoorJson.Default.DoorRequest, http.RequestAborted);
        }
        catch (JsonException)
        {
            asked = null;
        }

        if (asked is null)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var secret = given[bearer.Length..];
        if (asked.Id is not { } id)
        {
            if (asked is { Method: "notifications/cancelled", Params.RequestId: { } which } && _calls.TryGetValue((secret, which.GetRawText()), out var running))
                await running.CancelAsync();
            http.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        switch (asked.Method)
        {
            case "initialize":
                await AnswerAsync(http, new DoorAnswerOf<DoorHello>(id, new DoorHello(asked.Params?.ProtocolVersion ?? "2025-11-25")), DoorJson.Default.DoorAnswerOfDoorHello);
                return;
            case "ping":
                await AnswerAsync(http, new DoorAnswerOf<DoorNothing>(id, new DoorNothing()), DoorJson.Default.DoorAnswerOfDoorNothing);
                return;
            case "tools/list":
                var tools = behind.Tools.Select(t => new DoorTool(t.Name, t.Description, t.ParametersSchema)).ToList();
                await AnswerAsync(http, new DoorAnswerOf<DoorTools>(id, new DoorTools(tools)), DoorJson.Default.DoorAnswerOfDoorTools);
                return;
            case "tools/call" when asked.Params?.Name is { } tool:
                await CallAsync(http, behind, secret, id, tool, asked.Params.Arguments);
                return;
            default:
                await AnswerAsync(http, new DoorAnswerOf<DoorNothing>(id, null, new DoorError(-32601, "Method not found")), DoorJson.Default.DoorAnswerOfDoorNothing);
                return;
        }
    }

    private async Task CallAsync(HttpContext http, IBehindTheDoor behind, string secret, JsonElement id, string tool, JsonElement? arguments)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        var key = (secret, id.GetRawText());
        _calls[key] = ending;
        try
        {
            var came = await behind.CallAsync(tool, arguments is { ValueKind: JsonValueKind.Object } given ? given : JsonSerializer.SerializeToElement(new DoorNothing(), DoorJson.Default.DoorNothing), ending.Token);
            var parts = came.Texts.Select(t => new DoorPart("text", Text: t))
                .Concat(came.Pictures.Select(p => new DoorPart("image", MimeType: p.MimeType, Data: Convert.ToBase64String(p.Bytes)))).ToList();
            await AnswerAsync(http, new DoorAnswerOf<DoorCalled>(id, new DoorCalled(parts, came.IsError)), DoorJson.Default.DoorAnswerOfDoorCalled);
        }
        catch (OperationCanceledException)
        {
            // Whoever asked wants no answer any more, or is told that there is none.
            if (!http.RequestAborted.IsCancellationRequested)
                await AnswerAsync(http, new DoorAnswerOf<DoorCalled>(id, new DoorCalled([new DoorPart("text", Text: "The call was stopped.")], true)), DoorJson.Default.DoorAnswerOfDoorCalled);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A call of {Tool} through the door failed", tool);
            await AnswerAsync(http, new DoorAnswerOf<DoorCalled>(id, new DoorCalled([new DoorPart("text", Text: "Error: the tool failed.")], true)), DoorJson.Default.DoorAnswerOfDoorCalled);
        }
        finally
        {
            _calls.TryRemove(key, out _);
        }
    }

    private static async Task AnswerAsync<T>(HttpContext http, DoorAnswerOf<T> answer, System.Text.Json.Serialization.Metadata.JsonTypeInfo<DoorAnswerOf<T>> type)
    {
        http.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(http.Response.Body, answer, type, http.RequestAborted);
    }
}

/// <summary>A message of the Model Context Protocol, with the parameters that are read of the few the door answers.</summary>
internal sealed record DoorRequest(JsonElement? Id, string? Method, DoorParams? Params);

internal sealed record DoorParams(string? ProtocolVersion, string? Name, JsonElement? Arguments, JsonElement? RequestId);

internal sealed record DoorAnswerOf<T>(JsonElement Id, T? Result, DoorError? Error = null)
{
    public string Jsonrpc => "2.0";
}

internal sealed record DoorError(int Code, string Message);

internal sealed record DoorNothing;

internal sealed record DoorHello(string ProtocolVersion)
{
    public DoorCapabilities Capabilities => new(new DoorNothing());

    public DoorName ServerInfo => new("tks-assistant", "1");
}

internal sealed record DoorCapabilities(DoorNothing Tools);

internal sealed record DoorName(string Name, string Version);

internal sealed record DoorTools(IReadOnlyList<DoorTool> Tools);

internal sealed record DoorTool(string Name, string Description, JsonElement InputSchema);

internal sealed record DoorCalled(IReadOnlyList<DoorPart> Content, bool IsError);

internal sealed record DoorPart(string Type, string? Text = null, string? MimeType = null, string? Data = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DoorRequest))]
[JsonSerializable(typeof(DoorAnswerOf<DoorHello>))]
[JsonSerializable(typeof(DoorAnswerOf<DoorNothing>))]
[JsonSerializable(typeof(DoorAnswerOf<DoorTools>))]
[JsonSerializable(typeof(DoorAnswerOf<DoorCalled>))]
[JsonSerializable(typeof(DoorNothing))]
internal sealed partial class DoorJson : JsonSerializerContext;
