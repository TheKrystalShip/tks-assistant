using System.Globalization;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Whether a person asked, in a conversation, for something to be forgotten. The memory review takes out lines that no longer hold, and
/// what was said of them stays findable (<see cref="PastIndex"/>), since nobody asked for it to go; it also takes out what the person asked to
/// have forgotten when the turn they asked in did not, and that is not to be found any more.
/// </summary>
/// <remarks>
/// The main model reads what the person wrote, in a short request of its own, and names the messages that ask it. Asked for a yes or a no it
/// misses most wishes (<c>tools/forget-wish</c>). Everything but its word for none counts as asked: another word, no slot free, no answer in
/// time, more text than is read.
/// </remarks>
internal sealed class ForgetWish(
    IConversationStore conversations, IBackendScheduler scheduler, IOptions<HarnessOptions> options, ILogger<ForgetWish> logger)
{
    /// <summary>The most characters of one message that are read, its start and its end: between them it is pasted text.</summary>
    private const int MessageChars = 2_000;

    /// <summary>The most characters read together; a person who wrote more may have asked in what is not read.</summary>
    private const int Chars = 12_000;

    /// <summary>The longest the answer is waited for. Nobody waits with it.</summary>
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(20);

    private readonly PastOptions _options = options.Value.PastConversations;

    /// <summary>Whether the person asked in the conversation for something to be forgotten, or may have.</summary>
    /// <param name="plugin">The agent.</param>
    /// <param name="conversation">The conversation, by its key in the store.</param>
    /// <param name="family">The prompt family of the conversation, whose slot the request leaves alone.</param>
    public async Task<bool> MayStandInAsync(string plugin, string conversation, string family, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return true;

        var (written, messages) = (new StringBuilder(), 0);
        var history = await conversations.GetHistoryAsync(plugin, conversation, cancellationToken);
        // A turn nobody started holds no message of the person's; what they sent while it ran is theirs.
        foreach (var turn in history.Select(e => e.Turn).OfType<ConversationTurnRecord>())
            foreach (var text in (turn is { Source: null, Unattended: not true } ? new[] { turn.UserPrompt } : []).Concat((turn.Steers ?? []).Select(s => s.Text)))
                if (text.Trim() is { Length: > 0 } message)
                    written.Append(CultureInfo.InvariantCulture, $"[{++messages}] ").Append(message.Length <= MessageChars ? message : $"{message[..(MessageChars / 2)]} … {message[^(MessageChars / 2)..]}").Append('\n');
        if (written.Length > Chars)
            return true;

        var answer = await scheduler.ChatAsideAsync(
            family, [LlmMessage.User(Question(written.ToString()))],
            new LlmRequestOptions { Think = false, WithoutThinking = true, MaxTokens = 16 }, _options.SlotQuiet, Within, cancellationToken);
        var asked = !string.Equals(answer?.Content?.Trim().TrimEnd('.'), "none", StringComparison.OrdinalIgnoreCase);
        logger.LogInformation(
            "A memory review of {Agent} takes a line out: {Verdict}", plugin,
            !asked ? "nobody asked, so what was said stays findable" : answer is null ? "whether the person asked is not known" : "the person asked, or may have");
        return asked;
    }

    internal static string Question(string written) =>
        $"""
        Below are the messages a person wrote to their assistant in one conversation, each with its number, the oldest first. Say in which of them the person wants the assistant to forget something, or not to keep it.

        - Any way of saying it counts, in any language: to delete it, take it out, let go of it, not to remember it, to act as if it was never said.
        - What counts is something the assistant knows or was told. A file, a list, a server or a reminder is something else.
        - A message that says that something changed, ended or was wrong does not count by itself.
        - Reply with the numbers alone, such as: 2
        - When no message does, reply: none

        {written}
        """;
}
