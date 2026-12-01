using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Tools;

using ChangeEdit = TheKrystalShip.Agent.Contracts.ChangeEdit;
using QuestionAnswer = TheKrystalShip.Agent.Contracts.QuestionAnswer;
using QuestionOption = TheKrystalShip.Agent.Contracts.QuestionOption;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Runs an agent's tools on its MCP server as the person, with the product token the person's grant is traded for.
/// </summary>
/// <remarks>
/// <para>
/// <b>A call</b> carries <c>com.thekrystalship/call</c> (the conversation, the turn, the call, whether anyone started the
/// turn, the person's time zone). Its progress notifications reach the turn as the call's progress line; its result is
/// the server's <c>content</c>, with <c>isError</c>, and what only the person's surface reads in
/// <c>com.thekrystalship/result</c>: a card, an outcome, whether the turn ends, and the change the call made.
/// </para>
/// <para>
/// <b>An ask</b> (an elicitation carrying <c>com.thekrystalship/permission</c>) is answered by the permission engine, or
/// the person, and goes back as <c>accept { reply }</c>. <b>A question</b> (an elicitation without it) ends the call: the
/// server's request state and the form are kept with the call, the person is asked on the question card, and their next
/// message sends the call again with their answers. A request state the server no longer takes
/// (<c>com.thekrystalship/ask-expired</c>) sends the call again with none, and the tool asks again.
/// </para>
/// </remarks>
internal sealed class McpAgentTools(
    IOptions<AssistantOptions> options, GrantBook grants, AgentHttp http, ILogger<McpAgentTools> logger) : IAgentTools
{
    private const int MaxRounds = 3;

    // An agent with no server address is an in-process host's, whose tools reach it as tool.called frames.
    public bool Serves(string agent) =>
        options.Value.Agents.TryGetValue(agent, out var configured) && !string.IsNullOrWhiteSpace(configured.Url);

    public async Task<AgentCallResult> CallAsync(AgentCall call, IAgentCallSession session, CancellationToken cancellationToken)
    {
        var meta = new CallMeta
        {
            ConversationId = call.ConversationId,
            TurnId = call.TurnId,
            CallId = call.CallId,
            Attended = call.Attended,
            TimeZone = call.TimeZone,
        };
        return await RunAsync(call.Agent, call.Subject, call.Tool, call.Arguments, meta, session, call.Resume, cancellationToken);
    }

    public async Task<AgentCallResult> UndoAsync(
        string agent, string subject, string conversationId, JsonElement undo, CancellationToken cancellationToken)
    {
        var call = JsonSerializer.Deserialize(undo, AgentMcpJsonContext.Default.UndoCall);
        if (call is null || call.Tool.Length == 0)
            return AgentCallResult.Failure("The change holds no undo call.");

        var meta = new CallMeta
        {
            ConversationId = conversationId,
            TurnId = "undo",
            CallId = "undo_" + Guid.NewGuid().ToString("N"),
            Attended = true,
            TimeZone = "UTC",
        };
        var arguments = JsonSerializer.SerializeToElement(call.Arguments, AgentMcpJsonContext.Default.DictionaryStringJsonElement);
        return await RunAsync(agent, subject, call.Tool, arguments, meta, session: null, resume: null, cancellationToken);
    }

    private async Task<AgentCallResult> RunAsync(
        string agent, string subject, string tool, JsonElement arguments, CallMeta meta, IAgentCallSession? session, AgentResume? resume,
        CancellationToken cancellationToken)
    {
        var configured = options.Value.Agents[agent];
        var state = resume is null ? null : ResumeOf(resume);
        for (var round = 0; round < MaxRounds; round++)
        {
            string token;
            try
            {
                token = await grants.ProductTokenAsync(subject, configured.Audience, cancellationToken);
            }
            catch (AuthException ex) when (ex.Failure == AuthFailure.GrantEnded)
            {
                return new AgentCallResult
                {
                    GrantEnded = true,
                    Text = $"The assistant no longer has access to the person's {configured.Name} account. "
                        + "Tell them to sign in again, and that nothing was done.",
                };
            }
            catch (AuthException ex) when (ex.Failure == AuthFailure.NotEntitled)
            {
                return AgentCallResult.Failure($"The person does not have access to the {configured.Name} assistant, so nothing was done.");
            }
            catch (AuthException)
            {
                return AgentCallResult.Failure("The identity provider could not be reached, so nothing was done. Try again shortly.");
            }

            var questions = new QuestionCatch();
            await using var client = await ConnectAsync(configured, token, session, questions, cancellationToken);
            try
            {
                var progress = session is null ? null : RegisterProgress(client, session);
                await using var _ = progress;
                var result = await client.CallToolAsync(Request(tool, arguments, meta, state), cancellationToken);
                return Read(result);
            }
            catch (McpException) when (questions.Question is { } asked)
            {
                return QuestionResult(asked, tool);
            }
            catch (McpProtocolException ex) when (ex.Data.Contains(McpKeys.AskExpired))
            {
                // The server no longer takes the state it sealed: the call goes again from its start, and the tool asks again.
                logger.LogInformation("The state of {Tool} on {Agent} expired; calling it again", tool, agent);
                state = null;
                resume = null;
            }
            catch (McpProtocolException ex)
            {
                return AgentCallResult.Failure($"The {tool} tool could not run: {ex.Message}");
            }
            catch (McpException ex)
            {
                return AgentCallResult.Failure($"The {tool} tool could not run: {ex.Message}");
            }
            catch (HttpRequestException ex)
            {
                return AgentCallResult.Failure($"The {tool} tool could not be reached: {ex.Message}");
            }
        }

        return AgentCallResult.Failure($"The {tool} tool kept asking for a state it then refused, so nothing was done.");
    }

    private async Task<McpClient> ConnectAsync(
        AgentOptions agent, string token, IAgentCallSession? session, QuestionCatch questions, CancellationToken cancellationToken)
    {
        var handlers = new McpClientHandlers
        {
            ElicitationHandler = (request, ct) => AnswerAsync(request, session, ct),
        };
        return await McpConnection.OpenAsync(http, agent, token, handlers, questions, cancellationToken);
    }

    // An ask the harness answers: the rules or the person decide. With nobody to ask (an undo) it is refused.
    private static async ValueTask<ElicitResult> AnswerAsync(ElicitRequestParams? request, IAgentCallSession? session, CancellationToken cancellationToken)
    {
        if (request?.Meta?[McpKeys.Permission] is not { } node
            || JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.PermissionAskPost) is not { } ask)
            return new ElicitResult { Action = "decline" };

        var reply = session is null ? PermissionReplies.Reject : await session.AskAsync(ask, cancellationToken);
        return new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement>
            {
                [McpKeys.ReplyProperty] = JsonSerializer.SerializeToElement(reply, AgentMcpJsonContext.Default.String),
            },
        };
    }

    private static IAsyncDisposable RegisterProgress(McpClient client, IAgentCallSession session) =>
        client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (notification, _) =>
            {
                if (notification.Params?.Deserialize(ProgressInfo) is { } reported)
                    session.Progress(TextOf(reported.Progress));
                return default;
            });

    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<ProgressNotificationParams> ProgressInfo =
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ProgressNotificationParams>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ProgressNotificationParams));

    private static string TextOf(ProgressNotificationValue progress) =>
        progress.Message is { Length: > 0 } message
            ? message
            : progress.Total is { } total
                ? $"{progress.Progress:0.##} of {total:0.##}"
                : $"{progress.Progress:0.##}";

    private static CallToolRequestParams Request(string tool, JsonElement arguments, CallMeta meta, ResumeState? state)
    {
        var flat = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (arguments.ValueKind == JsonValueKind.Object)
            foreach (var property in arguments.EnumerateObject())
                flat[property.Name] = property.Value.Clone();

        var request = new CallToolRequestParams
        {
            Name = tool,
            Arguments = flat,
            Meta = new JsonObject
            {
                ["progressToken"] = "progress-" + meta.CallId,
                [McpKeys.Call] = JsonSerializer.SerializeToNode(meta, AgentMcpJsonContext.Default.CallMeta),
            },
        };
        if (state is not null)
        {
            request.RequestState = state.RequestState;
            request.InputResponses = new Dictionary<string, InputResponse>
            {
                [state.InputKey] = InputResponse.FromElicitResult(state.Answer),
            };
        }

        return request;
    }

    // What the call sends again with after a question: the server's state, and the person's answers as the form's content.
    private sealed record ResumeState(string? RequestState, string InputKey, ElicitResult Answer);

    private static ResumeState? ResumeOf(AgentResume resume)
    {
        if (resume.Payload is not { } payload
            || JsonSerializer.Deserialize(payload, AssistantJsonContext.Default.QuestionResume) is not { } kept)
            return null;

        var content = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var i = 0; i < kept.Fields.Length && i < resume.Answers.Count; i++)
        {
            var field = kept.Fields[i];
            var answer = resume.Answers[i];
            if (ValueOf(field, answer) is { } value)
                content[field.Key] = value;
        }

        return new ResumeState(
            kept.RequestState, kept.InputKey,
            content.Count == 0 ? new ElicitResult { Action = "decline" } : new ElicitResult { Action = "accept", Content = content });
    }

    // A person's answer as the form's value: a choice by the option's value, several as a list, free text as written.
    private static JsonElement? ValueOf(Assistant.QuestionField field, QuestionAnswer answer)
    {
        string? Value(string label) => field.Options.FirstOrDefault(o => o.Title == label)?.Value;
        switch (field.Kind)
        {
            case "multiple":
            {
                var values = answer.Labels.Select(Value).Where(v => v is not null).Select(v => v!).ToArray();
                return values.Length == 0 ? null : JsonSerializer.SerializeToElement(values, AssistantJsonContext.Default.StringArray);
            }

            case "single":
            {
                var picked = answer.Labels.Count > 0 ? Value(answer.Labels[0]) : answer.Text;
                return picked is null ? null : JsonSerializer.SerializeToElement(picked, AgentMcpJsonContext.Default.String);
            }

            default:
            {
                var text = answer.Text ?? (answer.Labels.Count > 0 ? answer.Labels[0] : null);
                return text is null ? null : JsonSerializer.SerializeToElement(text, AgentMcpJsonContext.Default.String);
            }
        }
    }

    // The call ends on the server's question: the person is asked on the question card, and the call waits for their answers.
    private static AgentCallResult QuestionResult(CapturedQuestion asked, string tool)
    {
        var fields = new List<Assistant.QuestionField>();
        var questions = new List<AskedQuestion>();
        var properties = asked.Request.RequestedSchema?.Properties ?? new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>();
        var message = asked.Request.Message?.Trim() ?? "";
        foreach (var (key, schema) in properties)
        {
            var (kind, options) = schema switch
            {
                ElicitRequestParams.TitledSingleSelectEnumSchema s => ("single", s.OneOf.Select(o => new QuestionChoice { Value = o.Const, Title = o.Title }).ToArray()),
                ElicitRequestParams.UntitledSingleSelectEnumSchema s => ("single", s.Enum.Select(o => new QuestionChoice { Value = o, Title = o }).ToArray()),
                ElicitRequestParams.TitledMultiSelectEnumSchema m => ("multiple", m.Items.AnyOf.Select(o => new QuestionChoice { Value = o.Const, Title = o.Title }).ToArray()),
                ElicitRequestParams.UntitledMultiSelectEnumSchema m => ("multiple", m.Items.Enum.Select(o => new QuestionChoice { Value = o, Title = o }).ToArray()),
                _ => ("text", []),
            };
            var title = string.IsNullOrWhiteSpace(schema.Title) ? key : schema.Title!.Trim();
            fields.Add(new Assistant.QuestionField { Key = key, Title = title, Kind = kind, Options = options });

            // The form's message is the question when the form is one property, which its title then labels.
            var alone = properties.Count == 1 && message.Length > 0;
            questions.Add(new AskedQuestion
            {
                Question = alone ? message : title,
                Header = alone && title.Length <= 30 ? title : null,
                Options = [.. options.Select(o => new QuestionOption { Label = o.Title })],
                Multiple = kind == "multiple",
                Custom = kind == "text",
            });
        }

        var resume = new QuestionResume { RequestState = asked.RequestState, InputKey = asked.InputKey, Fields = [.. fields] };
        return new AgentCallResult
        {
            Question = new ToolAsk
            {
                Questions = questions,
                Resume = JsonSerializer.SerializeToElement(resume, AssistantJsonContext.Default.QuestionResume),
            },
        };
    }

    private static AgentCallResult Read(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        var meta = result.Meta?[McpKeys.Result] is { } node
            ? JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.ResultMeta)
            : null;
        return new AgentCallResult
        {
            Text = text,
            IsError = result.IsError == true,
            Card = meta?.Card,
            Outcome = meta?.Outcome,
            Terminate = meta?.Terminate == true,
            Change = meta?.Change is { } change && result.IsError != true
                ? new AgentChange
                {
                    Verb = change.Verb,
                    Subject = change.Subject,
                    Target = change.Target,
                    Summary = change.Summary,
                    Edits = change.Edits,
                    Undo = JsonSerializer.SerializeToElement(change.Undo, AgentMcpJsonContext.Default.UndoCall),
                }
                : null,
        };
    }
}
