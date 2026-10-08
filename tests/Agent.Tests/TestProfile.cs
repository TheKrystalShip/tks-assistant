using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Tests;

/// <summary>Profiles the tests register.</summary>
internal static class TestProfile
{
    public static JsonElement Schema(string json = """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""") =>
        JsonDocument.Parse(json).RootElement.Clone();

    public static ProfileTool Tool(string name, string toolClass = ToolClasses.Read) => new()
    {
        Name = name,
        Description = $"The {name} tool.",
        Parameters = Schema(),
        Class = toolClass,
    };

    public static ProfileSkill Skill(string name = "backup-guide", string body = "Back up before you change anything.") => new()
    {
        Name = name,
        Description = $"How to use {name}.",
        Body = body,
    };

    public static PluginProfile Sample(
        IReadOnlyList<ProfileTool>? tools = null,
        ProfileGuards? guards = null,
        IReadOnlyList<ProfileSkill>? skills = null) => new()
    {
        Id = "kgsm",
        Version = "1.0.0",
        PromptAppendix = "You manage game servers.",
        Tools = tools ?? [Tool("get_status"), Tool("stop_server", ToolClasses.Staged), Tool("search_docs", ToolClasses.Search), Tool("fetch_url", ToolClasses.Fetch)],
        Skills = skills ?? [],
        Guards = guards ?? new ProfileGuards(),
    };
}
