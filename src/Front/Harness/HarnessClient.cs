using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Harness;

/// <summary>
/// The harness's routes over the contract types, called with the front's key. Every request that acts for an agent names it
/// in <c>X-Assistant-Agent</c>; the front chooses it from the caller's sign-in and from nothing the page sent. A refusal
/// is a <see cref="HarnessException"/> carrying the harness's error code.
/// </summary>
/// <remarks>The key travels only as the request's bearer token. No request body, header or query is logged.</remarks>
internal sealed class HarnessClient(HttpClient http, IOptions<FrontOptions> options)
{
    /// <summary>The header that names the agent a request acts for.</summary>
    public const string AgentHeader = "X-Assistant-Agent";

    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private readonly string _key = options.Value.Harness.Key;

    /// <summary>Opens a turn and returns its stream: <c>turn.admitted</c> first, or <c>input.held</c> alone.</summary>
    public Task<HarnessFrameStream> OpenTurnAsync(string agent, TurnRequest turn, CancellationToken cancellationToken) =>
        OpenStreamAsync(Request(agent, HttpMethod.Post, HarnessRoutes.Turns, JsonContent.Create(turn, Contracts.TurnRequest)), cancellationToken);

    /// <summary>Follows one of the person's turns, replaying the frames after <paramref name="after"/>.</summary>
    public Task<HarnessFrameStream> FollowTurnAsync(string agent, string subject, string turnId, long after, CancellationToken cancellationToken) =>
        OpenStreamAsync(Request(agent, HttpMethod.Get, HarnessRoutes.PersonTurnEvents(subject, turnId, after)), cancellationToken);

    /// <summary>
    /// A person's event stream, from the events after <paramref name="after"/>. A <paramref name="watch"/> reader only
    /// watches: the harness does not count it as the person following their turns.
    /// </summary>
    public Task<HarnessFrameStream> FollowPersonAsync(
        string agent, string subject, long after, bool watch, CancellationToken cancellationToken) =>
        OpenStreamAsync(Request(agent, HttpMethod.Get, HarnessRoutes.PersonEvents(subject, after, watch)), cancellationToken);

    /// <summary>Where a person's grant stands.</summary>
    public async Task<GrantState> GrantAsync(string subject, CancellationToken cancellationToken)
    {
        using var request = Request(null, HttpMethod.Get, "/grants/" + Uri.EscapeDataString(subject));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.GrantState, cancellationToken);
    }

    /// <summary>Starts, or renews, a person's grant from their live <c>assistant</c> token.</summary>
    public async Task<GrantState> StartGrantAsync(string subject, string assistantToken, CancellationToken cancellationToken)
    {
        using var request = Request(
            null, HttpMethod.Put, "/grants/" + Uri.EscapeDataString(subject),
            JsonContent.Create(new GrantStart { Token = assistantToken }, Contracts.GrantStart));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.GrantState, cancellationToken);
    }

    /// <summary>The agents the harness serves.</summary>
    public async Task<AgentList> AgentsAsync(CancellationToken cancellationToken)
    {
        using var request = Request(null, HttpMethod.Get, "/agents");
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.AgentList, cancellationToken);
    }

    /// <summary>The notices of the person that are due.</summary>
    public async Task<NoticeList> NoticesAsync(string agent, string subject, CancellationToken cancellationToken)
    {
        using var request = Request(agent, HttpMethod.Get, HarnessRoutes.Notices(subject));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.NoticeList, cancellationToken);
    }

    /// <summary>Records a notice of the person as told.</summary>
    public async Task NoticeToldAsync(string agent, string subject, string noticeId, CancellationToken cancellationToken)
    {
        using var request = Request(agent, HttpMethod.Put, HarnessRoutes.NoticeTold(subject, noticeId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>The person's answer to an ask of one of their turns.</summary>
    public async Task ReplyPermissionAsync(
        string agent, string subject, string turnId, string requestId, PermissionReplyPost reply, CancellationToken cancellationToken)
    {
        using var request = Request(
            agent, HttpMethod.Post, HarnessRoutes.PermissionReply(subject, turnId, requestId),
            JsonContent.Create(reply, Contracts.PermissionReplyPost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Ends one of the person's memory entries today: they are done with it, and no reminder of it is owed.</summary>
    public async Task EndMemoryAsync(string agent, string subject, string key, CancellationToken cancellationToken)
    {
        // The route reads no body.
        using var request = Request(agent, HttpMethod.Post, HarnessRoutes.MemoryEnd(subject, key));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Decides a change of a person's conversation: keeps it, or has the harness undo it as them.</summary>
    public async Task<ConfirmationResolution> DecideChangeAsync(
        string agent, string subject, string conversationId, string handle, string decision, string? timeZone,
        CancellationToken cancellationToken)
    {
        using var request = Request(
            agent, HttpMethod.Post, HarnessRoutes.Confirmation(subject, conversationId, handle),
            JsonContent.Create(new ConfirmationOutcomePost { Decision = decision, TimeZone = timeZone }, Contracts.ConfirmationOutcomePost));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        return await ReadAsync(response, Contracts.ConfirmationResolution, cancellationToken);
    }

    /// <summary>Cancels one of the person's turns.</summary>
    public async Task CancelTurnAsync(string agent, string subject, string turnId, CancellationToken cancellationToken)
    {
        using var request = Request(agent, HttpMethod.Delete, HarnessRoutes.PersonTurnCancel(subject, turnId));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// Sends one request and returns the answer as it came, whatever its status: for a route the front relays without reading
    /// the body. <paramref name="operatorSubject"/> marks the caller an operator of the host, which a knowledge route needs.
    /// </summary>
    public async Task<HarnessReply> ForwardAsync(
        string agent, HttpMethod method, string pathAndQuery, byte[]? body, string contentType, CancellationToken cancellationToken,
        string? operatorSubject = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        HttpContent? content = null;
        if (body is not null)
        {
            content = new ByteArrayContent(body);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        using var request = Request(agent, method, pathAndQuery, content);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.TryAddWithoutValidation(name, value);
        if (operatorSubject is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.OperatorHeader, Uri.EscapeDataString(operatorSubject));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        var media = response.Content.Headers.ContentType?.MediaType;
        return new HarnessReply(
            (int)response.StatusCode,
            await response.Content.ReadAsByteArrayAsync(cancellationToken),
            media is null or "application/json" ? null : response.Content.Headers.ContentType!.ToString());
    }

    private HttpRequestMessage Request(string? agent, HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        if (agent is not null)
            request.Headers.TryAddWithoutValidation(AgentHeader, agent);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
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

        throw Refusal((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(cancellationToken));
    }

    /// <summary>The exception for a refused answer, reading the harness's error body when it has one.</summary>
    public static HarnessException Refusal(int status, byte[] body)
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
            error is { Error.Length: > 0 } ? error.Error : status == 401 ? HarnessErrors.Unauthorized : $"http-{status}",
            error?.Message,
            error?.Problems);
    }
}
