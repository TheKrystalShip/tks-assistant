using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Push;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// The routes a product site's chat calls (<c>reference/assistant-wire-contract.md</c>). Each resolves the caller, who opens
/// one agent and no other, then acts on the harness for that person's subject and that agent: the harness files conversations and memory under both, so a path can
/// only reach the caller's own.
/// </summary>
internal sealed class FrontRelay(
    ICallers callers,
    HarnessClient harness,
    PersonWatcher watcher,
    Notices notices,
    AcpLinks acp,
    ILogger<FrontRelay> logger)
{
    /// <summary>How long a stream may be silent before it carries a comment line, so no idle reaper drops the socket.</summary>
    private static readonly TimeSpan Keepalive = TimeSpan.FromSeconds(15);

    /// <summary>The largest body a relayed route takes; the harness's own routes of this kind take small JSON.</summary>
    private const int MaxJsonBytes = 1024 * 1024;

    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    public void Map(IEndpointRouteBuilder routes)
    {
        foreach (var route in RelayRoutes.All)
            routes.MapMethods(route.Pattern, [route.Method], Authed((http, caller) => RelayAsync(http, caller, route)));

        Map(routes, "GET", "/agent", AgentAsync);
        routes.MapMethods("/holdings", ["GET"], AuthedBy(callers.SignInForHoldingsAsync, HoldingsAsync));
        routes.MapMethods("/holdings", ["DELETE"], AuthedBy(callers.SignInForHoldingsAsync, DeleteHoldingsAsync));
        Map(routes, "POST", "/acp", AcpOpenAsync);
        // Signed by the ticket in its address, and answered by the same path.
        routes.MapMethods("/acp", ["GET"], acp.ServeAsync);
        Map(routes, "POST", "/commands/{name}", CommandAsync);
        Map(routes, "POST", "/speech/transcribe", SpeechTranscribeAsync);
        Map(routes, "POST", "/speech/scan", SpeechScanAsync);
        Map(routes, "POST", "/speech/say", SpeechSayAsync);
    }

    private void Map(IEndpointRouteBuilder routes, string method, string pattern, Func<HttpContext, Caller, Task> handler) =>
        routes.MapMethods(pattern, [method], Authed(handler));

    /// <summary>
    /// Signs the caller in and notes that they are to be followed, then runs
    /// <paramref name="handler"/>. A sign-in or a harness that refuses is the answer.
    /// </summary>
    public RequestDelegate Authed(Func<HttpContext, Caller, Task> handler) => AuthedBy(SignInAsync, handler);

    private RequestDelegate AuthedBy(Func<HttpContext, Task<Caller>> signIn, Func<HttpContext, Caller, Task> handler) => async http =>
    {
        try
        {
            var caller = await signIn(http);
            await handler(http, caller);
        }
        catch (SignInException ex)
        {
            await Refusals.WriteAsync(http.Response, ex);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
        }
    };

    /// <summary>The caller a request is from, as the front signs people in.</summary>
    public async Task<Caller> SignInAsync(HttpContext http)
    {
        var caller = await callers.SignInAsync(http);
        watcher.Seen(caller.Agent, caller.Subject);
        return caller;
    }

    // ---- the caller's agent -------------------------------------------------------------------

    // What the harness holds of the agent the caller's site reaches, and nothing of any other agent: what a site's chat reads
    // of the assistant it talks to. Why the harness's last read of the definition failed is the operators', so it is left out.
    private async Task AgentAsync(HttpContext http, Caller caller)
    {
        var list = await harness.AgentsAsync(http.RequestAborted);
        if (list.Agents.FirstOrDefault(a => a.Id == caller.Agent) is not { } agent)
            throw new HarnessException(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, $"The harness does not serve {caller.Agent}.");
        await WriteJsonAsync(http.Response, StatusCodes.Status200OK, agent with { Problem = null }, Contracts.AgentInfo);
    }

    // ---- what is kept of the caller -------------------------------------------------------------

    private Task HoldingsAsync(HttpContext http, Caller caller) =>
        ForwardAsync(http, () => harness.ForwardAsync(caller.Agent, HttpMethod.Get, HarnessRoutes.Holdings(caller.Subject), null, "application/json", http.RequestAborted, null));

    // All of it, at the harness and here. A delete the page stops waiting for is finished all the same; one that fails may be sent
    // again, and finds what was left.
    private async Task DeleteHoldingsAsync(HttpContext http, Caller caller)
    {
        if (!caller.MayDelete)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "What this assistant keeps is not yours to delete here.", HarnessErrors.Forbidden);
            return;
        }

        await ForwardAsync(http, async () =>
        {
            var reply = await harness.ForwardAsync(caller.Agent, HttpMethod.Delete, HarnessRoutes.Holdings(caller.Subject), null, "application/json", CancellationToken.None, null);
            if (reply.IsSuccess)
            {
                notices.Forget(caller.Agent, caller.Subject);
                watcher.Forget(caller.Agent, caller.Subject);
                logger.LogInformation("Everything kept of a person by {Agent} was deleted, as they asked", caller.Agent);
            }

            return reply;
        });
    }

    // ---- relayed routes -----------------------------------------------------------------------

    private async Task RelayAsync(HttpContext http, Caller caller, RelayRoute route)
    {
        if (route.Gate == Gate.Draw && !caller.MayDraw)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "You may not draw pictures here.", HarnessErrors.Forbidden);
            return;
        }

        if (route.Gate == Gate.Review && !caller.MayReview)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status403Forbidden, "You may not review conversations.", HarnessErrors.Forbidden);
            return;
        }

        if (route.Gate == Gate.Models && !caller.MaySeeModels)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status403Forbidden, "Only the host's operators may see the assistant's models, manage its knowledge and switch its tools.",
                HarnessErrors.Forbidden);
            return;
        }

        // A route that names its agent acts for that agent, as an operator's view of every agent does.
        var agent = caller.Agent;
        if (route.AgentValue is { } agentValue)
        {
            if (http.Request.RouteValues.TryGetValue(agentValue, out var named) && named?.ToString() is { Length: > 0 } name)
            {
                agent = name;
            }
            else
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
                return;
            }
        }

        if (PathOf(route.Harness, caller.Subject, http.Request.RouteValues) is not { } path)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The address is not valid.", HarnessErrors.BadRequest);
            return;
        }

        byte[]? body = null;
        var contentType = "application/json";
        if (route.Shape == Shape.Upload)
        {
            // The host's own request limit is lower than an upload may be, and the read below is the bound.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = null;
            body = await ReadBoundedAsync(http, route.MaxBytes);
            if (body is null)
            {
                await Refusals.WriteAsync(
                    http.Response, StatusCodes.Status413PayloadTooLarge,
                    $"That file is larger than the {route.MaxBytes / (1024 * 1024)} MB a file may be.", HarnessErrors.AttachmentRefused);
                return;
            }

            contentType = "application/octet-stream";
        }
        else if (!HttpMethods.IsGet(route.Method) && !HttpMethods.IsDelete(route.Method))
        {
            body = await ReadBoundedAsync(http, MaxJsonBytes);
            if (body is null)
            {
                await Refusals.WriteAsync(http.Response, StatusCodes.Status413PayloadTooLarge, "That request is too large.", HarnessErrors.BadRequest);
                return;
            }

            if (body.Length == 0 && route.Shape == Shape.JsonOrEmpty)
                body = "{}"u8.ToArray();
        }

        var query = http.Request.QueryString.Value;
        await ForwardAsync(
            http,
            () => harness.ForwardAsync(
                agent, new HttpMethod(route.Method), path + query, body, contentType, http.RequestAborted, route.Gate == Gate.Models ? caller.Subject : null),
            file: route.Shape == Shape.Download);

        // The knowledge, the tool switches and the hooks reach every person's conversations with the agent, so who changed them is in
        // the journal.
        if ((route.Harness.StartsWith("/knowledge", StringComparison.Ordinal) || route.Harness.StartsWith("/tools/switches", StringComparison.Ordinal)
             || route.Harness.StartsWith("/hooks", StringComparison.Ordinal))
            && route.Method != "GET"
            && http.Response.StatusCode < StatusCodes.Status400BadRequest)
            logger.LogInformation(
                "{Subject} changed {Agent}: {Method} {Path}", caller.Subject, agent, route.Method, path);
    }

    // The harness's path for a route: the person's subject for {me}, the request's own values for the rest.
    internal static string? PathOf(string template, string subject, RouteValueDictionary values)
    {
        var path = new StringBuilder();
        foreach (var segment in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path.Append('/');
            if (segment[0] != '{')
            {
                path.Append(segment);
                continue;
            }

            var name = segment[1..^1];
            var value = name == "me" ? subject : values.TryGetValue(name, out var given) ? given?.ToString() : null;
            if (string.IsNullOrEmpty(value) || value is "." or "..")
                return null;
            path.Append(Uri.EscapeDataString(value));
        }

        return path.ToString();
    }

    // ---- the agent client protocol ------------------------------------------------------------

    private async Task AcpOpenAsync(HttpContext http, Caller caller)
    {
        if (await ReadAsync(http, FrontJsonContext.Default.AcpOpenBody) is not { Received: >= 0 } body)
        {
            await Refusals.WriteAsync(
                http.Response, StatusCodes.Status400BadRequest, "The body names a link and the messages received on it.", HarnessErrors.BadRequest);
            return;
        }

        await WriteJsonAsync(
            http.Response, StatusCodes.Status200OK,
            await acp.OpenAsync(caller, body, TimeZoneOf(http), http.Request.Headers.Origin.ToString()), FrontJsonContext.Default.AcpOpened);
    }

    // ---- commands and speech ------------------------------------------------------------------

    private async Task CommandAsync(HttpContext http, Caller caller)
    {
        var body = await ReadAsync(http, FrontJsonContext.Default.CommandBody);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            new CommandRequest { Subject = caller.Subject, ConversationId = body?.ConversationId, Argument = body?.Argument },
            Contracts.CommandRequest);
        await ForwardAsync(
            http,
            () => harness.ForwardAsync(
                caller.Agent, HttpMethod.Post, "/commands/" + Uri.EscapeDataString(Value(http, "name")), json, "application/json", http.RequestAborted));
    }

    // Opens the signed-in person's voice session. What a typed turn takes from the person's tokens (drawing, managing the
    // knowledge, their name) is set here from the same, over whatever the page sent.
    private Task SpeechTranscribeAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(
            http, caller, http.Request.Query["ifIdle"] == "true" ? "/speech/transcribe?ifIdle=true" : "/speech/transcribe", SpeechLimits.MaxTranscribeBytes,
            $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes.", "application/octet-stream");

    private Task SpeechScanAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(
            http, caller, "/speech/scan", SpeechLimits.MaxScanBytes,
            $"A scan window is at most {SpeechLimits.MaxScanSeconds} seconds.", "application/octet-stream");

    private Task SpeechSayAsync(HttpContext http, Caller caller) =>
        SpeechBodyAsync(http, caller, "/speech/say", 64 * 1024, "That line is too long to say.", "application/json");

    private async Task SpeechBodyAsync(HttpContext http, Caller caller, string path, int max, string tooLarge, string contentType)
    {
        var body = await ReadBoundedAsync(http, max);
        if (body is null)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, tooLarge, HarnessErrors.BadRequest);
            return;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(caller.Agent, HttpMethod.Post, path, body, contentType, http.RequestAborted));
    }

    // ---- shared -------------------------------------------------------------------------------

    private static string? TimeZoneOf(HttpContext http) =>
        http.Request.Headers["X-Time-Zone"].ToString().Trim() is { Length: > 0 and <= 64 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _) ? id : null;

    private static string Value(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString() ?? "";

    /// <summary>
    /// Answers what the harness answered. A <paramref name="file"/> is an attachment's or a picture's bytes: it never changes
    /// under its address, and a browser takes it as the type it is named and nothing else.
    /// </summary>
    private async Task ForwardAsync(HttpContext http, Func<Task<HarnessReply>> send, bool file = false)
    {
        var reply = await send();
        if (!reply.IsSuccess)
        {
            await RefuseAsync(http, HarnessClient.Refusal(reply.Status, reply.Body));
            return;
        }

        http.Response.StatusCode = reply.Status;
        if (file)
        {
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        }

        if (reply.Body.Length > 0)
        {
            http.Response.ContentType = reply.ContentType ?? "application/json";
            await http.Response.Body.WriteAsync(reply.Body);
        }
    }

    private Task RefuseAsync(HttpContext http, HarnessException ex)
    {
        if (Refusals.IsOperational(ex))
            logger.LogWarning("The harness could not serve {Path}: {Error}", http.Request.Path.Value, ex.Error);

        var (status, body) = Refusals.Describe(ex);
        return Refusals.WriteAsync(http.Response, status, body);
    }

    // The body, read with a hard ceiling rather than by trusting Content-Length. Null when it is longer.
    private static async Task<byte[]?> ReadBoundedAsync(HttpContext http, int max)
    {
        if (http.Request.ContentLength > max)
            return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0)
        {
            if (buffer.Length + read > max)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task<T?> ReadAsync<T>(HttpContext http, JsonTypeInfo<T> type)
        where T : class
    {
        var bytes = await ReadBoundedAsync(http, MaxJsonBytes);
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            return JsonSerializer.Deserialize(bytes, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Task WriteJsonAsync<T>(HttpResponse response, int status, T value, JsonTypeInfo<T> type)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, type)).AsTask();
    }
}
