using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Acp;

/// <summary>The settings of a conversation that every agent here names, as the protocol has them.</summary>
internal static class Settings
{
    public const string Think = "think";
    public const string Model = "model";

    public static ConfigOption Thinking(string name, bool on) => new SwitchOption(Think, name, on, "thought_level");

    /// <summary>The model, chosen from a list that holds the one the harness runs.</summary>
    public static ListOption ModelOf(ConversationModel model) => new(Model, "Model", model.Id, [new ListValue(model.Id, model.Name)], "model");

    /// <summary>A change that names no setting there is, or a value the setting does not take.</summary>
    public static RpcException Refused(SetConfigParams set) => RpcException.InvalidParams(
        set is { ConfigId: Model, Value.Choice: { } choice } ? $"There is no model {choice}." : $"There is no setting {set.ConfigId} that takes this value.");
}
