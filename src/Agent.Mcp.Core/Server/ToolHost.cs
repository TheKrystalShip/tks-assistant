using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>Who a tool call runs as, as the host that received it knows them.</summary>
public interface IToolCaller
{
    /// <summary>The caller's stable identity: what request state and an approval are bound to.</summary>
    string Subject { get; }

    /// <summary>Whether the caller may do <paramref name="action"/>.</summary>
    bool Holds(string action);
}

/// <summary>
/// The caller of a server that runs on the machine of the one person it serves, as a stdio server does: it holds every
/// action.
/// </summary>
/// <param name="Subject">The owner's identity.</param>
public sealed record LocalOwner(string Subject) : IToolCaller
{
    /// <inheritdoc />
    public bool Holds(string action) => true;
}

/// <summary>
/// What a transport supplies to the tools it serves: the caller of each call, the JSON and the clock, and, when the
/// host can carry an ask across calls, the keeper of request state. The server's services hold one.
/// </summary>
public interface IToolHost
{
    /// <summary>The JSON every tool reads its arguments and writes its schema with.</summary>
    AgentJson Json { get; }

    /// <summary>The clock.</summary>
    TimeProvider Time { get; }

    /// <summary>
    /// Whether every call carries its provenance (<see cref="McpKeys.Call"/>), as the harness's do. A call without it is
    /// refused when true, and runs with an empty <see cref="CallMeta"/> when false.
    /// </summary>
    bool RequiresCallMeta { get; }

    /// <summary>Keeps the state of an ask between the call that made it and the call that answers it; null when the host cannot.</summary>
    IRequestStates? States { get; }

    /// <summary>
    /// The caller of <paramref name="request"/>. A request this host does not admit to the tool ends with an
    /// <see cref="McpProtocolException"/>.
    /// </summary>
    IToolCaller Identify(RequestContext<CallToolRequestParams> request);
}

/// <summary>Keeps request state between the call that asks and the call that carries the answer.</summary>
public interface IRequestStates
{
    /// <summary>How long a state stays usable.</summary>
    TimeSpan Lifetime { get; }

    /// <summary>The text that carries <paramref name="state"/> to the client and back.</summary>
    string Seal(RequestState state);

    /// <summary>The state <paramref name="sealedState"/> carries, or null when it is not this host's own or cannot be read.</summary>
    RequestState? Open(string sealedState);
}

/// <summary>
/// The tools of a server whose caller is one fixed party and whose transport is no web host. Tools register through
/// <see cref="AddTool"/>, which the generated <c>AddGeneratedTools()</c> calls once for each declared tool.
/// </summary>
public interface IAgentToolRegistry
{
    /// <summary>Adds a tool, built with the JSON the server calls it with.</summary>
    IAgentToolRegistry AddTool(Func<AgentJson, AgentTool> create);
}

/// <summary>
/// The tools of a server that answers one local owner, such as a stdio server: the tools it declares, and the host
/// that serves them.
/// </summary>
/// <example>
/// <code>
/// var host = new LocalToolHost(new AgentToolSet { Json = MyJson.Default }.AddGeneratedTools(), new LocalOwner("me"));
/// builder.Services.AddSingleton&lt;IToolHost&gt;(host);
/// builder.Services.AddMcpServer().WithStdioServerTransport().WithTools(host.Tools);
/// </code>
/// </example>
public sealed class AgentToolSet : IAgentToolRegistry
{
    private readonly List<Func<AgentJson, AgentTool>> _tools = [];

    /// <summary>The product's own JSON context, declared with <c>JsonSerializerDefaults.Web</c>. Required.</summary>
    public JsonSerializerContext? Json { get; set; }

    internal IReadOnlyList<Func<AgentJson, AgentTool>> Tools => _tools;

    /// <summary>Adds a tool, built with the JSON the host calls it with.</summary>
    public AgentToolSet AddTool(Func<AgentJson, AgentTool> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        _tools.Add(create);
        return this;
    }

    /// <summary>
    /// Serves <paramref name="files"/> behind the harness's <c>read</c>, <c>write</c>, <c>edit</c>, <c>grep</c> and <c>glob</c>:
    /// adds the hidden storage tools (<see cref="AgentFileTools"/>). Where they stand, and whether they may be changed, is
    /// <see cref="AgentSettings.Mount"/>.
    /// </summary>
    public AgentToolSet AddAgentFiles(IAgentFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _tools.AddRange(AgentFilesTools.For(_ => files));
        return this;
    }

    IAgentToolRegistry IAgentToolRegistry.AddTool(Func<AgentJson, AgentTool> create) => AddTool(create);
}

/// <summary>
/// A host that admits every request as one caller and keeps no request state, so a tool that asks or questions ends
/// with a refusal that says so.
/// </summary>
public sealed class LocalToolHost : IToolHost
{
    /// <summary>Builds the tools of <paramref name="set"/> and serves them to <paramref name="owner"/>.</summary>
    public LocalToolHost(AgentToolSet set, IToolCaller owner, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(owner);
        if (set.Json is null)
            throw new InvalidOperationException("AgentToolSet.Json names the product's JSON context.");

        Owner = owner;
        Time = time ?? TimeProvider.System;
        Json = new AgentJson(set.Json);
        Tools = AgentTools.Create(set.Tools, Json);
    }

    /// <summary>The tools, in the order they declare.</summary>
    public IReadOnlyList<AgentTool> Tools { get; }

    /// <summary>The caller of every request.</summary>
    public IToolCaller Owner { get; }

    /// <inheritdoc />
    public AgentJson Json { get; }

    /// <inheritdoc />
    public TimeProvider Time { get; }

    /// <inheritdoc />
    public bool RequiresCallMeta => false;

    /// <inheritdoc />
    public IRequestStates? States => null;

    /// <inheritdoc />
    public IToolCaller Identify(RequestContext<CallToolRequestParams> request) => Owner;
}

/// <summary>Builds the tools a registry holds.</summary>
public static class AgentTools
{
    /// <summary>Builds every tool with <paramref name="json"/>, ordered by their declarations, and refuses a name declared twice.</summary>
    public static IReadOnlyList<AgentTool> Create(IEnumerable<Func<AgentJson, AgentTool>> factories, AgentJson json)
    {
        ArgumentNullException.ThrowIfNull(factories);
        ArgumentNullException.ThrowIfNull(json);
        var tools = factories.Select(create => create(json)).OrderBy(t => t.Declaration.Order).ToList();
        foreach (var duplicate in tools.GroupBy(t => t.Declaration.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException($"The tool name '{duplicate.Key}' is declared twice.");
        return tools;
    }
}
