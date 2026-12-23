using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a tool call knows and can do: the caller it runs as, the call's provenance, and the means to ask them
/// before changing anything, to question them, to report a change and its undo, and to report progress.
/// </summary>
/// <remarks>
/// An ask or a question ends the call with an input-required result, and the harness sends the call again with the
/// answer. The tool then runs again from its start, so nothing before an ask or a question may change the world.
/// </remarks>
public sealed class ToolContext
{
    private readonly RequestContext<CallToolRequestParams> _request;
    private readonly IToolHost _host;
    private readonly string _argumentsHash;
    private readonly AnsweredInput[] _answers;
    private int _next;

    internal ToolContext(
        RequestContext<CallToolRequestParams> request, IToolHost host, string tool, IToolCaller caller,
        CallMeta call, string argumentsHash, AnsweredInput[] answers, CancellationToken cancellationToken)
    {
        _request = request;
        _host = host;
        ToolName = tool;
        Caller = caller;
        Call = call;
        _argumentsHash = argumentsHash;
        _answers = answers;
        CancellationToken = cancellationToken;
    }

    /// <summary>The tool being called.</summary>
    public string ToolName { get; }

    /// <summary>The caller the call runs as: their subject and the actions they hold.</summary>
    public IToolCaller Caller { get; }

    /// <summary>The call's provenance: the conversation, the turn, the call, whether a person started the turn, and their time zone.</summary>
    public CallMeta Call { get; }

    /// <summary>The services of the request.</summary>
    public IServiceProvider Services => _request.Services ?? throw new InvalidOperationException("The request has no services.");

    /// <summary>Ends with the call.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Time => _host.Time;

    /// <summary>The product's JSON options, for types its context registers.</summary>
    public AgentJson Json => _host.Json;

    /// <summary>Whether the caller holds <paramref name="action"/>.</summary>
    public bool Holds(string action) => Caller.Holds(action);

    /// <summary>Ends the call as a refusal naming what the person lacks, unless they hold <paramref name="action"/>.</summary>
    public void Require(string action, string? lacks = null)
    {
        if (!Caller.Holds(action))
            throw new ToolRefusal(lacks ?? $"You are not allowed to do this: it needs the action {action}.");
    }

