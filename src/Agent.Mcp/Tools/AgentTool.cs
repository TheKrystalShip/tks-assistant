using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// A tool of the agent as the server holds it. Only <see cref="AgentTool{TArgs}"/> derives from it.
/// </summary>
public abstract class AgentTool : McpServerTool
{
    private const int SentLimit = 300;

    private readonly Tool _tool;
    private readonly string[] _required;
    private readonly HashSet<string> _nullable;

    private protected AgentTool(AgentJson json, AgentToolDeclaration declaration, Type argumentsType)
        : this(json, declaration, argumentsType, packaged: false)
    {
    }

    /// <summary>
    /// A tool whose arguments, when <paramref name="packaged"/>, are a record of this package's own context rather than the
    /// product's, as the hidden storage tools' are.
    /// </summary>
    private protected AgentTool(AgentJson json, AgentToolDeclaration declaration, Type argumentsType, bool packaged)
    {
        Json = json;
        Declaration = declaration;

        if (!packaged && json.Product.GetTypeInfo(argumentsType) is null)
            throw new InvalidOperationException(
                $"The arguments of {declaration.Name} ({argumentsType.Name}) are not registered in {json.Product.GetType().Name}; "
                + $"add [JsonSerializable(typeof({argumentsType.Name}))].");

        var schema = AIJsonUtilities.CreateJsonSchema(argumentsType, serializerOptions: json.Options);
        _required = schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
            ? [.. required.EnumerateArray().Select(e => e.GetString()!)]
            : [];
        _nullable = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            foreach (var property in properties.EnumerateObject())
                if (AllowsNull(property.Value))
                    _nullable.Add(property.Name);

        var (readOnly, destructive) = declaration.Annotations;
        _tool = new Tool
        {
            Name = declaration.Name,
            Description = declaration.Description,
            InputSchema = schema,
            Annotations = new ToolAnnotations { ReadOnlyHint = readOnly, DestructiveHint = destructive },
            Meta = new JsonObject
            {
                [McpKeys.Tool] = JsonSerializer.SerializeToNode(declaration.ToSettings(), AgentMcpJsonContext.Default.ToolSettings),
            },
        };
    }

    /// <summary>The JSON the tool reads its arguments and writes its schema with.</summary>
    protected AgentJson Json { get; }

    /// <summary>What the tool's declaration says.</summary>
    public AgentToolDeclaration Declaration { get; }

    /// <inheritdoc />
    public sealed override Tool ProtocolTool => _tool;

    /// <inheritdoc />
    public sealed override IReadOnlyList<object> Metadata => [];

    private protected abstract ValueTask<ToolOutcome> RunAsync(JsonElement arguments, ToolContext context);

    /// <inheritdoc />
    public sealed override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var runtime = request.Services?.GetRequiredService<AgentMcpRuntime>()
            ?? throw new InvalidOperationException("The request has no services.");
        if (runtime.Identify(request.User) is not { Kind: CallerKind.Person, Person: { } person })
            throw new McpProtocolException("A tool is called with a person's token.", McpErrorCode.InvalidRequest);

        var call = ReadCall(request, runtime);
        var arguments = JsonSerializer.SerializeToElement(
            new Dictionary<string, JsonElement>(request.Params?.Arguments ?? new Dictionary<string, JsonElement>()),
            AgentMcpJsonContext.Default.DictionaryStringJsonElement);
        var hash = RequestStateSealer.HashArguments(arguments);
        var answers = ReadAnswers(request, runtime, person, hash);

