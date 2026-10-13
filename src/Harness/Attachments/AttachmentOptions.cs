namespace TheKrystalShip.Harness.Attachments;

/// <summary>What a message may carry. Bound from <c>Harness:Attachments</c>.</summary>
public sealed class AttachmentOptions
{
    /// <summary>The most images one message carries.</summary>
    public int MaxImages { get; set; } = 5;

    /// <summary>The largest image an upload takes, in bytes: the harness's whole request body.</summary>
    public long MaxImageBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>The most pixels an image may have, width times height.</summary>
    public long MaxImagePixels { get; set; } = 40_000_000;

    /// <summary>The most tokens the text files of one message come to together.</summary>
    public int MaxTextTokens { get; set; } = 8_000;

    /// <summary>The largest text file an upload takes, in bytes.</summary>
    public long MaxTextBytes { get; set; } = 128 * 1024;

    /// <summary>How long an upload no turn has named is kept.</summary>
    public TimeSpan UnusedRetention { get; set; } = TimeSpan.FromHours(1);
}