    /// <summary>
    /// Asks the person's leave. Answered, it returns their reply; before that it ends the call with the ask, and
    /// the call runs again with the answer.
    /// </summary>
    /// <remarks>
    /// An answer is bound to the content the person was shown (permission, patterns, always, title, summary and
    /// edits). When the call runs again and asks something else, because the world changed between the ask and the
    /// answer, the old answer is not used: the person is asked again, shown what now runs.
    /// </remarks>
    public ValueTask<AskReply> AskAsync(PermissionAskPost ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        var key = NextKey();
        var withPermission = string.IsNullOrWhiteSpace(ask.Permission) ? ask with { Permission = ToolName } : ask;
        var digest = DigestOf(withPermission);
        var earlier = Answered(key);
        if (earlier is not null && string.Equals(earlier.AskDigest, digest, StringComparison.Ordinal))
            return ValueTask.FromResult(ReplyOf(earlier));

        // An earlier ask answered with other content is put again, and says so.
        var reasked = earlier?.AskDigest is not null;

        var parameters = new ElicitRequestParams
        {
            Message = string.IsNullOrWhiteSpace(ask.Summary) ? ask.Title : ask.Summary!,
            RequestedSchema = new()
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    [McpKeys.ReplyProperty] = new ElicitRequestParams.UntitledSingleSelectEnumSchema
                    {
                        Title = "Reply",
                        Enum = [ReplyText(AskReply.Once), ReplyText(AskReply.Always), ReplyText(AskReply.Reject)],
                    },
                },
                Required = [McpKeys.ReplyProperty],
            },
            Meta = new JsonObject
            {
                [McpKeys.Permission] = JsonSerializer.SerializeToNode(
                    reasked ? withPermission with { Reasked = true } : withPermission, AgentMcpCoreJsonContext.Default.PermissionAskPost),
            },
        };
        throw InputRequired(key, parameters, digest);
    }

    /// <summary>
    /// Questions the person, drawn as the chat's question card: one to four properties, each a single choice or a
    /// multiple choice of two to six options, or free text. Never for a secret. Returns null when the person
    /// dismissed the question.
    /// </summary>
    public ValueTask<QuestionAnswer?> AskQuestionAsync(string message, params QuestionField[] fields)
    {
        QuestionLimits.Check(message, fields);
        var key = NextKey();
        if (Answered(key) is { } answered)
        {
            return ValueTask.FromResult<QuestionAnswer?>(
                answered is { Action: "accept", Content: { } content } ? new QuestionAnswer(content) : null);
        }

        var properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>();
        foreach (var field in fields)
        {
            properties[field.Key] = field switch
            {
                ChoiceQuestion c => new ElicitRequestParams.TitledSingleSelectEnumSchema
                {
                    Title = c.Title,
                    OneOf = [.. c.Options.Select(o => new ElicitRequestParams.EnumSchemaOption { Const = o.Value, Title = o.Title })],
                },
                MultiChoiceQuestion m => new ElicitRequestParams.TitledMultiSelectEnumSchema
                {
                    Title = m.Title,
                    Items = new ElicitRequestParams.TitledEnumItemsSchema
                    {
                        AnyOf = [.. m.Options.Select(o => new ElicitRequestParams.EnumSchemaOption { Const = o.Value, Title = o.Title })],
                    },
                },
                _ => new ElicitRequestParams.StringSchema { Title = field.Title },
            };
        }

        throw InputRequired(key, new ElicitRequestParams
        {
            Message = message,
            RequestedSchema = new() { Properties = properties, Required = [.. fields.Select(f => f.Key)] },
        }, digest: null);
    }

    /// <summary>The undo call for a change: the hidden tool <paramref name="tool"/> and its arguments, through the product's context.</summary>
    public UndoCall Undo<TArgs>(string tool, TArgs arguments)
        where TArgs : class => new() { Tool = tool, Arguments = Flat(arguments) };

    /// <summary>
    /// Work that goes on after this call (<see cref="ToolOutcome.WithWork"/>): the hidden read tool <paramref name="readTool"/>
    /// answers how it stands, called with <paramref name="arguments"/>, which name the work and from where on what ended is news.
    /// The read's own answer gives the work again with what it found: <paramref name="news"/> (one of <see cref="WorkNews"/>),
    /// whether it is <paramref name="over"/>, and when to look <paramref name="next"/>.
    /// </summary>
    public OngoingWork Work<TArgs>(
        string id, string title, string readTool, TArgs arguments, string? news = null, bool over = false, TimeSpan? next = null)
        where TArgs : class => new()
        {
            Id = id,
            Title = title,
            Read = new WorkRead { Tool = readTool, Arguments = Flat(arguments) },
            News = news,
            Over = over ? true : null,
            NextSeconds = next is { } wait ? Math.Max(1, (int)wait.TotalSeconds) : null,
        };

    private Dictionary<string, JsonElement> Flat<TArgs>(TArgs arguments)
        where TArgs : class
    {
        var element = JsonSerializer.SerializeToElement(arguments, _host.Json.Of<TArgs>());
        var flat = new Dictionary<string, JsonElement>();
        foreach (var property in element.EnumerateObject())
            flat[property.Name] = property.Value.Clone();
        return flat;
    }

    /// <summary>
    /// The result of a reversible call: the text the model reads and, in <c>com.thekrystalship/result</c>, the change
    /// and the call that reverses it.
    /// </summary>
    public ToolOutcome Changed(
        string verb, string subject, string summary, UndoCall undo,
        string? target = null, IReadOnlyList<ChangeEdit>? edits = null, string? text = null) =>
        ToolOutcome.Text(text ?? summary).WithChange(new Change
        {
            Verb = verb,
            Subject = subject,
            Target = target,
            Summary = summary,
            Edits = edits is null ? null : [.. edits],
            Undo = undo,
        });

    /// <summary>A result whose text is <paramref name="value"/> as JSON, with the value as the call's structured content.</summary>
    public ToolOutcome Ok<T>(T value)
    {
        var info = _host.Json.Of<T>();
        var element = JsonSerializer.SerializeToElement(value, info);
        return ToolOutcome.Text(JsonSerializer.Serialize(value, info)).WithStructured(element);
    }

    /// <summary>A card for <see cref="ToolOutcome.WithCard"/>, from a type the product's context registers.</summary>
    public JsonElement Card<T>(T value) => JsonSerializer.SerializeToElement(value, _host.Json.Of<T>());

    /// <summary>Reports progress of a long call: each report resets the call's timeout and reaches the person as its progress line.</summary>
    public async ValueTask ReportProgressAsync(float progress, float? total = null, string? message = null)
    {
        if (_request.Params?.ProgressToken is not { } token)
            return;
        await _request.Server.NotifyProgressAsync(
            token, new ProgressNotificationValue { Progress = progress, Total = total, Message = message },
            cancellationToken: CancellationToken).ConfigureAwait(false);
    }

    private string NextKey() => "input-" + _next++.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private AnsweredInput? Answered(string key)
    {
        var index = _next - 1;
        if (index >= _answers.Length)
            return null;
        // A call that asks in a different order than the state recorded is not the call the state was sealed for.
        return _answers[index].Key == key ? _answers[index] : throw AskExpired("The state does not match the call.");
    }

    private static AskReply ReplyOf(AnsweredInput answered)
    {
        if (answered.Action != "accept" || answered.Content is null
            || !answered.Content.TryGetValue(McpKeys.ReplyProperty, out var reply) || reply.ValueKind != JsonValueKind.String)
            return AskReply.Reject;
        return reply.GetString() switch
        {
            "once" => AskReply.Once,
            "always" => AskReply.Always,
            _ => AskReply.Reject,
        };
    }

    private static string ReplyText(AskReply reply) => reply switch
    {
        AskReply.Once => PermissionReplies.Once,
        AskReply.Always => PermissionReplies.Always,
        _ => PermissionReplies.Reject,
    };

    private static string DigestOf(PermissionAskPost ask)
    {
        var content = new AskContent
        {
            Permission = ask.Permission ?? "",
            Patterns = [.. ask.Patterns],
            Always = [.. ask.Always ?? ask.Patterns],
            Title = ask.Title,
            Summary = ask.Summary,
            Edits = ask.Edits is null ? null : [.. ask.Edits],
        };
        return Convert.ToHexStringLower(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content, AgentMcpCoreJsonContext.Default.AskContent)));
    }

    // The state keeps the answers given before this input request, which is the call's next: an answer to an ask
    // that no longer matches is dropped with every answer after it.
    private Exception InputRequired(string key, ElicitRequestParams parameters, string? digest)
    {
        if (!_request.Server.IsMrtrSupported)
            return new ToolRefusal("This client cannot answer the person's ask, so nothing was done.");
        if (_host.States is not { } states)
            return new ToolRefusal("This server cannot carry the person's ask to an answer, so nothing was done.");

        var state = new RequestState
        {
            Subject = Caller.Subject,
            Tool = ToolName,
            ArgumentsHash = _argumentsHash,
            Answers = [.. _answers.Take(_next - 1)],
            PendingKey = key,
            PendingDigest = digest,
            ExpiresAt = _host.Time.GetUtcNow() + states.Lifetime,
        };
        return new InputRequiredException(
            new Dictionary<string, InputRequest> { [key] = InputRequest.ForElicitation(parameters) },
            states.Seal(state));
    }

    internal static McpProtocolException AskExpired(string message)
    {
        var exception = new McpProtocolException(message, McpErrorCode.InvalidParams);
        exception.Data[McpKeys.AskExpired] = JsonSerializer.SerializeToElement(true, AgentMcpCoreJsonContext.Default.Boolean);
        return exception;
    }
}
