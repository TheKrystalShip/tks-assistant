using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.SampleTools;

/// <summary>What the tests read of the generated members, which are internal to this assembly.</summary>
public static class SampleCatalog
{
    public static ProfileTool Search => SearchThings.GeneratedDefinition();

    public static ProfileTool Tag => TagThing.GeneratedDefinition();

    public static ProfileTool Inner => Wrapper.InnerThing.GeneratedDefinition();

    public static ProfileTool Fail => FailInWays.GeneratedDefinition();

    public static ProfileTool Bound => BoundThing.GeneratedDefinition();

    /// <summary>Registers every tool of this assembly, as a plugin's <c>AddGeneratedTools()</c> does.</summary>
    public static IAssistantPluginBuilder Register(IAssistantPluginBuilder builder) => builder.AddGeneratedTools();
}
