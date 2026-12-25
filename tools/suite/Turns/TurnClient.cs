using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Suite.Json;

namespace TheKrystalShip.Assistant.Suite.Turns;

/// <summary>
/// Runs one turn on the harness's own routes and folds its stream into a <see cref="TurnResult"/>, answering every
/// permission ask as the case's person.
/// </summary>
public static class TurnClient
{
    /// <summary>What the runner answers an ask with when the case does not allow it: a rejection the model reads.</summary>
    public const string RejectFeedback = "The person declined.";

    /// <summary>The surface the runner's answers are recorded as sent from.</summary>
    public const string AnswerSource = "suite";

    /// <summary>
    /// Opens the turn <paramref name="request"/> asks for on <paramref name="harness"/> (a client that carries the front's key
    /// and the agent) and reads it to its end. An ask is answered <c>once</c> when <paramref name="allow"/>, and rejected
    /// with <see cref="RejectFeedback"/> otherwise. A turn not ended within <paramref name="timeout"/> is cancelled.
    /// </summary>
    /// <param name="order">The position the turn's first call takes among the conversation's calls.</param>
    public static async Task<TurnResult> RunAsync(
        HttpClient harness, TurnRequest request, bool allow, TimeSpan timeout, int order, CancellationToken cancellationToken)
    {
        var result = new TurnResult { Say = Describe(request) };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var clock = Stopwatch.StartNew();
        var folder = new TurnFolder(result, order);
        string? turnId = null;

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.Turns)
            {
                Content = JsonContent.Create(request, AgentContractsJsonContext.Default.TurnRequest),
            };
            using var response = await harness.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                result.Error = $"the harness answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(limit.Token)}";
                return result;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? name = null;
            string? data = null;
            while (await reader.ReadLineAsync(limit.Token) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    name = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data = line["data:".Length..].TrimStart();
                }
                else if (line.Length == 0 && name is not null)
                {
                    var frame = new RecordedFrame(name, new RawJson(data ?? "{}"), Math.Round(clock.Elapsed.TotalSeconds, 2));
                    name = null;
                    data = null;
                    if (frame.Event == FrameTypes.Heartbeat)
                        continue;

                    var asked = folder.Fold(frame);
                    if (frame.Event == FrameTypes.TurnAdmitted)
                        turnId = folder.TurnId;
                    else if (asked is not null && turnId is not null)
                        result.Asks.Add(await AnswerAsync(harness, request.Person.Subject, turnId, asked, allow, limit.Token));

                    if (frame.Event is FrameTypes.TurnFinal or FrameTypes.TurnError or FrameTypes.InputHeld)
                        break;
                }
            }

            if (!folder.Ended && result.Error is null)
                result.Error = "the stream ended before the turn did";
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result.Error = $"no end to the turn within {timeout.TotalSeconds:0} s";
        }
        catch (HttpRequestException ex)
        {
            result.Error = ex.Message;
        }
        catch (JsonException ex)
        {
            result.Error = $"a frame was not readable: {ex.Message}";
        }
        finally
        {
            // A turn outlives its reader, so one the runner stops reading is stopped here and changes nothing after the
            // runner has moved on.
            if (turnId is not null && !folder.Ended)
                await CancelAsync(harness, turnId);
            result.Seconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        }

        return result;
    }

    private static async Task<AskRecord> AnswerAsync(
        HttpClient harness, string subject, string turnId, AskedRequest asked, bool allow, CancellationToken cancellationToken)
    {
        var post = new PermissionReplyPost
        {
            Reply = allow ? PermissionReplies.Once : PermissionReplies.Reject,
            Message = allow ? null : RejectFeedback,
            Source = AnswerSource,
        };
        using var response = await harness.PostAsync(
            HarnessRoutes.PermissionReply(subject, turnId, asked.RequestId),
            JsonContent.Create(post, AgentContractsJsonContext.Default.PermissionReplyPost),
            cancellationToken);
        return new AskRecord(asked.Tool, asked.RequestId, asked.Title, response.IsSuccessStatusCode ? post.Reply : $"unanswered ({(int)response.StatusCode})");
    }

    private static async Task CancelAsync(HttpClient harness, string turnId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var _ = await harness.DeleteAsync(HarnessRoutes.Turn(turnId), limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // The turn's failure is reported either way.
        }
    }

    private static string Describe(TurnRequest request) =>
        request.Answers is { Count: > 0 } answers
            ? (request.Prompt.Length > 0 ? request.Prompt + " " : "") + "(answers) " + string.Join("; ", answers.Select(a =>
                $"{a.Header ?? a.Question}: {string.Join(", ", a.Labels.Concat(a.Text is { Length: > 0 } text ? [text] : []))}"))
            : request.Prompt;
}

