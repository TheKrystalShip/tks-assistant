using System.Globalization;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Whether a person asked, in a conversation, for a saved line to be forgotten. The memory review takes out lines that no longer hold, and
/// what was said of them stays findable (<see cref="PastIndex"/>), since nobody asked for it to go; it also takes out what the person asked to
/// have forgotten when the turn they asked in did not, and that is not to be found any more.
/// </summary>
/// <remarks>
/// The main model reads what the person wrote, in a request of its own, and reasons before it answers: without that it misses wishes however
/// it is asked (<c>tools/forget-wish</c>). Everything but its no counts as asked: another word, no slot free, no answer in time, more text
/// than is read. The question names the line, so that one old wish about another thing does not count for every line that is taken out
/// after it.
/// </remarks>
internal sealed class ForgetWish(
    IConversationStore conversations, IBackendScheduler scheduler, IOptions<HarnessOptions> options, ILogger<ForgetWish> logger)
{
    /// <summary>The most characters read together; a person who wrote more may have asked in what is not read.</summary>
    private const int Chars = 12_000;

    /// <summary>What the reasoning and the answer may run to. One that runs longer has found no clear no.</summary>
    private const int Tokens = 2_048;

    /// <summary>The longest the answer is waited for. Nobody waits with it.</summary>
    private static readonly TimeSpan Within = TimeSpan.FromMinutes(2);

    private readonly PastOptions _options = options.Value.PastConversations;

    /// <summary>Whether the person asked in the conversation for what <paramref name="line"/> says to be forgotten, or may have.</summary>
    /// <param name="plugin">The agent.</param>
    /// <param name="conversation">The conversation, by its key in the store.</param>
    /// <param name="line">The saved line that is taken out.</param>
    /// <param name="family">The prompt family of the conversation, whose slot the request leaves alone.</param>
    public async Task<bool> MayCoverAsync(string plugin, string conversation, string line, string family, CancellationToken cancellationToken)
    {
        var (written, messages) = (new StringBuilder(), 0);
        var history = await conversations.GetHistoryAsync(plugin, conversation, cancellationToken);
        // A turn nobody started holds no message of the person's; what they sent while it ran is theirs.
        foreach (var turn in history.Select(e => e.Turn).OfType<ConversationTurnRecord>())
            foreach (var text in (turn is { Source: null, Unattended: not true } ? new[] { turn.UserPrompt } : []).Concat((turn.Steers ?? []).Select(s => s.Text)))
                if (text.Trim() is { Length: > 0 } message)
                    written.Append(CultureInfo.InvariantCulture, $"[{++messages}] ").Append(message).Append('\n');
        if (written.Length > Chars)
            return true;

        var answer = await scheduler.ChatAsideAsync(
            family, [LlmMessage.User(Question(line, written.ToString()))],
            new LlmRequestOptions { Think = true, MaxTokens = Tokens }, _options.SlotQuiet, Within, cancellationToken);
        var asked = !string.Equals(answer?.Content?.Trim().TrimEnd('.'), "no", StringComparison.OrdinalIgnoreCase);
        logger.LogInformation(
            "A memory review of {Agent} takes a line out: {Verdict}", plugin,
            !asked ? "nobody asked, so what was said stays findable" : answer is null ? "whether the person asked is not known" : "the person asked, or may have");
        return asked;
    }

    internal static string Question(string line, string written) =>
        $"""
        A person's assistant has this saved about them: "{line}"

        Below are the messages the person wrote in one conversation, each with its number, the oldest first.

        {written}
        Does the person ask, in any of them, for what the saved line says to be forgotten, or not to be kept?

        - yes: they do, or they may. To delete it, wipe it, let go of it or stop bringing it up is to have it forgotten. They can name what the line is about in any words and any language, call it old, name several things, or mean everything; "forget that" is about what they wrote just before.
        - no: they want nothing forgotten, or only what the line is not about. That something changed, ended or was wrong is no wish by itself, nor is deleting a file or a server.
        - When it is not clear, reply yes.
        - Reply with one word: yes or no
        """;
}
