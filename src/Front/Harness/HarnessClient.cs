using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Harness;

/// <summary>
/// The harness's routes over the contract types. Every request that acts for an agent names it in <c>X-Assistant-Agent</c>;
/// the front chooses it from the caller's sign-in and from nothing the page sent. A refusal is a
/// <see cref="HarnessException"/> carrying the harness's error code.
/// </summary>
/// <remarks>No request body, header or query is logged.</remarks>
/// <param name="http">A client whose base address is the harness's.</param>
/// <param name="connect">
/// Opens the websocket of the Agent Client Protocol for the agent it is given; over <paramref name="http"/> when there is none.
/// </param>
internal sealed class HarnessClient(HttpClient http, Func<string, CancellationToken, Task<WebSocket>>? connect = null)
{
    /// <summary>The header that names the agent a request acts for.</summary>
    public const string AgentHeader = "X-Assistant-Agent";

    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    /// <summary>Opens a connection of the Agent Client Protocol for the person <paramref name="opening"/> names.</summary>
    public async Task<AcpSocket> OpenAcpAsync(string agent, AcpOpening opening, CancellationToken cancellationToken)
    {
        try
        {
            var socket = new AcpSocket(await (connect is null ? AcpSocket.ConnectAsync(http, agent, cancellationToken) : connect(agent, cancellationToken)));
            await socket.OpenAsync(opening, cancellationToken);
            return socket;
        }
        catch (WebSocketException ex)
        {
            throw new HarnessException(0, HarnessException.Unreachable, "the harness could not be reached", inner: ex);
        }
    }

    /// <summary>
    /// Follows a person until the harness ends the connection, as one who only watches: the harness does not take it for the person
    /// looking on. <paramref name="began"/> runs once what happens is told, and <paramref name="told"/> with each thing that does.
    /// </summary>
    public async Task FollowPersonAsync(
        string agent, string subject, Func<Task> began, Func<PersonEvent, Task> told, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var socket = await OpenAcpAsync(agent, new AcpOpening { Subject = subject, Surface = true, Watches = true }, cancellationToken);
        var client = new AcpClient(socket);
        // What happens waits its turn behind what was owed when the front began to follow.
        var happened = Channel.CreateUnbounded<PersonEvent>();
        var reading = client.ReadAsync(message =>
        {
            if (message.Method == AcpExtensions.Person && message.Params(AcpClientJsonContext.Default.AcpCallPersonHappened).Event is { } it)
                happened.Writer.TryWrite(it);
            return Task.CompletedTask;
        }, ending.Token);
        _ = reading.ContinueWith(_ => happened.Writer.TryComplete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await client.HelloAsync(Name, cancellationToken);
            await client.AskAsync(
                AcpExtensions.PersonFollow, new AcpNothing(), AcpClientJsonContext.Default.AcpCallAcpNothing,
                AcpClientJsonContext.Default.AcpAnswerPersonStanding, cancellationToken);
            await began();
            await foreach (var it in happened.Reader.ReadAllAsync(cancellationToken))
                await told(it);
        }
        catch (AcpRefusedException ex)
        {
            throw Refused(ex);
        }
        finally
        {
            await ending.CancelAsync();
            try
            {
                await reading;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
            }
        }
    }

    /// <summary>The person's answer to an ask of one of their turns, given on a notification.</summary>
    public async Task AnswerAskAsync(string agent, string subject, AskAnswer answer, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var socket = await OpenAcpAsync(agent, new AcpOpening { Subject = subject, Surface = true, Watches = true }, cancellationToken);
        var client = new AcpClient(socket);
        var reading = client.ReadAsync(static _ => Task.CompletedTask, ending.Token);
        try
        {
            await client.HelloAsync(Name, cancellationToken);
            await client.AskAsync(
                AcpExtensions.AskReply, answer, AcpClientJsonContext.Default.AcpCallAskAnswer, AcpClientJsonContext.Default.AcpAnswerAcpNothing, cancellationToken);
        }
        catch (AcpRefusedException ex)
        {
            throw Refused(ex);
        }
        finally
        {
            await ending.CancelAsync();
            try
            {
                await reading;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
            }
        }
    }

    // How the front calls itself to the harness.
    private const string Name = "tks-assistant-front";

    private static HarnessException Refused(AcpRefusedException ex) =>
        new(ex.Status ?? 0, ex.Code == AcpRefusedException.Unreachable ? HarnessException.Unreachable : ex.Code, ex.Message, inner: ex);

    /// <summary>Tells the harness that the person's access at <paramref name="agent"/> is back, so the work it held goes on.</summary>
    public async Task ResumeAsync(string agent, string subject, CancellationToken cancellationToken)
    {
        using var request = Request(agent, HttpMethod.Post, HarnessRoutes.Resume(subject));
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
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

    /// <summary>Ends one of the person's memory entries today: they are done with it, and no reminder of it is owed.</summary>
    public async Task EndMemoryAsync(string agent, string subject, string key, CancellationToken cancellationToken)
    {
        // The route reads no body.
        using var request = Request(agent, HttpMethod.Post, HarnessRoutes.MemoryEnd(subject, key));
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
            error is { Error.Length: > 0 } ? error.Error : $"http-{status}",
            error?.Message,
            error?.Problems);
    }
}
