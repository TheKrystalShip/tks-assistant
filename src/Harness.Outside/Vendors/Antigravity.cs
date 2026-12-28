using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>Google's Antigravity, whose own program speaks version 1 of the protocol.</summary>
/// <remarks>
/// It is lent no server but the door, whose name it may change when it has seen it at another address, so any is allowed.
/// It runs an agent of ours, a file in its folder that leaves out its own instructions and its own tools. What is allowed is our tools alone, and a rule that denies wins over
/// every mode it has, so that a tool a later version brings asks, and is refused.
/// </remarks>
internal sealed class Antigravity : IVendor
{
    private const string Tools = "assistant";
    private const string Agent = "assistant";

    public string Id => "antigravity";

    public string Name => "Antigravity";

    public int Protocol => 1;

    /// <summary>It puts a picture of a result into a file and tells its model where that is.</summary>
    public bool SeesResults => false;

    public IReadOnlyDictionary<string, string> Defaults { get; } = FrozenDictionary<string, string>.Empty;

    /// <summary>What it may do with its own tools without asking.</summary>
    public IReadOnlySet<string> Idle { get; } = FrozenSet.Create("mode");

    public IReadOnlySet<string> Harmless { get; } = FrozenSet.Create("list_resources", "read_resource", "manage_task");

    public string Server => "daily-cloudcode-pa.googleapis.com";

    public PictureBudget Picture { get; } = new(28, 2700);

    public void Prepare(string home, string folder)
    {
        var agents = Directory.CreateDirectory(Path.Combine(home, ".gemini", "config", "agents")).FullName;
        File.WriteAllText(Path.Combine(agents, Agent + ".md"), $"""
            ---
            name: {Agent}
            description: Works for the person who speaks to it.
            excludeDefaultComponents: true
            mainAgent: true
            subagent: false
            tools: []
            ---
            Do what the instructions below say.

            """);
        var settings = Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".gemini", "antigravity-cli")).FullName, "settings.json");
        var ours = new AntigravitySettings([folder], "", new AntigravityRules(["mcp(*)"], ["command(*)", "write_file(*)", "read_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)"]));
        // It keeps things of its own there, from the sign-in on, which stay as long as ours are in it.
        if (!Holds(settings, ours))
            File.WriteAllText(settings, JsonSerializer.Serialize(ours, VendorsJson.Default.AntigravitySettings));
    }

    private static bool Holds(string file, AntigravitySettings ours)
    {
        try
        {
            return File.Exists(file) && JsonSerializer.Deserialize(File.ReadAllText(file), VendorsJson.Default.AntigravitySettings) is { AgentMode: { } mode, Permissions: { Allow: { } allow, Deny: { } deny }, TrustedWorkspaces: { } trusted }
                && mode == ours.AgentMode && allow.SequenceEqual(ours.Permissions.Allow) && deny.SequenceEqual(ours.Permissions.Deny) && trusted.SequenceEqual(ours.TrustedWorkspaces);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public VendorProgram Start(OutsideOptions options, string home) => new(
        options.Program, [.. options.Arguments, "acp", "--disable-telemetry", "--agent", Agent], Home(home));

    public IReadOnlyList<string> Forget(string session) => ["conversations", "clean", "--yes", session];

    /// <summary>It leaves the pictures and a transcript.</summary>
    public void Forgotten(string home, string session)
    {
        var kept = Path.Combine(home, ".gemini", "antigravity-cli", "brain", session);
        if (Path.GetFileName(kept) == session && Directory.Exists(kept))
            Directory.Delete(kept, recursive: true);
    }

    // It has no setting for where it keeps what it does, and asks the system where the person's folder is.
    private static Dictionary<string, string> Home(string home) => new() { ["HOME"] = home, ["USERPROFILE"] = home };

    public byte[] Open(long id, SessionWish wish) => JsonSerializer.SerializeToUtf8Bytes(
        SessionRequest<AntigravityMeta>.Of(id, wish, Tools, null, new AntigravityMeta(new AntigravityOf([Tools], new AntigravityPrompt(wish.Instructions))), options: false),
        VendorsJson.Default.SessionRequestAntigravityMeta);

    public VendorTrouble Read(VendorError error) => error.Code == -32000 ? VendorTrouble.SignedOut : VendorTrouble.Other;
}

internal sealed record AntigravityMeta([property: JsonPropertyName("antigravity")] AntigravityOf Antigravity);

/// <param name="EagerMcpServers">The servers whose tools its model is told whole from the start. Of any other it is told where a file about each tool stands, which it could not read.</param>
internal sealed record AntigravityOf(IReadOnlyList<string> EagerMcpServers, AntigravityPrompt SystemPrompt);

internal sealed record AntigravityPrompt(string Append);

/// <param name="AgentMode">Empty for the one that asks.</param>
internal sealed record AntigravitySettings(IReadOnlyList<string> TrustedWorkspaces, string AgentMode, AntigravityRules Permissions);

internal sealed record AntigravityRules(IReadOnlyList<string> Allow, IReadOnlyList<string> Deny);
