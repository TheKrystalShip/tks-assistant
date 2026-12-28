using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>
/// OpenAI's Codex, through <c>@agentclientprotocol/codex-acp</c>, a script for Node. <see cref="OutsideOptions.Arguments"/> names the script and
/// <see cref="OutsideOptions.Runtime"/> Codex itself.
/// </summary>
/// <remarks>
/// <b>What tools a model of its has is said by the catalogue of models.</b> <c>codex-models.json</c> is the one of the release that is tried, with every tool taken out
/// (<c>tools/codex-models</c> writes it): with its own the file editor stays, whatever is switched off. The settings of <see cref="Config"/> take the rest. Its sandbox may read alone, and what
/// asks for more is refused, so that a tool a later version brings can still do nothing.
/// </remarks>
internal sealed class Codex : IVendor
{
    private const string Tools = "assistant";
    private const string Catalogue = "codex-models.json";

    public string Id => "codex";

    public string Name => "Codex";

    /// <summary>OpenAI says of this one that it excels at reading pictures and at using a computer.</summary>
    public IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string> { ["model"] = "gpt-6.1-terra" };

    /// <summary>What it may do with its own tools, and how it plans with them.</summary>
    public IReadOnlySet<string> Idle { get; } = FrozenSet.Create("mode", "collaboration_mode", "permission_profile");

    public IReadOnlySet<string> Harmless { get; } = FrozenSet.Create("codex: list_mcp_resources", "codex: list_mcp_resource_templates", "codex: read_mcp_resource");

    public string Server => "chatgpt.com";

    /// <summary>It reads a picture in patches of 32 pixels: about 1,900 x 1,070.</summary>
    public PictureBudget Picture { get; } = new(32, 2000);

    public void Prepare(string home, string folder)
    {
        using var from = typeof(Codex).Assembly.GetManifestResourceStream(Catalogue)!;
        using var to = File.Create(Path.Combine(home, Catalogue));
        from.CopyTo(to);
    }

    public VendorProgram Start(OutsideOptions options, string home)
    {
        var environment = new Dictionary<string, string>
        {
            ["CODEX_HOME"] = home,
            ["CODEX_CONFIG"] = JsonSerializer.Serialize(Config(Path.Combine(home, Catalogue)), VendorsJson.Default.CodexConfig),
            ["INITIAL_AGENT_MODE"] = "read-only",
            // The app signs in with Codex itself.
            ["NO_BROWSER"] = "1",
        };
        if (options.Runtime.Length > 0)
            environment["CODEX_PATH"] = options.Runtime;
        return new VendorProgram(options.Program, options.Arguments, environment);
    }

    private static CodexConfig Config(string catalogue) => new(
        catalogue,
        WebSearch: "disabled",
        SandboxMode: "read-only",
        ApprovalPolicy: "never",
        IncludePermissionsInstructions: false,
        IncludeEnvironmentContext: false,
        IncludeAppsInstructions: false,
        IncludeCollaborationModeInstructions: false,
        ProjectDocMaxBytes: 0,
        Features: new[]
        {
            "shell_tool", "unified_exec", "view_image", "image_generation", "multi_agent", "goals", "apps", "plugins", "hooks", "memories", "sleep_tool", "tool_suggest",
            "skill_mcp_dependency_install", "browser_use", "computer_use", "in_app_browser", "model_catalog_in_context",
        }.ToDictionary(f => f, _ => false),
        Agents: new CodexSwitch(false),
        Skills: new CodexSkills(false, new CodexSwitch(false)),
        // Ours are guarded behind the door, and wait there when they ask the person.
        McpServers: new Dictionary<string, CodexServer> { [Tools] = new("approve", 1800) });

    public byte[] Open(long id, SessionWish wish) => JsonSerializer.SerializeToUtf8Bytes(
        SessionRequest<NoMeta>.Of(id, wish, Tools, SystemPrompt.Of("append", wish.Instructions), null), VendorsJson.Default.SessionRequestNoMeta);

    public VendorTrouble Read(VendorError error) => error.Code switch
    {
        -32000 => VendorTrouble.SignedOut,
        -32003 => VendorTrouble.OutOfUsage,
        _ => VendorTrouble.Other,
    };
}

/// <summary>What Codex reads of its <c>config.toml</c>, and wins over it.</summary>
internal sealed record CodexConfig(
    [property: JsonPropertyName("model_catalog_json")] string ModelCatalogJson,
    [property: JsonPropertyName("web_search")] string WebSearch,
    [property: JsonPropertyName("sandbox_mode")] string SandboxMode,
    [property: JsonPropertyName("approval_policy")] string ApprovalPolicy,
    [property: JsonPropertyName("include_permissions_instructions")] bool IncludePermissionsInstructions,
    [property: JsonPropertyName("include_environment_context")] bool IncludeEnvironmentContext,
    [property: JsonPropertyName("include_apps_instructions")] bool IncludeAppsInstructions,
    [property: JsonPropertyName("include_collaboration_mode_instructions")] bool IncludeCollaborationModeInstructions,
    [property: JsonPropertyName("project_doc_max_bytes")] int ProjectDocMaxBytes,
    [property: JsonPropertyName("features")] IReadOnlyDictionary<string, bool> Features,
    [property: JsonPropertyName("agents")] CodexSwitch Agents,
    [property: JsonPropertyName("skills")] CodexSkills Skills,
    [property: JsonPropertyName("mcp_servers")] IReadOnlyDictionary<string, CodexServer> McpServers);

internal sealed record CodexSwitch([property: JsonPropertyName("enabled")] bool Enabled);

internal sealed record CodexSkills([property: JsonPropertyName("include_instructions")] bool IncludeInstructions, [property: JsonPropertyName("bundled")] CodexSwitch Bundled);

/// <param name="Timeout">How long a call may take, in seconds: how long is the harness's to say, for each tool.</param>
internal sealed record CodexServer(
    [property: JsonPropertyName("default_tools_approval_mode")] string Approval, [property: JsonPropertyName("tool_timeout_sec")] int Timeout);
