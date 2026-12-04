namespace TheKrystalShip.Llm.Agent;

/// <summary>Which tools a request declares. Bound from <c>Llm:Tools</c>.</summary>
public sealed class ToolOptions
{
    public const string Section = "Llm:Tools";

    /// <summary>
    /// The share of the model's window the declarations of a profile's deferred tools may take and still be declared on
    /// every request. Past it they are left out of every request of the profile, and the model reaches them through
    /// <see cref="ToolBridge"/>. The declarations are estimated at <see cref="Context.ContextOptions.CharsPerToken"/>, so
    /// the choice is the same on every request for a window.
    /// </summary>
    /// <remarks>
    /// The default keeps every hosted product's deferred tools declared on a slot of the model server and puts a phone's
    /// small window on the bridge: with the harness's `cron` skill counted, the hosted products' deferred tools take at
    /// most about 10.4% of a slot, a phone's about 18% of a 16K window and 36% of an 8K one.
    /// </remarks>
    public double DeclareDeferredShare { get; set; } = 0.12;
}
