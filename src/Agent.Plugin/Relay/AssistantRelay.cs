using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The routes a plugin's people call (<c>docs/wire-contract.md</c>). Each resolves the caller with the
/// plugin's own <see cref="IPluginPeople"/>, then acts on the harness for that person's subject: the
/// harness files conversations and memory under the subject, so a path can only reach the caller's own.
/// </summary>
internal sealed class AssistantRelay(
    HarnessClient harness,
    PluginRegistration registration,
    PluginTurns turns,
    IPluginPeople people,
    IPluginTurnContext turnContext,
    TimeProvider clock,
    ILogger<AssistantRelay> logger)
{
    private const string DefaultConversation = "default";
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    public RouteGroupBuilder Map(IEndpointRouteBuilder routes, string prefix)
    {
        var group = routes.MapGroup(prefix);

        Route(group, "POST", "/turn", TurnAsync);
        Route(group, "DELETE", "/turns/{turnId}", CancelAsync);
        Route(group, "GET", "/turns/{turnId}/events", EventsAsync);

        Route(group, "GET", "/conversations", http => Pass(http, "GET", s => HarnessRoutes.Conversations(s)));
        Route(group, "POST", "/conversations", http => Pass(http, "POST", s => HarnessRoutes.Conversations(s), body: true, emptyBody: "{}"u8.ToArray()));
        Route(group, "GET", "/conversations/{id}", http => Pass(http, "GET", s => HarnessRoutes.Conversation(s, Value(http, "id"))));
        Route(group, "DELETE", "/conversations/{id}", http => Pass(http, "DELETE", s => HarnessRoutes.Conversation(s, Value(http, "id"))));
        Route(group, "POST", "/conversations/{id}/turns/{recordId}/feedback", FeedbackAsync);
        Route(group, "POST", "/conversations/{id}/compact", CompactAsync);

        Route(group, "GET", "/memories", http => Pass(http, "GET", s => HarnessRoutes.Memories(s)));
        Route(group, "GET", "/memories/limits", http => Pass(http, "GET", _ => HarnessRoutes.MemoryLimits));
        Route(group, "PUT", "/memories/{key}", http => Pass(http, "PUT", s => HarnessRoutes.Memory(s, Value(http, "key")), body: true));
        Route(group, "DELETE", "/memories/{key}", http => Pass(http, "DELETE", s => HarnessRoutes.Memory(s, Value(http, "key"))));

        Route(group, "GET", "/commands", http => Pass(http, "GET", _ => HarnessRoutes.Commands));
        Route(group, "POST", "/commands/{name}", CommandAsync);
        Route(group, "GET", "/tools", ToolsAsync);
        return group;
    }

    private static void Route(RouteGroupBuilder group, string method, string pattern, RequestDelegate handler) =>
        group.MapMethods(pattern, [method], handler);

    private static string Value(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString() ?? "";

    // ---- turns --------------------------------------------------------------------------------

    private async Task TurnAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, BrowserWireJsonContext.Default.TurnBody);
        if (string.IsNullOrWhiteSpace(body?.Prompt))
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "prompt is required.", HarnessErrors.BadRequest);
            return;
        }

        var conversationId = string.IsNullOrWhiteSpace(body.ConversationId) ? DefaultConversation : body.ConversationId;
        var ct = http.RequestAborted;
        ActiveTurn turn;
        try
        {
            var context = await turnContext.BuildAsync(person, conversationId, ct);
            turn = await turns.StartAsync(
                new StartTurn(
                    person,
                    conversationId,
                    string.IsNullOrWhiteSpace(body.MessageId) ? Guid.NewGuid().ToString("N") : body.MessageId,
                    body.Prompt,
                    string.Equals(body.Style, "voice", StringComparison.OrdinalIgnoreCase),
                    context),
                ct);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (WantsStream(http))
        {
            await StreamAsync(http, turn, after: 0);
            return;
        }

        // A caller that cannot stream is the only one watching: if it goes away the turn has no reader.
        try
        {
            await turn.Completion.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await turns.CancelAsync(turn);
            return;
        }

        if (turn.Final is { } final)
        {
            await WriteJsonAsync(http.Response, StatusCodes.Status200OK, new TurnAnswerWire
            {
                Text = final.Text,
                CompletedAt = clock.GetUtcNow(),
                Usage = final.Usage,
                TurnId = final.RecordId,
            }, BrowserWireJsonContext.Default.TurnAnswerWire);
            return;
        }

        var failure = turn.Failure;
        if (failure is { Code: "cancelled" } || failure is null)
            await Refusals.WriteAsync(http.Response, StatusCodes.Status409Conflict, "The turn was cancelled.", "cancelled");
        else
            await Refusals.WriteAsync(http.Response, StatusCodes.Status502BadGateway, failure.Message, failure.Code);
    }

    private async Task EventsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        if (turns.Find(Value(http, "turnId"), person.Subject) is not { } turn)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is no such turn.", HarnessErrors.TurnUnknown);
            return;
        }

        var after = http.Request.Query.TryGetValue("after", out var query) && long.TryParse(query, out var fromQuery)
            ? fromQuery
            : long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var fromHeader) ? fromHeader : 0;
        await StreamAsync(http, turn, Math.Max(0, after));
    }

    private async Task StreamAsync(HttpContext http, ActiveTurn turn, long after)
    {
        HarnessFrameStream stream;
        try
        {
            stream = await harness.ReattachAsync(turn.TurnId, after, http.RequestAborted);
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using (stream)
            await BrowserStream.WriteAsync(http, stream, turn.ConversationId, clock);
    }

    private async Task CancelAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        if (turns.Find(Value(http, "turnId"), person.Subject) is not { } turn)
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status404NotFound, "There is no such turn.", HarnessErrors.TurnUnknown);
            return;
        }

        await turns.CancelAsync(turn);
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    // ---- relayed routes -----------------------------------------------------------------------

    private async Task FeedbackAsync(HttpContext http)
    {
        if (!long.TryParse(Value(http, "recordId"), out var recordId))
        {
            await Refusals.WriteAsync(http.Response, StatusCodes.Status400BadRequest, "The turn id is not a number.", HarnessErrors.BadRequest);
            return;
        }

        await Pass(http, "POST", s => HarnessRoutes.Feedback(s, Value(http, "id"), recordId), body: true, emptyBody: "{}"u8.ToArray());
    }

    private async Task CompactAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        await ForwardAsync(http, () => registration.WithProfileAsync(
            hash => harness.ForwardAsync(
                HttpMethod.Post,
                HarnessRoutes.Compact(person.Subject, Value(http, "id")),
                JsonSerializer.SerializeToUtf8Bytes(new CompactRequest { ProfileHash = hash }, Contracts.CompactRequest),
                http.RequestAborted),
            http.RequestAborted));
    }

    private async Task CommandAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        var body = await ReadAsync(http, BrowserWireJsonContext.Default.CommandBody);
        var name = Value(http, "name");
        await ForwardAsync(http, () => registration.WithProfileAsync(
            hash => harness.ForwardAsync(
                HttpMethod.Post,
                HarnessRoutes.Command(name),
                JsonSerializer.SerializeToUtf8Bytes(
                    new CommandRequest
                    {
                        Subject = person.Subject,
                        ConversationId = body?.ConversationId,
                        ProfileHash = hash,
                        Argument = body?.Argument,
                    },
                    Contracts.CommandRequest),
                http.RequestAborted),
            http.RequestAborted));
    }

    private async Task ToolsAsync(HttpContext http)
    {
        if (await SignedInAsync(http) is null)
            return;

        await WriteJsonAsync(
            http.Response, StatusCodes.Status200OK, ToolCatalogView.Of(registration.Profile), BrowserWireJsonContext.Default.ToolList);
    }

    /// <summary>Relays one route to the harness for the signed-in person and answers what it answered.</summary>
    private async Task Pass(
        HttpContext http, string method, Func<string, string> path, bool body = false, byte[]? emptyBody = null)
    {
        if (await SignedInAsync(http) is not { } person)
            return;

        byte[]? json = null;
        if (body)
        {
            json = await ReadBytesAsync(http);
            if (json.Length == 0)
                json = emptyBody ?? json;
        }

        await ForwardAsync(http, () => harness.ForwardAsync(new HttpMethod(method), path(person.Subject), json, http.RequestAborted));
    }

    private async Task ForwardAsync(HttpContext http, Func<Task<HarnessReply>> send)
    {
        HarnessReply reply;
        try
        {
            reply = await send();
        }
        catch (HarnessException ex)
        {
            await RefuseAsync(http, ex);
            return;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        if (!reply.IsSuccess)
        {
            await RefuseAsync(http, HarnessClient.Refusal(reply.Status, reply.Body));
            return;
        }

        http.Response.StatusCode = reply.Status;
        if (reply.Body.Length > 0)
        {
            http.Response.ContentType = "application/json";
            await http.Response.Body.WriteAsync(reply.Body);
        }
    }

    // ---- shared -------------------------------------------------------------------------------

    private async Task<PluginPerson?> SignedInAsync(HttpContext http)
    {
        var person = await people.ResolveAsync(http);
        if (person is null || string.IsNullOrWhiteSpace(person.Subject))
        {
            http.Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
            await Refusals.WriteAsync(http.Response, StatusCodes.Status401Unauthorized, "Sign in to use the assistant.", "unauthorized");
            return null;
        }

        return person;
    }

    private Task RefuseAsync(HttpContext http, HarnessException ex)
    {
        if (Refusals.IsOperational(ex))
            logger.LogWarning("The harness could not serve {Path}: {Error}", http.Request.Path.Value, ex.Error);

        var (status, body) = Refusals.Describe(ex);
        return Refusals.WriteAsync(http.Response, status, body);
    }

    private static bool WantsStream(HttpContext http) =>
        http.Request.Headers.Accept.Any(v => v is not null && v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

    private static async Task<byte[]> ReadBytesAsync(HttpContext http)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        return buffer.ToArray();
    }

    private static async Task<T?> ReadAsync<T>(HttpContext http, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        var bytes = await ReadBytesAsync(http);
        if (bytes.Length == 0)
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

    private static Task WriteJsonAsync<T>(
        HttpResponse response, int status, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, type)).AsTask();
    }
}
