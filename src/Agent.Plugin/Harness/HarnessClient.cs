using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The harness's routes (<c>docs/harness-protocol.md</c>) over the contract types, called with the
/// plugin's key. A refusal is a <see cref="HarnessException"/> carrying the harness's error code; a
/// harness that cannot be reached is the same exception with <see cref="HarnessException.IsUnreachable"/>.
/// </summary>
/// <remarks>
/// The key travels only as the request's bearer token. The client logs no request body, header or URL
/// query of its own.
/// </remarks>
public sealed class HarnessClient(HttpClient http, IOptions<AssistantPluginOptions> options)
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private readonly string _key = options.Value.PluginKey;

    /// <summary>Registers <paramref name="profile"/> and returns the hash the harness holds it under.</summary>
    public async Task<string> RegisterProfileAsync(PluginProfile profile, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Put, HarnessRoutes.Profile(profile.Id), JsonContent.Create(profile, Contracts.PluginProfile));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var registered = await ReadAsync(response, Contracts.ProfileRegistered, cancellationToken);
        return registered.Hash;
    }

    /// <summary>
    /// Opens a turn and returns its stream, whose first frame is <c>turn.admitted</c>. The response is
    /// the stream: it stays open until the turn ends or the stream is disposed.
    /// </summary>
    public async Task<HarnessFrameStream> OpenTurnAsync(TurnRequest turn, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Post, HarnessRoutes.Turns, JsonContent.Create(turn, Contracts.TurnRequest));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>Reattaches to a turn's stream, replaying the frames after <paramref name="after"/>.</summary>
    public async Task<HarnessFrameStream> ReattachAsync(string turnId, long after, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, HarnessRoutes.Events(turnId, after));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>Cancels a turn. A finished turn is answered the same way.</summary>
    public async Task CancelTurnAsync(string turnId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Delete, HarnessRoutes.Turn(turnId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Answers a tool call.</summary>
    public async Task PostToolResultAsync(
        string turnId, string callId, ToolResultPost result, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post, HarnessRoutes.ToolResult(turnId, callId), JsonContent.Create(result, Contracts.ToolResultPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Reports a step of a tool call that is still running.</summary>
    public async Task PostToolProgressAsync(
        string turnId, string callId, string text, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post,
            HarnessRoutes.ToolProgress(turnId, callId),
            JsonContent.Create(new ToolProgressPost { Text = text }, Contracts.ToolProgressPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Records how the proposal <paramref name="handle"/> of a person's conversation ended.</summary>
    public async Task RecordConfirmationAsync(
        string subject, string conversationId, string handle, string status, string? result,
        CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post,
            HarnessRoutes.Confirmation(subject, conversationId, handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = status, Result = result }, Contracts.ConfirmationOutcomePost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// A person's event stream: the conversation-level events of everything they do through this plugin,
    /// from the events after <paramref name="after"/>. The stream stays open until it is disposed.
    /// </summary>
    public async Task<HarnessFrameStream> PersonEventsAsync(
        string subject, long after, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, HarnessRoutes.PersonEvents(subject, after));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>The calls a turn is waiting on.</summary>
    public async Task<PendingToolCalls> PendingAsync(string turnId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Pending(turnId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.PendingToolCalls, cancellationToken);
    }

    /// <summary>A completion with no tools, on the profile's prompt family.</summary>
    public async Task<CompleteResponse> CompleteAsync(CompleteRequest completion, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, HarnessRoutes.Complete, JsonContent.Create(completion, Contracts.CompleteRequest));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.CompleteResponse, cancellationToken);
    }

    /// <summary>The harness's backend, scheduler, profiles and per-plugin usage.</summary>
    public async Task<HarnessStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Status);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.HarnessStatus, cancellationToken);
    }

    /// <summary>
    /// Sends one request and returns the answer as it came, whatever its status: for a route the plugin
    /// relays without reading the body. <paramref name="json"/> is the request body, when it has one.
    /// </summary>
    public async Task<HarnessReply> ForwardAsync(
        HttpMethod method, string path, byte[]? json = null, CancellationToken cancellationToken = default)
    {
        HttpContent? content = null;
        if (json is not null)
        {
            content = new ByteArrayContent(json);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var request = Request(method, path, content);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return new HarnessReply((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(cancellationToken));
    }

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, completion, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new HarnessException(0, HarnessException.Unreachable, "the harness could not be reached", inner: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HarnessException(0, HarnessException.Unreachable, "the harness did not answer", inner: ex);
        }
    }

    private async Task<HarnessFrameStream> OpenStreamAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        finally
        {
            request.Dispose();
        }

        try
        {
            await EnsureSuccessAsync(response, cancellationToken);
            return new HarnessFrameStream(response, await response.Content.ReadAsStreamAsync(cancellationToken));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        try
        {
            return await response.Content.ReadFromJsonAsync(type, cancellationToken)
                ?? throw new HarnessException((int)response.StatusCode, "bad-response", "the harness answered with no body");
        }
        catch (JsonException ex)
        {
            throw new HarnessException((int)response.StatusCode, "bad-response", "the harness answered with a body this contract cannot read", inner: ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        throw Refusal((int)response.StatusCode, body);
    }

    /// <summary>The exception for a refused answer, reading the harness's error body when it has one.</summary>
    internal static HarnessException Refusal(int status, byte[] body)
    {
        HarnessError? error = null;
        if (body.Length > 0)
        {
            try
            {
                error = JsonSerializer.Deserialize(body, Contracts.HarnessError);
            }
            catch (JsonException)
            {
            }
        }

        return new HarnessException(
            status,
            error is { Error.Length: > 0 } ? error.Error : status == (int)HttpStatusCode.Unauthorized ? HarnessErrors.Unauthorized : $"http-{status}",
            error?.Message,
            error?.Problems);
    }
}
