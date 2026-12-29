using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;

using ToolClasses = TheKrystalShip.Agent.Contracts.ToolClasses;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Reads each agent's definition from its MCP server, with the headers of a call that acts for nobody, and registers it as the profile the
/// agent's turns run on. A definition is the same for everyone, so an agent is one prompt family: a changed definition has
/// a new content hash and so a new family, and what was cached for the old one is left to age.
/// </summary>
/// <remarks>
/// The definition is the server's instructions, its <c>com.thekrystalship/agent</c> settings (the mount of its files among
/// them), its tools with their annotations and <c>com.thekrystalship/tool</c> settings, and its skills. A tool the server
/// marks hidden (an undo tool, a storage tool behind the mount) is never offered to the model. A read that fails leaves the profile registered before standing.
/// </remarks>
internal sealed class AgentDefinitions(
    AgentHeaders headers, AgentLinks links, LocalHarness harness, Profiles.ProfileRegistry registry, IOptions<AssistantOptions> options,
    TimeProvider clock, ILogger<AgentDefinitions> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AgentInfo> _info = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _ttl = new(StringComparer.Ordinal);

    // How many reads in a row found nobody to answer, by agent.
    private readonly Dictionary<string, int> _unanswered = new(StringComparer.Ordinal);

    /// <summary>The agents, with where each one's definition stands.</summary>
    public IReadOnlyList<AgentInfo> All()
    {
        lock (_gate)
            return [.. options.Value.Agents.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => InfoOf(a.Key, a.Value))];
    }

    /// <summary>
    /// How long the agent's last definition may be trusted. After a read that failed, how long until the next: the retry
    /// interval, or, while nobody answers at all, a second, then twice as long each time up to that interval. The harness
    /// starts before what it reads from (the front, whose header source it asks, and an agent's server of the same
    /// machine), and an agent is unavailable to everyone until its first definition is read.
    /// </summary>
    public TimeSpan NextRead(string agent)
    {
        lock (_gate)
        {
            if (_ttl.TryGetValue(agent, out var ttl))
                return ttl;
            var retry = options.Value.DefinitionRetry;
            if (_unanswered.GetValueOrDefault(agent) is not (> 0 and var times))
                return retry;
            var wait = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(times - 1, 30)));
            return wait < retry ? wait : retry;
        }
    }

    /// <summary>
    /// Reads the agent's definition and registers it. Answers where the definition stands afterwards: a failed read is
    /// in <see cref="AgentInfo.Problem"/> and leaves the earlier profile in force.
    /// </summary>
    public async Task<AgentInfo> ReadAsync(string agent, CancellationToken cancellationToken)
    {
        var configured = options.Value.Agents[agent];
        try
        {
            var (profile, ttl) = await DefineAsync(agent, configured, cancellationToken);
            var registered = await harness.RegisterProfileAsync(agent, profile, cancellationToken);
            if (registered.Refusal is { } refusal)
                throw new InvalidOperationException(
                    "The definition is not a profile: " + string.Join("; ", refusal.Problems ?? [refusal.Message ?? refusal.Error]));

            lock (_gate)
            {
                _info[agent] = new AgentInfo
                {
                    Id = agent,
                    Name = configured.Name,
                    ProfileHash = registered.Value,
                    ReadAt = clock.GetUtcNow(),
                };
                _ttl[agent] = ttl;
                _unanswered.Remove(agent);
            }

            logger.LogInformation("Read the definition of {Agent} as {Hash}", agent, registered.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
            {
                var before = _info.GetValueOrDefault(agent);
                _info[agent] = new AgentInfo
                {
                    Id = agent,
                    Name = configured.Name,
                    ProfileHash = before?.ProfileHash,
                    ReadAt = before?.ReadAt,
                    Problem = ex is AgentRefusedException or TimeoutException or IOException or InvalidOperationException or McpException or HttpRequestException or JsonException
                        ? ex.Message
                        : ex.GetType().Name,
                };
                _ttl.Remove(agent);
                if (Unanswered(configured, ex))
                    _unanswered[agent] = _unanswered.GetValueOrDefault(agent) + 1;
                else
                    _unanswered.Remove(agent);
            }

            logger.LogWarning("Could not read the definition of {Agent}: {Reason}", agent, ex.Message);
        }

        lock (_gate)
            return InfoOf(agent, configured);
    }

    // Whether nobody answered the read: the header source or the server could not be reached, or did not answer in time. One
    // that answered with an error is up, and will answer the same a second later. A program is started, not reached, and
    // each try starts it again.
    private static bool Unanswered(AgentOptions configured, Exception ex) =>
        ex is AgentRefusedException { Unanswered: true }
        || (!configured.IsProgram && ex is TimeoutException or HttpRequestException { StatusCode: null });

    private static readonly JsonElement EmptySchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    // The hash is the agent's current profile, which a tool switch moves without a read of the definition; the memory
    // switch is that profile's.
    private AgentInfo InfoOf(string agent, AgentOptions configured) =>
        _info.GetValueOrDefault(agent) is { } info
            ? info with
            {
                ProfileHash = registry.Current(agent)?.Hash ?? info.ProfileHash,
                Memory = registry.Current(agent)?.Profile.Memory == false ? false : null,
                PastConversations = harness.SearchesPastConversations ? null : false,
            }
            : new AgentInfo { Id = agent, Name = configured.Name, PastConversations = harness.SearchesPastConversations ? null : false };

    private async Task<(PluginProfile Profile, TimeSpan Ttl)> DefineAsync(string agent, AgentOptions configured, CancellationToken cancellationToken)
    {
        var opening = await headers.ForAgentAsync(agent, cancellationToken);

        // A program's capabilities are those it started with, so its definition is read over the one connection its calls
        // share, and reading it starts no second copy of it.
        if (configured.IsProgram)
            return await (await links.LinkAsync(agent, cancellationToken))
                .RunAsync(new CallScope(opening), client => ReadAsync(client, agent, cancellationToken));

        await using var link = await links.ConnectAsync(agent, opening, cancellationToken);
        return await link.RunAsync(new CallScope(opening), client => ReadAsync(client, agent, cancellationToken));
    }

    private async Task<(PluginProfile Profile, TimeSpan Ttl)> ReadAsync(McpClient client, string agent, CancellationToken cancellationToken)
    {
        var discovered = await client.SendRequestAsync<DiscoverRequestParams, DiscoverResult>(
            RequestMethods.ServerDiscover, new DiscoverRequestParams(), cancellationToken: cancellationToken);
        var settings = discovered.Meta?[McpKeys.Agent] is { } node
            ? JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.AgentSettings)
            : null;

        var tools = new List<ProfileTool>();
        var beside = settings?.Beside;
        var besideReads = false;
        // A tool only a helper has is declared hidden, so the agent's own model is never offered it.
        var hidden = new List<ProfileTool>();
        foreach (var listed in await client.ListToolsAsync(cancellationToken: cancellationToken))
        {
            var tool = listed.ProtocolTool;
            var how = tool.Meta?[McpKeys.Tool] is { } meta
                ? JsonSerializer.Deserialize(meta, AgentMcpJsonContext.Default.ToolSettings)
                : null;
            if (how is { Hidden: true })
                besideReads |= tool.Name == beside && how.Class == ToolClasses.Read;

            (how is { Hidden: true } ? hidden : tools).Add(new ProfileTool
            {
                Name = tool.Name,
                Description = tool.Description ?? "",
                Parameters = tool.InputSchema.ValueKind == JsonValueKind.Object ? tool.InputSchema.Clone() : new ProfileTool().Parameters,
                Class = how?.Class ?? ClassOf(tool.Annotations),
                Title = how?.CallTitle,
                Parallel = how?.Parallel ?? true,
                Replay = how?.Replay ?? true,
                ResultLimit = how?.ResultLimit,
                TimeoutSeconds = how?.TimeoutSeconds,
                Deferred = how?.Deferred ?? false,
                Repeatable = how?.Repeatable ?? false,
                FailureTolerant = how?.FailureTolerant ?? false,
            });
        }

        if (beside is not null && !besideReads)
        {
            logger.LogWarning("Nothing of {Agent}'s own stands beside a message: '{Tool}' is no hidden tool of class read", agent, beside);
            beside = null;
        }

        var skills = new List<ProfileSkill>();
#pragma warning disable MCPEXP005 // the skills extension is experimental
        if (client.ServerCapabilities.SupportsSkills())
            foreach (var skill in await client.ListSkillsAsync(cancellationToken: cancellationToken))
                skills.Add(await SkillOfAsync(client, skill, cancellationToken));
#pragma warning restore MCPEXP005

        // What the server offers to be followed, the same for everyone as the tools are.
        var events = new List<ProfileEvent>();
        if (client.ServerCapabilities.Extensions?.ContainsKey(EventProtocol.Extension) == true)
        {
            var listed = await client.SendRequestAsync(
                new JsonRpcRequest { Method = EventProtocol.List, Params = new JsonObject() }, cancellationToken);
            foreach (var offered in JsonSerializer.Deserialize(listed.Result, AgentMcpJsonContext.Default.EventsListResult)?.Events ?? [])
            {
                var title = offered.Meta?[McpKeys.Event] is { } titled
                    ? JsonSerializer.Deserialize(titled, AgentMcpJsonContext.Default.EventMeta)?.Title
                    : null;
                events.Add(new ProfileEvent
                {
                    Name = offered.Name,
                    Title = string.IsNullOrWhiteSpace(title) ? offered.Name : title,
                    Description = offered.Description,
                    Delivery = [.. offered.Delivery.Where(d => d is EventProtocol.PollMode or EventProtocol.PushMode)],
                    InputSchema = offered.InputSchema.ValueKind == JsonValueKind.Object ? offered.InputSchema.Clone() : EmptySchema,
                });
            }
        }

        var cap = options.Value.DefinitionTtlCap;
        var ttl = discovered.TimeToLive is { } served && served > TimeSpan.Zero && served < cap ? served : cap;

        return (new PluginProfile
        {
            Id = agent,
            Version = "mcp",
            PromptAppendix = discovered.Instructions ?? "",
            Tools = tools,
            Skills = skills,
            Events = events.Count > 0 ? events : null,
            PersonGroups = settings?.PersonGroups,
            PersonFields = settings?.PersonFields,
            Steps = settings?.Steps,
            BudgetWarningRatio = settings?.BudgetWarningRatio,
            Permissions = settings?.Permissions,
            Unattended = settings?.Unattended,
            Mount = settings?.Mount,
            VoiceCommands = settings?.VoiceCommands,
            Knowledge = settings?.Knowledge,
            Memory = settings?.Memory,
            Beside = beside,
            LearnsAfter = settings?.LearnsAfter,
            Modes = settings?.Modes,
            Helpers = settings?.Helpers is { Length: > 0 } helpers ? [.. helpers.Select(h => HelperOf(h, [.. tools, .. hidden]))] : null,
        }, ttl);
    }

    // A name that is no tool of the agent's is one of the harness's; the registry says so of one that is neither.
    private static ProfileHelper HelperOf(AgentHelper helper, IReadOnlyList<ProfileTool> tools) => new()
    {
        Name = helper.Name,
        Instructions = helper.Instructions,
        Tools = [.. helper.Tools.Select(name => tools.FirstOrDefault(t => t.Name == name)).OfType<ProfileTool>().Select(t => t with { Deferred = false })],
        BaseTools = [.. helper.Tools.Where(name => tools.All(t => t.Name != name))],
        Steps = helper.Steps,
        Think = helper.Think,
        Until = helper.Until,
        UntilNote = helper.UntilNote,
    };

