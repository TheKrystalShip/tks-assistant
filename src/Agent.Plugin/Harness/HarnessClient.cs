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

    /// <summary>
    /// Registers <paramref name="profile"/> and returns what the harness answered: the hash it holds the
    /// profile under and the routes a person may reach through the plugin's site.
    /// </summary>
    public async Task<ProfileRegistered> RegisterProfileAsync(PluginProfile profile, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Put, HarnessRoutes.Profile(profile.Id), JsonContent.Create(profile, Contracts.PluginProfile));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.ProfileRegistered, cancellationToken);
    }

    /// <summary>
    /// Opens a turn and returns its stream, whose first frame is <c>turn.admitted</c>. The response is
    /// the stream: it stays open until the turn ends or the stream is disposed.
    /// </summary>
    public async Task<HarnessFrameStream> OpenTurnAsync(TurnRequest turn, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Post, HarnessRoutes.TurnsForPlugin, JsonContent.Create(turn, Contracts.TurnRequest));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>What the plugin is to pick up at the harness: its running turns, and the conversations left unfinished.</summary>
    public async Task<PluginWork> WorkAsync(CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Work);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.PluginWork, cancellationToken);
    }

    /// <summary>Posts what a wake's check answered; answers whether its turn is to start.</summary>
    public async Task<WorkCheckAnswer> CheckWorkAsync(string inputId, WorkCheckPost post, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, HarnessRoutes.WorkCheck(inputId), JsonContent.Create(post, Contracts.WorkCheckPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.WorkCheckAnswer, cancellationToken);
    }

    /// <summary>Reattaches to a turn's stream for a surface the plugin relays, replaying the frames after <paramref name="after"/>.</summary>
    public async Task<HarnessFrameStream> ReattachAsync(string turnId, long after, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, HarnessRoutes.Events(turnId, after));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>
    /// Reattaches to a turn's stream for the plugin itself, to run the turn's tools, replaying the frames after
    /// <paramref name="after"/>; the harness does not count it as a person following the turn.
    /// </summary>
    public async Task<HarnessFrameStream> ReattachForToolsAsync(string turnId, long after, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, HarnessRoutes.PluginEvents(turnId, after));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>
    /// Follows a turn that <paramref name="subject"/> opened, replaying the frames after <paramref name="after"/>.
    /// The harness refuses a turn of anybody else's as an unknown one.
    /// </summary>
    public async Task<HarnessFrameStream> ReattachPersonTurnAsync(
        string subject, string turnId, long after, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(subject, turnId, after));
        return await OpenStreamAsync(request, cancellationToken);
    }

    /// <summary>Cancels a turn that <paramref name="subject"/> opened.</summary>
    public async Task CancelPersonTurnAsync(string subject, string turnId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Delete, HarnessRoutes.PersonTurnCancel(subject, turnId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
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

    /// <summary>Records how the change <paramref name="handle"/> of a person's conversation ended.</summary>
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

    /// <summary>The changes and edits of a person's conversation nobody decided yet, oldest first, with their payloads.</summary>
    /// <summary>A running call's ask: the harness's decision, and for <c>ask</c> the reply follows on the turn's stream.</summary>
    public async Task<PermissionDecision> AskPermissionAsync(
        string turnId, string callId, PermissionAskPost ask, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post, HarnessRoutes.PermissionAsk(turnId, callId), JsonContent.Create(ask, Contracts.PermissionAskPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.PermissionDecision, cancellationToken);
    }

    /// <summary>The person's answer to an ask of one of their turns.</summary>
    public async Task ReplyPermissionAsync(
        string subject, string turnId, string requestId, PermissionReplyPost reply, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post, HarnessRoutes.PermissionReply(subject, turnId, requestId),
            JsonContent.Create(reply, Contracts.PermissionReplyPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<HeldChanges> HeldChangesAsync(string subject, string conversationId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Changes(subject, conversationId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.HeldChanges, cancellationToken);
    }

    /// <summary>
    /// What <paramref name="subject"/> set about themselves, as this plugin reads it: the person fields of its profile
    /// with what they hold. A tool reads it to act on the person's facts
    /// in code: an address to route from, a contact to call, an allergy to filter by.
    /// </summary>
    public async Task<PersonProfile> PersonAsync(string subject, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Person(subject));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.PersonProfile, cancellationToken);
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

    /// <summary>What speech can do now. The harness answers without loading anything.</summary>
    public async Task<SpeechCapabilities> SpeechCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, HarnessRoutes.Speech);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.SpeechCapabilities, cancellationToken);
    }

    /// <summary>Says speech is about to be wanted, so the harness has the daemon load its models ahead of need.</summary>
    public async Task SpeechWakeAsync(CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, HarnessRoutes.SpeechWake);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// Transcribes a 16 kHz mono 16-bit recording. <paramref name="vocabulary"/> is the live terms, as
    /// <see cref="SpeechVocabularyHeader.Encode"/> writes them. An empty transcript is a recording that
    /// held nothing recognisable; a harness that cannot hear is a <see cref="HarnessException"/> with
    /// <see cref="HarnessErrors.SpeechUnavailable"/>, and one that tried and failed is
    /// <see cref="HarnessErrors.SpeechFailed"/>.
    /// </summary>
    public async Task<SpeechTranscript> SpeechTranscribeAsync(
        byte[] pcm16k, string? vocabulary = null, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, HarnessRoutes.SpeechTranscribe, Audio(pcm16k));
        if (vocabulary is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.SpeechVocabularyHeader, vocabulary);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.SpeechTranscript, cancellationToken);
    }

    /// <summary>Looks through a few seconds of 16 kHz mono 16-bit audio for what was said and when.</summary>
    public async Task<SpeechScanResult> SpeechScanAsync(byte[] pcm16k, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, HarnessRoutes.SpeechScan, Audio(pcm16k));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.SpeechScanResult, cancellationToken);
    }

    /// <summary>Says a line in one of <see cref="SpeechFormats"/>, in the plugin's profile voice.</summary>
    public async Task<byte[]> SpeechSayAsync(string text, string format, CancellationToken cancellationToken = default)
    {
        using var request = Request(
            HttpMethod.Post,
            HarnessRoutes.SpeechSay,
            JsonContent.Create(new SpeechSayRequest { Text = text, Format = format }, Contracts.SpeechSayRequest));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static ByteArrayContent Audio(byte[] pcm)
    {
        var content = new ByteArrayContent(pcm);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    /// <summary>
    /// Sends one request and returns the answer as it came, whatever its status: for a route the plugin
    /// relays without reading the body. <paramref name="body"/> is the request body, when it has one, of
    /// <paramref name="contentType"/>; <paramref name="headers"/> are added to the request.
    /// </summary>
    public async Task<HarnessReply> ForwardAsync(
        HttpMethod method, string path, byte[]? body = null, CancellationToken cancellationToken = default,
        string contentType = "application/json", IReadOnlyDictionary<string, string>? headers = null)
    {
        HttpContent? content = null;
        if (body is not null)
        {
            content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        using var request = Request(method, path, content);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var media = response.Content.Headers.ContentType?.MediaType;
        return new HarnessReply(
            (int)response.StatusCode,
            await response.Content.ReadAsByteArrayAsync(cancellationToken),
            media is null or "application/json" ? null : response.Content.Headers.ContentType!.ToString());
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
            error?.Problems,
            home: error?.Home);
    }
}
