using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The tool definitions a test turn offers, so the loop resolves the calls a script makes.</summary>
internal static class TestTools
{
    private const string AnyObject = """{"type":"object"}""";

    /// <summary>Tools named as the scripts name them, each taking any arguments.</summary>
    public static IReadOnlyList<LlmToolDefinition> Permissive { get; } =
        Of("tool_a", "tool_b", "tool_c", "run_health_check", "get_status", "boom");

    public static IReadOnlyList<LlmToolDefinition> Of(params string[] names) =>
        [.. names.Select(name => LlmToolDefinition.FromSchema(new Tool(name), $"The {name} tool.", AnyObject))];
}
