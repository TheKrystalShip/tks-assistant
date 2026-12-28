namespace TheKrystalShip.Harness.Outside;

/// <summary>Another company's agent that answers in place of the language model.</summary>
public sealed class OutsideOptions
{
    public const string Section = "Harness:Outside";

    /// <summary>Whose it is, by the vendor's id (<c>claude-code</c>); empty for the language model.</summary>
    public string Vendor { get; set; } = "";

    /// <summary>The program that speaks the Agent Client Protocol for it.</summary>
    public string Program { get; set; } = "";

    /// <summary>What the program is started with, before the vendor's own arguments.</summary>
    public string[] Arguments { get; set; } = [];

    /// <summary>The vendor's own program behind it, where the two are apart; empty where the first finds it by itself.</summary>
    public string Runtime { get; set; } = "";

    /// <summary>A folder for what the vendor's program keeps and is set to, where it takes one: whoever signs the person in names the same. Empty for one beside the harness's own state.</summary>
    public string Home { get; set; } = "";

    /// <summary>The key of the person's account, for a vendor that is asked directly and has no program: <c>openrouter</c>.</summary>
    public string Key { get; set; } = "";

    /// <summary>What is set of the vendor's own, by the ids it gives them: <c>model</c>, <c>effort</c>. What it does not know, or has not for the model that answers, it leaves out.</summary>
    public Dictionary<string, string> Options { get; set; } = [];
}
