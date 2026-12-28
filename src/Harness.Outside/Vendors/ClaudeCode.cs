using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>
/// Claude Code, through <c>@agentclientprotocol/claude-agent-acp</c>. The adapter hands <c>_meta.claudeCode.options</c> to it as the options of
/// Anthropic's Agent SDK.
/// </summary>
internal sealed class ClaudeCode : IVendor
{
    /// <summary>The name its tools carry to the model, as <c>mcp__assistant__look</c>.</summary>
    private const string Tools = "assistant";

    public string Id => "claude-code";

    public string Name => "Claude Code";

    public IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string> { ["model"] = "sonnet" };

    /// <summary>Whom it asks before it acts, and the helpers it starts: both are about its own tools.</summary>
    public IReadOnlySet<string> Idle { get; } = new HashSet<string> { "mode", "ultracode" };

    public string Server => "api.anthropic.com";

    /// <summary>About 1,940 x 1,090. Claude reads a picture in tiles of 28 pixels and takes more of them, but each step sends every picture of the conversation again.</summary>
    public PictureBudget Picture { get; } = new(28, 2700);

    public VendorProgram Start(OutsideOptions options)
    {
        var environment = new Dictionary<string, string>
        {
            // Every tool is told whole from the start: looking one up is a tool of its own.
            ["ENABLE_TOOL_SEARCH"] = "false",
            // How long a call may take is the harness's to say, for each tool. Half an hour, in milliseconds.
            ["MCP_TOOL_TIMEOUT"] = "1800000",
        };
        if (options.Runtime.Length > 0)
            environment["CLAUDE_CODE_EXECUTABLE"] = options.Runtime;
        return new VendorProgram(options.Program, options.Arguments, environment);
    }

    public byte[] Open(long id, SessionWish wish) => JsonSerializer.SerializeToUtf8Bytes(
        new ClaudeRequest(id, wish.Session is null ? "session/new" : "session/resume", new ClaudeSession(
            wish.Session, wish.Folder,
            new ClaudePrompt("override", [new ClaudeText(wish.Instructions)]),
            [new ClaudeServer(Tools, wish.Door.Url, [new ClaudeHeader("Authorization", "Bearer " + wish.Door.Secret)])],
            wish.Options,
            new ClaudeMeta(new ClaudeOf(new ClaudeOptions(
                // None of its own: no files, no commands, no web, no agents.
                Tools: [],
                AllowedTools: ["mcp__" + Tools],
                // Nothing of what the person set for Claude Code itself: no hooks, no rules, no CLAUDE.md.
                SettingSources: []))))),
        ClaudeJson.Default.ClaudeRequest);

    public VendorTrouble Read(int code) => code switch
    {
        -32000 => VendorTrouble.SignedOut,
        -32003 => VendorTrouble.OutOfUsage,
        _ => VendorTrouble.Other,
    };
}

internal sealed record ClaudeRequest(long Id, string Method, ClaudeSession Params)
{
    public string Jsonrpc => "2.0";
}

internal sealed record ClaudeSession(
    string? SessionId, string Cwd, ClaudePrompt SystemPrompt, IReadOnlyList<ClaudeServer> McpServers, IReadOnlyList<OptionSet> ConfigOptions,
    [property: JsonPropertyName("_meta")] ClaudeMeta Meta);

internal sealed record ClaudePrompt(string Mode, IReadOnlyList<ClaudeText> Content);

internal sealed record ClaudeText(string Text)
{
    public string Type => "text";
}

internal sealed record ClaudeServer(string Name, string Url, IReadOnlyList<ClaudeHeader> Headers)
{
    public string Type => "http";
}

internal sealed record ClaudeHeader(string Name, string Value);

internal sealed record ClaudeMeta(ClaudeOf ClaudeCode);

internal sealed record ClaudeOf(ClaudeOptions Options);

internal sealed record ClaudeOptions(
    IReadOnlyList<string> Tools, IReadOnlyList<string> AllowedTools, IReadOnlyList<string> SettingSources);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ClaudeRequest))]
internal sealed partial class ClaudeJson : JsonSerializerContext;
