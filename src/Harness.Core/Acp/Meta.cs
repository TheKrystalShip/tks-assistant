using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// What the assistant and a surface of ours say on the protocol's messages where the protocol has no word. The names are those of
/// <c>kgsm-docs/systems/assistant/acp.md</c>, "A site's page".
/// </summary>
internal sealed record Meta
{
    /// <summary>The turn a state is of, a message opened or waits behind, a surface comes for, or a cancel stops.</summary>
    [JsonPropertyName("thekrystalship.com/turnId")]
    public string? TurnId { get; init; }

    /// <summary>On the answer to a message: it waits in the conversation's inbox, and opened no turn.</summary>
    [JsonPropertyName("thekrystalship.com/held")]
    public bool? Held { get; init; }

    /// <summary>On a message that reached a turn at work: its id in the inbox.</summary>
    [JsonPropertyName("thekrystalship.com/inputId")]
    public string? InputId { get; init; }

    /// <summary>How a message is to be taken.</summary>
    [JsonPropertyName("thekrystalship.com/message")]
    public MessageFacts? Message { get; init; }

    /// <summary>What came of the turn since the last state.</summary>
    [JsonPropertyName("thekrystalship.com/turn")]
    public TurnFacts? Turn { get; init; }

    [JsonPropertyName("thekrystalship.com/call")]
    public CallFacts? Call { get; init; }

    /// <summary>An ask as the harness holds it.</summary>
    [JsonPropertyName("thekrystalship.com/ask")]
    public AskFacts? Ask { get; init; }

    /// <summary>What the person wrote with their answer to an ask.</summary>
    [JsonPropertyName("thekrystalship.com/words")]
    public string? Words { get; init; }

    /// <summary>The hook that took a reply back.</summary>
    [JsonPropertyName("thekrystalship.com/hook")]
    public HistoryHook? Hook { get; init; }

    /// <summary>What is done to make room in the context.</summary>
    [JsonPropertyName("thekrystalship.com/stage")]
    public string? Stage { get; init; }

    /// <summary>On a part of the answer read aloud: the words that are said in it.</summary>
    [JsonPropertyName("thekrystalship.com/sentence")]
    public string? Sentence { get; init; }
}

/// <summary>A message's terms, as <see cref="TurnRequest"/> has them.</summary>
internal sealed record MessageFacts
{
    public bool? Resume { get; init; }
    public bool? Continue { get; init; }
    public IReadOnlyList<QuestionAnswer>? Answers { get; init; }
    public string? Delivery { get; init; }
    public long? RewindThrough { get; init; }

    /// <summary>Whether the reply is read aloud as it is written, in <see cref="SpeechFormat"/>.</summary>
    public bool? Speak { get; init; }
    public string? SpeechFormat { get; init; }

    /// <summary><c>voice</c> for a reply about to be read aloud.</summary>
    public string? Style { get; init; }
}

/// <summary>What a turn's state says beside the protocol: only what is new.</summary>
internal sealed record TurnFacts
{
    public bool? Unattended { get; init; }

    /// <summary>What began the turn when it was not the person.</summary>
    public InputSource? Source { get; init; }
    public IReadOnlyList<MemoryUse>? Memories { get; init; }
    public IReadOnlyList<PastTurn>? PastFound { get; init; }

    /// <summary>The gate that sent the reply back.</summary>
    public GateFacts? Gate { get; init; }

    /// <summary>That it goes on after a restart of the harness, with this many of its calls answered.</summary>
    public int? Resumed { get; init; }

    /// <summary>How far a picture is that a call draws.</summary>
    public PictureFacts? Picture { get; init; }

    // ---- at its end ----

    /// <summary>The id its record has in the history.</summary>
    public long? RecordId { get; init; }
    public string? Outcome { get; init; }

    /// <summary>The reply as it is kept, when that is not what was written.</summary>
    public string? Text { get; init; }
    public TurnUsage? Usage { get; init; }

    /// <summary>The turns of other conversations the reply drew on.</summary>
    public IReadOnlyList<PastTurn>? Past { get; init; }

    /// <summary>The code of what ended it, and the hook that did.</summary>
    public string? Code { get; init; }
    public HookBreak? Hook { get; init; }
}

internal sealed record GateFacts(string Gate, IReadOnlyList<string> Open);

/// <param name="State"><c>queued</c>, <c>progress</c>, <c>ready</c> or <c>failed</c>.</param>
internal sealed record PictureFacts(string State, string ImageId)
{
    public int? Place { get; init; }
    public int? Step { get; init; }
    public int? Of { get; init; }
    public ConversationImage? Image { get; init; }
    public string? Reason { get; init; }
    public string? Message { get; init; }
}

/// <summary>What a call's update says beside the protocol: only what is new.</summary>
internal sealed record CallFacts
{
    /// <summary>The call's id at the harness, which is unique in its turn alone.</summary>
    public string? CallId { get; init; }
    public string? Class { get; init; }

    /// <summary>What it says of itself while it runs.</summary>
    public string? Progress { get; init; }

    // ---- what came of it ----

    /// <summary>The result as the product draws it.</summary>
    public JsonElement? Card { get; init; }
    public string? Outcome { get; init; }
    public bool? Refused { get; init; }
    public bool? AllowedHere { get; init; }
    public long? DurationMs { get; init; }
    public HistoryHook? Hook { get; init; }

    /// <summary>The change it made, which the person may take back.</summary>
    public PendingConfirmation? Confirmation { get; init; }

    /// <summary>What it asks the person, who answers by a message.</summary>
    public IReadOnlyList<AskedQuestion>? Questions { get; init; }

    /// <summary>How what it asked to be allowed was answered, on whichever surface.</summary>
    public ReplyFacts? Reply { get; init; }
}

internal sealed record AskFacts(PermissionRequest Request);

internal sealed record ReplyFacts(string RequestId, string Reply, string? Message, string? Source, DateTimeOffset? RepliedAt);