#pragma warning disable MCPEXP005 // the skills extension is experimental
    private static async Task<ProfileSkill> SkillOfAsync(McpClient client, Skill skill, CancellationToken cancellationToken)
    {
        var root = skill.Uri.EndsWith("SKILL.md", StringComparison.Ordinal) ? skill.Uri[..^"SKILL.md".Length] : skill.Uri.TrimEnd('/') + "/";
        var body = "";
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in skill.Resources.Entries ?? [])
        {
            var read = await client.ReadSkillResourceAsync(skill, file.Uri, cancellationToken: cancellationToken);
            var text = string.Concat(read.Contents.OfType<TextResourceContents>().Select(c => c.Text));
            if (file.Uri.EndsWith("/SKILL.md", StringComparison.Ordinal) && file.Uri.StartsWith(root, StringComparison.Ordinal)
                && file.Uri.Length == root.Length + "SKILL.md".Length)
                body = WithoutFrontmatter(text);
            else if (file.Uri.StartsWith(root, StringComparison.Ordinal))
                references[file.Uri[root.Length..]] = text;
        }

        return new ProfileSkill
        {
            Name = skill.Name ?? "",
            Description = skill.Description ?? "",
            Body = body,
            References = references,
            AllowedTools = skill.AllowedTools is { Length: > 0 } allowed
                ? [.. allowed.Split([' ', '\t', '\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries)]
                : null,
        };
    }
#pragma warning restore MCPEXP005

    private static string WithoutFrontmatter(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd() != "---")
            return markdown.Trim();
        var end = Array.FindIndex(lines, 1, l => l.TrimEnd() == "---");
        return end < 0 ? markdown.Trim() : string.Join('\n', lines[(end + 1)..]).Trim();
    }

    // The class an annotation set says when the server wrote no settings of its own.
    private static string ClassOf(ToolAnnotations? annotations) => annotations switch
    {
        { ReadOnlyHint: true } => ToolClasses.Read,
        { DestructiveHint: false } => ToolClasses.Reversible,
        { ReadOnlyHint: false } => ToolClasses.Write,
        _ => ToolClasses.Read,
    };
}
