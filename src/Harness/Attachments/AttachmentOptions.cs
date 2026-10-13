namespace TheKrystalShip.Harness.Attachments;

/// <summary>What a message may carry. Bound from <c>Harness:Attachments</c>.</summary>
public sealed class AttachmentOptions
{
    /// <summary>The most images one message carries.</summary>
    public int MaxImages { get; set; } = 5;

    /// <summary>
    /// The largest image an upload takes, in bytes. Its default is the most a plugin relays
    /// (<see cref="TheKrystalShip.Agent.Contracts.AttachmentUploads.MaxBytes"/>): a phone's full-size photo
    /// or a screenshot of several screens.
    /// </summary>
    public long MaxImageBytes { get; set; } = TheKrystalShip.Agent.Contracts.AttachmentUploads.MaxBytes;

    /// <summary>The most pixels an image may have, width times height: a 108-megapixel photo.</summary>
    public long MaxImagePixels { get; set; } = 110_000_000;

    /// <summary>The most tokens the text files of one message come to together.</summary>
    public int MaxTextTokens { get; set; } = 8_000;

    /// <summary>The largest text file an upload takes, in bytes.</summary>
    public long MaxTextBytes { get; set; } = 128 * 1024;

    /// <summary>How long an upload no turn has named is kept.</summary>
    public TimeSpan UnusedRetention { get; set; } = TimeSpan.FromHours(1);
}
