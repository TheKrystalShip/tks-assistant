using System.Diagnostics;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Suite.Turns;

/// <summary>What a turn is run on, and how it is answered.</summary>
/// <param name="Allow">Whether what the turn asks to be allowed is allowed, once each time; it is rejected otherwise.</param>
/// <param name="Order">The position the turn's first call takes among the conversation's calls.</param>
internal sealed record TurnTerms(AcpSurface Surface, string ConversationId, bool Allow, TimeSpan Timeout, int Order);

/// <summary>Holds the conversation of a case as a site's page does, and answers every ask as the case's person.</summary>
internal static class TurnClient
{
    /// <summary>What the runner answers an ask with when the case does not allow it: a rejection the model reads.</summary>
    public const string RejectFeedback = "The person declined.";

    /// <summary>The surface the runner's answers are recorded as sent from.</summary>
    public const string AnswerSource = "suite";

    /// <summary>Sends a message and reads the turn it opens to its end.</summary>
    public static Task<TurnResult> SayAsync(
        TurnTerms terms, string messageId, string say, IReadOnlyList<QuestionAnswer>? answers, IReadOnlyList<string>? files, CancellationToken cancellationToken) =>
        RunAsync(terms, Describe(say, answers), async limit =>
        {
            var sent = await terms.Surface.SendAsync(
                terms.ConversationId, say, limit, messageId, answers is null ? null : new AcpTerms { Answers = answers }, files);
            return sent is { TurnId: { } turnId, Held: false } ? terms.Surface.Turn(turnId, terms.ConversationId) : null;
        }, cancellationToken);

    /// <summary>Reads a turn that the harness began to its end.</summary>
    public static Task<TurnResult> FollowAsync(TurnTerms terms, string turnId, CancellationToken cancellationToken) =>
        RunAsync(terms, "", async limit => await terms.Surface.ShowAsync(terms.ConversationId, turnId, limit), cancellationToken);

    private static async Task<TurnResult> RunAsync(
        TurnTerms terms, string say, Func<CancellationToken, Task<AcpToldTurn?>> open, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(terms.Timeout);
        var began = Stopwatch.GetTimestamp();
        AcpToldTurn? turn = null;
        var asks = new List<AskRecord>();
        string? error = null;
        try
        {
            turn = await open(limit.Token);
            if (turn is null)
                error = "the conversation's inbox held the message: another turn runs on it";
            while (turn is { StopReason: null })
            {
                await turn.UntilAsync(t => t.StopReason is not null || t.Asks.Count > asks.Count, limit.Token);
                while (turn.Asks.Count > asks.Count)
                {
                    var ask = turn.Asks[asks.Count];
                    var reply = terms.Allow ? PermissionReplies.Once : PermissionReplies.Reject;
                    await terms.Surface.AnswerAsync(ask, reply, limit.Token, terms.Allow ? null : RejectFeedback);
                    asks.Add(new AskRecord(ask.Request.Tool, ask.Request.RequestId, ask.Request.Title, reply));
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error = $"no end to the turn within {terms.Timeout.TotalSeconds:0} s";
        }
        catch (Exception ex) when (ex is AcpRefusedException or InvalidOperationException or JsonException)
        {
            error = ex is AcpRefusedException refused ? $"{refused.Code}: {refused.Message}" : ex.Message;
        }
        finally
        {
            // A turn outlives who reads it: one the runner leaves is stopped, so it changes nothing after the runner has moved on.
            if (turn is { StopReason: null })
                await terms.Surface.StopAsync(turn, CancellationToken.None);
        }

        var result = turn is null ? new TurnResult() : Read(turn, terms.Order, began);
        result.Say = say;
        result.Asks.AddRange(asks);
        result.Error = error ?? result.Error;
        result.Seconds = Math.Round(Stopwatch.GetElapsedTime(began).TotalSeconds, 2);
        return result;
    }

    /// <summary>What the checks and the report take of a turn, its calls numbered from <paramref name="order"/>.</summary>
    internal static TurnResult Read(AcpToldTurn turn, int order, long began = 0)
    {
        var usage = turn.End.Usage;
        var result = new TurnResult
        {
            Reply = turn.Reply.Trim(),
            PromptTokens = usage?.PromptTokens,
            CachedTokens = usage?.CachedTokens,
            ResponseTokens = usage?.ResponseTokens,
            Error = turn.StopReason is "error" or "cancelled" ? $"{turn.End.Code}: {turn.Failure ?? turn.StopReason}" : null,
        };
        result.Messages.AddRange(turn.Messages.Select(m => new RecordedMessage(
            new RawJson(System.Text.Encoding.UTF8.GetString(m.Message.Line)), Math.Round(Stopwatch.GetElapsedTime(began, m.At).TotalSeconds, 2))));
        result.Calls.AddRange(turn.Calls.Select((call, i) => new CallRecord
        {
            CallId = call.Id, Tool = call.Tool, Arguments = call.Arguments, Class = call.Class, Result = call.Text, Failed = call.Failed, Ended = call.Ended,
            Card = call.Card is { } card ? KindOf(card) : null, Order = order + i,
        }));
        result.Questions.AddRange(turn.Questions.Select(q => new QuestionRecord(q.Question, q.Header, [.. q.Options.Select(o => o.Label)])));
        result.Gates.AddRange(turn.SentBack);
        result.Beside.AddRange(turn.PastFound.Select(LineOf));
        result.Past.AddRange((turn.End.Past ?? []).Select(LineOf));
        return result;
    }

    private static string Describe(string say, IReadOnlyList<QuestionAnswer>? answers) =>
        answers is { Count: > 0 }
            ? (say.Length > 0 ? say + " " : "") + "(answers) " + string.Join("; ", answers.Select(a =>
                $"{a.Header ?? a.Question}: {string.Join(", ", a.Labels.Concat(a.Text is { Length: > 0 } text ? [text] : []))}"))
            : say;

    private static string LineOf(PastTurn turn) => turn.Said is { } said ? $"{turn.Title}: \"{said}\"" : turn.Title;

    // A card is the product's own shape; its kind is read when it is an object that names one.
    private static string? KindOf(string card)
    {
        try
        {
            return JsonLeaves.Of(card).FirstOrDefault(l => l.Path == "kind" && l.IsString)?.Text;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
