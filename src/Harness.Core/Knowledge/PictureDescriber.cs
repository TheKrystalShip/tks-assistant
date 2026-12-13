using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>What the image reader made of one picture.</summary>
/// <param name="What">What the picture is, in a few words; null when the reader did not say.</param>
/// <param name="Text">The text the picture holds, transcribed as written, or the whole answer when the reader marked none.</param>
public sealed record PictureDescription(string? What, string Text);

/// <summary>
/// Reads one picture with the agent's image reader: one request with the picture attached and no tools, never a
/// conversation, bounded in length (<see cref="HarnessOptions.FileDescriptionTokens"/>) and stopped when it loops. Its
/// answer is split into what the picture is and the text it holds (<see cref="MemoryReading.Split"/>), which the index
/// keeps as the picture's description. When it runs, and where the description is kept, is the caller's.
/// </summary>
internal sealed class PictureDescriber(ILlmAgent agent, IOptions<HarnessOptions> options, ILogger<PictureDescriber> logger)
{
    /// <summary>
    /// Describes <paramref name="data"/>, a picture of <paramref name="mimeType"/> named <paramref name="name"/> that
    /// belongs to <paramref name="subject"/>, as the agent <paramref name="plugin"/> whose prompt family is
    /// <paramref name="family"/>. <paramref name="today"/> gives a date written without its year its year. Null when the
    /// reader could not describe it.
    /// </summary>
    public async Task<PictureDescription?> DescribeAsync(
        string plugin, string subject, string name, string mimeType, byte[] data, string? family, DateOnly today,
        CancellationToken cancellationToken)
    {
        var attached = new StoredAttachment(
            new TurnAttachment { Id = "a_" + Guid.NewGuid().ToString("N"), Kind = TurnAttachment.Image, Name = name, MimeType = mimeType, Size = data.Length },
            ConversationKeys.ScopeOf(subject), null, data);
        var run = await agent.RunAsync(new AgentTurn
        {
            Plugin = plugin,
            ConversationId = $"file-reading:{Guid.NewGuid():N}",
            UserPrompt = MemoryReading.RequestOn(today),
            Attachments = [attached],
            SystemPrompt = MemoryReading.System,
            Tools = [],
            Ephemeral = true,
            Unattended = true,
            PromptFamily = family,
            MaxReplyTokens = options.Value.FileDescriptionTokens,
        }, cancellationToken);
        if (!run.IsSuccess || run.Value is not { } answer)
        {
            logger.LogInformation("The image reader could not describe {Name}", name);
            return null;
        }

        var (body, what, _) = MemoryReading.Split(RepetitionWatch.WithoutLoop(answer.Text));
        return new PictureDescription(what, body);
    }
}
