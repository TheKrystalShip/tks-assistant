namespace TheKrystalShip.Agent.Service;

/// <summary>
/// Which plugin this host is. Every conversation the routes list, read, rate, compact or clear is
/// filed under it, and every memory they write records it as the plugin that made it.
/// </summary>
public sealed class AssistantPluginOptions
{
    public const string Section = "Assistant";

    /// <summary>The plugin name this host's conversations and memories are filed under.</summary>
    public string Plugin { get; set; } = "assistant";
}