        var context = new ToolContext(request, runtime, Declaration.Name, person, call, hash, answers, cancellationToken);
        try
        {
            if (_required.FirstOrDefault(name => !arguments.TryGetProperty(name, out var value)
                    || (value.ValueKind == JsonValueKind.Null && !_nullable.Contains(name))) is { } missing)
                return Render(ToolOutcome.Error($"The argument '{missing}' is required. You sent: {Sent(arguments)}"), runtime);

            return Render(await RunAsync(arguments, context).ConfigureAwait(false), runtime);
        }
        catch (ToolRefusal refusal)
        {
            return Render(ToolOutcome.Error(refusal.Message), runtime);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or McpProtocolException or InputRequiredException))
        {
            request.Services.GetService<ILoggerFactory>()?.CreateLogger("TheKrystalShip.Agent.Mcp")
                .LogError(ex, "{Tool} failed", Declaration.Name);
            return Render(ToolOutcome.Error($"{Declaration.Name} could not finish."), runtime);
        }
    }

    // A member typed to take null is present when sent as null: an undo call carries every member of the arguments it was made from.
    private static bool AllowsNull(JsonElement property) =>
        property.TryGetProperty("type", out var type)
        && (type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "null")
            : type.ValueKind == JsonValueKind.String && type.GetString() == "null");

    private static CallMeta ReadCall(RequestContext<CallToolRequestParams> request, AgentMcpRuntime runtime)
    {
        if (request.Params?.Meta?[McpKeys.Call] is not { } node)
            throw new McpProtocolException($"A tool call carries its provenance in _meta {McpKeys.Call}.", McpErrorCode.InvalidParams);
        try
        {
            return JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.CallMeta)
                ?? throw new McpProtocolException($"_meta {McpKeys.Call} is empty.", McpErrorCode.InvalidParams);
        }
        catch (JsonException)
        {
            throw new McpProtocolException($"_meta {McpKeys.Call} could not be read.", McpErrorCode.InvalidParams);
        }
    }

    // The answers a call carries: those its sealed state holds, then the person's answer to the one input request
    // the last round made. A state that is not this server's, names another person or call, or has run out ends the
    // call, so the harness sends it again without one and the tool asks again.
    private AnsweredInput[] ReadAnswers(
        RequestContext<CallToolRequestParams> request, AgentMcpRuntime runtime, SessionPerson person, string hash)
    {
        if (request.Params?.RequestState is not { } sealedState)
            return [];

        var state = RequestStateSealer.Open(sealedState, runtime.StateKey);
        if (state is null)
            throw ToolContext.AskExpired("The request state is not this server's own.");
        if (state.ExpiresAt <= runtime.Time.GetUtcNow())
            throw ToolContext.AskExpired("The request state has expired.");
        if (!string.Equals(state.Subject, person.Subject, StringComparison.Ordinal)
            || !string.Equals(state.Tool, Declaration.Name, StringComparison.Ordinal)
            || !string.Equals(state.ArgumentsHash, hash, StringComparison.Ordinal))
            throw ToolContext.AskExpired("The request state belongs to another person or call.");

        var answers = state.Answers.ToList();
        var key = "input-" + answers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (request.Params.InputResponses is { } responses && responses.TryGetValue(key, out var response))
        {
            var result = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
            answers.Add(new AnsweredInput
            {
                Key = key,
                Action = result?.Action ?? "cancel",
                Content = result?.Content is { } content ? new Dictionary<string, JsonElement>(content) : null,
                AskDigest = state.PendingKey == key ? state.PendingDigest : null,
            });
        }

        return [.. answers];
    }

    private protected static string Sent(JsonElement arguments)
    {
        var json = Contracts.CanonicalJson.Write(arguments);
        return json.Length <= SentLimit ? json : json[..SentLimit] + "…";
    }

    private static CallToolResult Render(ToolOutcome outcome, AgentMcpRuntime runtime)
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = outcome.Content }],
            IsError = outcome.IsError ? true : null,
        };
        if (outcome.Structured is { } structured)
            result.StructuredContent = structured;
        if (outcome.ToMeta() is { } meta)
            result.Meta = new JsonObject { [McpKeys.Result] = JsonSerializer.SerializeToNode(meta, AgentMcpJsonContext.Default.ResultMeta) };
        return result;
    }
}

/// <summary>
/// A tool of the agent: a <c>partial</c> type carrying <see cref="AgentToolAttribute"/> and a
/// <see cref="System.ComponentModel.DescriptionAttribute"/>, with <typeparamref name="TArgs"/> as its flat argument
/// record, which the product's JSON context registers. The package's source generator writes the constructor, the
/// schema and the settings; the type writes <see cref="RunAsync(TArgs, ToolContext)"/> and nothing else.
/// </summary>
/// <typeparam name="TArgs">The argument record. A non-nullable member without a default is required.</typeparam>
public abstract class AgentTool<TArgs> : AgentTool
    where TArgs : class
{
    private readonly JsonTypeInfo<TArgs> _arguments;

    /// <summary>Called by the constructor the generator writes.</summary>
    protected AgentTool(AgentJson json, AgentToolDeclaration declaration)
        : base(json, declaration, typeof(TArgs))
    {
        _arguments = json.Of<TArgs>();
    }

    /// <summary>Runs one call as the person in <paramref name="context"/>.</summary>
    protected abstract ValueTask<ToolOutcome> RunAsync(TArgs args, ToolContext context);

    private protected sealed override ValueTask<ToolOutcome> RunAsync(JsonElement arguments, ToolContext context)
    {
        TArgs args;
        try
        {
            args = JsonSerializer.Deserialize(arguments, _arguments) ?? throw new JsonException("The arguments are empty.");
        }
        catch (JsonException ex)
        {
            throw new ToolRefusal($"The arguments of {Declaration.Name} could not be read: {ex.Message} You sent: {Sent(arguments)}");
        }

        return RunAsync(args, context);
    }
}
