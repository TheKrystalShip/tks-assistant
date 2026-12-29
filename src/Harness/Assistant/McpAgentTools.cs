using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Attachments;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

using ChangeEdit = TheKrystalShip.Agent.Contracts.ChangeEdit;
using QuestionAnswer = TheKrystalShip.Agent.Contracts.QuestionAnswer;
using QuestionOption = TheKrystalShip.Agent.Contracts.QuestionOption;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Runs an agent's tools on its MCP server as the person, with the headers the agent's configuration gives for the call.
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
    IOptions<AssistantOptions> options, IOptions<HarnessOptions> harness, PictureReading pictures, AgentHeaders headers, AgentLinks links,
    ILogger<McpAgentTools> logger) : IAgentTools
{
    private const int MaxRounds = 3;

    // The running turns that called an agent which is a program, which is told when they end.
    private readonly ConcurrentDictionary<string, byte> _called = new(StringComparer.Ordinal);

    // An agent with no server address is an in-process host's, whose tools reach it as tool.called frames.
    public bool Serves(string agent) =>
        options.Value.Agents.TryGetValue(agent, out var configured) && configured.HasServer;

    public async Task<AgentCallResult> CallAsync(AgentCall call, IAgentCallSession session, CancellationToken cancellationToken)
    {
        var meta = new CallMeta
        {
            ConversationId = call.ConversationId,
            TurnId = call.TurnId,
            CallId = call.CallId,
            Attended = call.Attended,
            TimeZone = call.TimeZone,
            TurnStartedAt = call.TurnStartedAt,
            AskedAt = call.AskedAt,
        };
        if (options.Value.Agents[call.Agent].IsProgram)
            _called.TryAdd(call.TurnId, 0);
        return await RunAsync(call.Agent, call.Subject, call.Tool, call.Arguments, meta, session, call.Resume, cancellationToken);
    }

    public async Task TurnEndedAsync(string agent, string conversationId, string turnId)
    {
        // A program that has exited since has nothing left to put away, and is not started to hear it.
        if (!_called.TryRemove(turnId, out _) || links.Open(agent) is not { } link)
            return;
        try
        {
            await link.Client.SendNotificationAsync(
                McpKeys.TurnEnded, new TurnEnded { ConversationId = conversationId, TurnId = turnId }, AgentMcpCoreJsonContext.Default.Options);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            logger.LogInformation("{Agent} was not told that turn {Turn} ended: {Reason}", agent, turnId, ex.Message);
        }
    }

    public async Task<AgentCallResult> UndoAsync(
        string agent, string subject, string conversationId, JsonElement undo, string timeZone, IAgentCallSession session,
        CancellationToken cancellationToken)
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
            TimeZone = timeZone,
        };
        var arguments = JsonSerializer.SerializeToElement(call.Arguments, AgentMcpJsonContext.Default.DictionaryStringJsonElement);
        return await RunAsync(agent, subject, call.Tool, arguments, meta, session, resume: null, cancellationToken);
    }

    private async Task<AgentCallResult> RunAsync(
        string agent, string subject, string tool, JsonElement arguments, CallMeta meta, IAgentCallSession? session, AgentResume? resume,
        CancellationToken cancellationToken)
    {
        var configured = options.Value.Agents[agent];
        var state = resume is null ? null : ResumeOf(resume);
        for (var round = 0; round < MaxRounds; round++)
        {
            IReadOnlyDictionary<string, string> sent;
            AgentLink link;
            try
            {
                sent = await headers.ForPersonAsync(agent, subject, meta.Attended, cancellationToken);
                link = await links.LinkAsync(agent, cancellationToken);
            }
            catch (AgentRefusedException ex)
            {
                return ex.Refusal.Lasting ? AgentCallResult.AccessRefused(ex.Refusal) : AgentCallResult.Failure(ex.Refusal.Text);
            }
            catch (Exception ex) when (Unreachable(ex))
            {
                logger.LogWarning("Could not reach {Agent} for {Tool}: {Reason}", agent, tool, ex.Message);
                return AgentCallResult.Failure($"The {tool} tool could not be reached, so nothing was done: {ex.Message}");
            }

            var scope = new CallScope(
                sent, session, CallScope.ProgressTokenOf(meta.CallId), ct => headers.ForPersonAsync(agent, subject, meta.Attended, ct));
            try
            {
                var result = await link.RunAsync(scope, client => client.CallToolAsync(Request(tool, arguments, meta, state), cancellationToken).AsTask());
                return await ReadAsync(result, agent, tool, cancellationToken);
            }
            catch (AgentRefusedException ex)
            {
                return ex.Refusal.Lasting ? AgentCallResult.AccessRefused(ex.Refusal) : AgentCallResult.Failure(ex.Refusal.Text);
            }
            catch (McpException) when (scope.Unsupported is { } unsupported)
            {
                return AgentCallResult.Failure($"The {tool} tool could not finish: {unsupported} Nothing was done. Tell the person it cannot be done here.");
            }
            catch (McpException) when (scope.Question is { } asked)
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
            catch (Exception ex) when (Unreachable(ex))
            {
                return AgentCallResult.Failure($"The {tool} tool gave no answer: {ex.Message}") with { Unanswered = true };
            }
        }

        return AgentCallResult.Failure($"The {tool} tool kept asking for a state it then refused, so nothing was done.");
    }

    // What reaching an agent fails with: its server down or not answering, or its program not starting or ending mid-call.
    private static bool Unreachable(Exception ex) =>
        ex is HttpRequestException or TimeoutException or IOException;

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
                ["progressToken"] = CallScope.ProgressTokenOf(meta.CallId),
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
                ElicitRequestParams.StringSchema => ("text", []),
                _ => ("unsupported", []),
            };
            if (kind == "unsupported")
                return AgentCallResult.Failure(
                    $"The {tool} tool asked for \"{(string.IsNullOrWhiteSpace(schema.Title) ? key : schema.Title!.Trim())}\" as a number or a yes or no, "
                    + "which the chat cannot put to a person. Nothing was done. Tell the person it cannot be done here.");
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

    private async Task<AgentCallResult> ReadAsync(CallToolResult result, string agent, string tool, CancellationToken cancellationToken)
    {
        var read = Read(result);
        var blocks = result.Content.OfType<ImageContentBlock>().ToList();
        if (blocks.Count == 0 || read.IsError)
            return read;

        var shown = Shown(blocks, tool, harness.Value.Attachments, await pictures.ReadsAsync(cancellationToken));
        foreach (var refused in shown.Refused)
            logger.LogWarning("A picture {Tool} of {Agent} returned is not shown: {Reason}", tool, agent, refused);
        return read with
        {
            Text = shown.Note is { } note ? (read.Text.Length == 0 ? note : read.Text.TrimEnd('\n') + "\n\n" + note) : read.Text,
            Images = shown.Images.Count == 0 ? null : shown.Images,
        };
    }

    /// <summary>What a result's pictures come to: those shown, the line the model reads of those that are not, and why each was not.</summary>
    internal sealed record ShownPictures(IReadOnlyList<LlmImage> Images, string? Note, IReadOnlyList<string> Refused);

    /// <summary>
    /// The pictures of <paramref name="tool"/>'s result the model is shown: each a PNG or a JPEG within what a picture a
    /// person attaches may be (<paramref name="limits"/>), and as many as a message carries. A model that reads no
    /// pictures is shown none and told it was given one it cannot see.
    /// </summary>
    internal static ShownPictures Shown(IReadOnlyList<ImageContentBlock> blocks, string tool, AttachmentOptions limits, bool reads)
    {
        if (!reads)
        {
            var count = blocks.Count == 1 ? "a picture" : $"{blocks.Count} pictures";
            return new ShownPictures([], $"[{tool} returned {count}, which you cannot see: this assistant reads no pictures.]", []);
        }

        var images = new List<LlmImage>();
        var refused = new List<string>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var name = blocks.Count == 1 ? $"the picture {tool} returned" : $"picture {i + 1} {tool} returned";
            if (images.Count == limits.MaxImages)
            {
                refused.Add($"`{name}` is past the {limits.MaxImages} pictures a result may show.");
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = blocks[i].DecodedData.ToArray();
            }
            catch (FormatException)
            {
                refused.Add($"`{name}` is not base64.");
                continue;
            }

            var (taken, refusal) = AttachmentIntake.Picture(bytes, name, limits);
            if (taken is null)
            {
                refused.Add(refusal!);
                continue;
            }

            images.Add(new LlmImage(taken.MimeType, taken.Bytes, name)
            {
                HiddenAs = $"[You looked at {name} here. It is no longer shown to you; call {tool} again to see it.]",
            });
        }

        var note = refused.Count == 0 ? null : string.Join("\n", refused.Select(r => $"[{r} It is not shown to you.]"));
        return new ShownPictures(images, note, refused);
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
            Refused = result.IsError == true && meta?.Refused == true,
            Card = meta?.Card,
            Outcome = meta?.Outcome,
            Terminate = meta?.Terminate == true,
            OverWithin = meta?.OverWithin is > 0 and var over && result.IsError != true ? TimeSpan.FromSeconds(over) : null,
            Progress = result.IsError == true ? null : meta?.Progress,
            Work = meta?.Work is { Id.Length: > 0, Read.Tool.Length: > 0 } work && result.IsError != true
                ? new AgentWork(
                    work.Id, work.Title, work.Read.Tool,
                    JsonSerializer.SerializeToElement(work.Read.Arguments, AgentMcpJsonContext.Default.DictionaryStringJsonElement),
                    News: !string.IsNullOrEmpty(work.News), Tell: !string.IsNullOrEmpty(work.News) && work.News != WorkNews.Step,
                    Over: work.Over == true, Next: work.NextSeconds is > 0 and var next ? TimeSpan.FromSeconds(next) : null)
                : null,
            Helper = meta?.Helper is { Name.Length: > 0, Prompt.Length: > 0 } helper && result.IsError != true
                ? new AgentHelperStart(helper.Name, helper.Description, helper.Prompt)
                : null,
            Knowledge = meta?.Knowledge is { Subject.Length: > 0 } knowledge && result.IsError != true
                ? new AgentKnowledgeReference(knowledge.Subject, knowledge.About, knowledge.Replace, knowledge.Missing)
                : null,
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