/// <summary>Folds a turn's frames, one at a time, into its <see cref="TurnResult"/>.</summary>
public sealed class TurnFolder(TurnResult result, int order)
{
    private readonly StringBuilder _deltas = new();
    private int _order = order;

    public string? TurnId { get; private set; }

    /// <summary>Whether the turn's terminal frame has been read.</summary>
    public bool Ended { get; private set; }

    /// <summary>The position the next call takes among the conversation's calls.</summary>
    public int NextOrder => _order;

    /// <summary>Records <paramref name="frame"/>; answers the ask it carries when it is one.</summary>
    /// <exception cref="JsonException">The frame's data is not the frame's shape.</exception>
    public AskedRequest? Fold(RecordedFrame frame)
    {
        result.Frames.Add(frame);
        var context = SuiteJsonContext.Default;
        var data = frame.Data.Text;
        switch (frame.Event)
        {
            case FrameTypes.TurnAdmitted:
                TurnId = JsonSerializer.Deserialize(data, context.AdmittedData)?.TurnId;
                break;

            case FrameTypes.InputHeld:
                Ended = true;
                result.Error = "the conversation's inbox held the message: another turn runs on it";
                break;

            case FrameTypes.TextDelta:
                _deltas.Append(JsonSerializer.Deserialize(data, context.TextData)?.Text);
                break;

            case FrameTypes.TurnGated:
                result.Gates.Add(JsonSerializer.Deserialize(data, context.GatedData)!.Gate);
                break;

            case FrameTypes.TextReset:
                if (JsonSerializer.Deserialize(data, context.ResetData)?.Hook is { } check)
                    result.Gates.Add(check.Hook);
                _deltas.Clear();
                break;

            case FrameTypes.PastFound:
                result.Beside.AddRange(JsonSerializer.Deserialize(data, context.PastFoundData)!.Turns.Select(LineOf));
                break;

            case FrameTypes.ToolStarted:
            {
                var started = JsonSerializer.Deserialize(data, context.ToolStartedData)!;
                result.Calls.Add(new CallRecord
                {
                    CallId = started.CallId,
                    Tool = started.Tool,
                    Arguments = started.Arguments?.Text ?? "{}",
                    Class = started.Class,
                    Order = _order++,
                });
                break;
            }

            case FrameTypes.ToolSuccess or FrameTypes.ToolFailed:
            {
                var ended = JsonSerializer.Deserialize(data, context.ToolEndedData)!;
                var call = result.Calls.LastOrDefault(c => c.CallId == ended.CallId && !c.Ended);
                if (call is null)
                {
                    call = new CallRecord { CallId = ended.CallId, Tool = ended.Tool, Order = _order++ };
                    result.Calls.Add(call);
                }

                call.Result = ended.Text;
                call.Failed = frame.Event == FrameTypes.ToolFailed;
                call.Ended = true;
                call.Card = ended.Card is { } card ? KindOf(card) : null;
                break;
            }

            case FrameTypes.PermissionAsked:
                return JsonSerializer.Deserialize(data, context.AskedData)?.Request;

            case FrameTypes.Question:
                result.Questions.Clear();
                foreach (var question in JsonSerializer.Deserialize(data, context.QuestionData)?.Questions ?? [])
                    result.Questions.Add(new QuestionRecord(question.Question, question.Header, [.. question.Options.Select(o => o.Label)]));
                break;

            case FrameTypes.TurnFinal:
            {
                var final = JsonSerializer.Deserialize(data, context.FinalData)!;
                Ended = true;
                result.Reply = final.Text.Length > 0 ? final.Text : _deltas.ToString().Trim();
                result.PromptTokens = final.Usage?.PromptTokens;
                result.CachedTokens = final.Usage?.CachedTokens;
                result.ResponseTokens = final.Usage?.ResponseTokens;
                result.Past.AddRange((final.Past ?? []).Select(LineOf));
                break;
            }

            case FrameTypes.TurnError:
            {
                var error = JsonSerializer.Deserialize(data, context.ErrorData)!;
                Ended = true;
                result.Reply = _deltas.ToString().Trim();
                result.Error = $"{error.Code}: {error.Message}";
                break;
            }
        }

        return null;
    }

    private static string LineOf(PastData turn) => turn.Said is { } said ? $"{turn.Title}: \"{said}\"" : turn.Title;

    // A card is the product's own shape; its kind is read when it is an object that names one.
    private static string? KindOf(RawJson card)
    {
        try
        {
            return JsonLeaves.Of(card.Text).FirstOrDefault(l => l.Path == "kind" && l.IsString)?.Text;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
