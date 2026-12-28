using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>OpenCode, whose own program speaks version 1 of the protocol. It answers with models of many makers, on what the person has connected to it.</summary>
/// <remarks>
/// It runs an agent of ours in place of its own, and its rules deny every action but the tools of the <see cref="Door"/>: a tool that is denied is not told to its model, and does nothing when it is
/// called all the same. A tool a later version brings is denied with the rest.
/// Its free models are left out: its maker keeps them for OpenCode as it comes, and they refuse one that is set up like this.
/// </remarks>
internal sealed class OpenCode : IVendor
{
    private const string Tools = "assistant";
    private const string Agent = "assistant";

    public string Id => "opencode";

    public string Name => "OpenCode";

    public int Protocol => 1;

    /// <summary>Which models there are is a matter of what the person connected, so OpenCode's own choice holds.</summary>
    public IReadOnlyDictionary<string, string> Defaults { get; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Which of its agents runs: there is ours alone.</summary>
    public IReadOnlySet<string> Idle { get; } = FrozenSet.Create("mode");

    public string Server => "opencode.ai";

    /// <summary>How its models read a picture differs with the model.</summary>
    public PictureBudget Picture { get; } = new(28, 2000);

    public void Prepare(string home, string folder)
    {
        OpenCodeRule[] rules = [new("*", "*", "deny"), new(Tools + "_*", "*", "allow")];
        var off = new OpenCodeAgent(Disabled: true);
        File.WriteAllText(Path.Combine(Settings(home), "opencode.json"), JsonSerializer.Serialize(new OpenCodeConfig(
            Share: "disabled",
            Snapshots: false,
            DefaultAgent: Agent,
            Permissions: rules,
            // The one that names a conversation asks a model for it, which counts as a request of the person's.
            Agents: new Dictionary<string, OpenCodeAgent>
            {
                [Agent] = new(Mode: "primary", System: "Do what the instructions say.", Permissions: rules),
                ["title"] = off, ["build"] = off, ["plan"] = off, ["general"] = off, ["explore"] = off,
            }), VendorsJson.Default.OpenCodeConfig));
    }

    /// <summary>It reads them from a file before each request, and keeps them apart from the conversation, so they outlast its being made shorter.</summary>
    public void Instruct(string home, string instructions)
    {
        var file = Path.Combine(Settings(home), "AGENTS.md");
        if (!File.Exists(file) || File.ReadAllText(file) != instructions)
            File.WriteAllText(file, instructions);
    }

    private static string Settings(string home) => Directory.CreateDirectory(Path.Combine(home, ".config", "opencode")).FullName;

    public VendorProgram Start(OutsideOptions options, string home) => new(options.Program, [.. options.Arguments, "acp"], new Dictionary<string, string>
    {
        // Its settings are ours. What the person connected stands with its sessions in its data, which stays where it is.
        ["XDG_CONFIG_HOME"] = Path.Combine(home, ".config"),
        ["XDG_STATE_HOME"] = Path.Combine(home, ".local", "state"),
        ["XDG_CACHE_HOME"] = Path.Combine(home, ".cache"),
        // Instructions and settings that stand above the folder are the person's, for other work.
        ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1",
        ["OPENCODE_DISABLE_CLAUDE_CODE"] = "1",
        ["OPENCODE_DISABLE_FREE_MODELS"] = "1",
    });

    public byte[] Open(long id, SessionWish wish) => JsonSerializer.SerializeToUtf8Bytes(
        SessionRequest<NoMeta>.Of(id, wish, Tools, null, null, options: false), VendorsJson.Default.SessionRequestNoMeta);

    public VendorTrouble Read(VendorError error) => error switch
    {
        { Code: -32000 } or { Data.ErrorName: "provider.auth" } => VendorTrouble.SignedOut,
        // It says so of an account without a plan as of none at all. Whoever has it answer finds out first whether somebody is signed in.
        { Data.ErrorName: "CatalogNotReady" } => VendorTrouble.NoModels,
        { Data.ErrorName: "provider.go-limit" or "provider.quota" or "provider.budget-limit" or "provider.model-budget-limit" or "provider.free-limit" } => VendorTrouble.OutOfUsage,
        _ => VendorTrouble.Other,
    };
}

/// <summary>What OpenCode reads of its <c>opencode.json</c>.</summary>
internal sealed record OpenCodeConfig(
    [property: JsonPropertyName("share")] string Share,
    [property: JsonPropertyName("snapshots")] bool Snapshots,
    [property: JsonPropertyName("default_agent")] string DefaultAgent,
    [property: JsonPropertyName("permissions")] IReadOnlyList<OpenCodeRule> Permissions,
    [property: JsonPropertyName("agents")] IReadOnlyDictionary<string, OpenCodeAgent> Agents);

/// <summary>The last rule that fits an action holds.</summary>
internal sealed record OpenCodeRule(string Action, string Resource, string Effect);

internal sealed record OpenCodeAgent(string? Mode = null, string? System = null, bool? Disabled = null, IReadOnlyList<OpenCodeRule>? Permissions = null);
