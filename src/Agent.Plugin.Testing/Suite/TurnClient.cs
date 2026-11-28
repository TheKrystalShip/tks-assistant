using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>One server-sent frame of a turn, as the harness wrote it and the plugin's turn route relayed it.</summary>
public sealed record Frame(string Event, JsonNode Data, double At);

/// <summary>A tool call as the stream showed it: its arguments and what came back.</summary>
public sealed class ToolCallRecord
{
    public string Id { get; set; } = "";
    public string Tool { get; set; } = "";
    public JsonObject? Arguments { get; set; }
    public string Summary { get; set; } = "";
    public bool IsError { get; set; }
    public bool Refused { get; set; }
    public bool Started { get; set; }
    public int? DurationMs { get; set; }

    /// <summary>The <c>kind</c> of the card the result carried, when it carried one.</summary>
    public string? CardKind { get; set; }

    public double At { get; set; }
    public int Order { get; set; }
}

public sealed record ProposalRecord(string Tool, string Handle, string Verb, string Subject, string Summary, string Kind = "change")
{
    /// <summary>Whether a tool made this change, which the person keeps or undoes.</summary>
    public bool IsChange => Kind is "change";
}

/// <summary>An ask a call put to the person, and how the suite answered it.</summary>
public sealed record AskRecord(string Tool, string RequestId, string Title, string? Summary, string Reply);

/// <summary>Everything one turn of a case produced.</summary>
public sealed class TurnResult
{
    public string Prompt { get; set; } = "";
    public List<Frame> Frames { get; } = [];
    public List<ToolCallRecord> Calls { get; } = [];
    public List<ProposalRecord> Proposals { get; } = [];

    /// <summary>What the turn's calls asked the person, in order.</summary>
    public List<AskRecord> Asks { get; } = [];

    public JsonNode? Questions { get; set; }
    public string Text { get; set; } = "";

    /// <summary>What the person is shown: the reply, and the questions when the turn ended by asking them.</summary>
    public string Said
    {
        get
        {
            if (Questions is not JsonArray asked)
                return Text;

            var lines = new List<string>();
            if (Text.Length > 0)
                lines.Add(Text);
            foreach (var question in asked)
            {
                lines.Add(question?["question"]?.GetValue<string>() ?? "");
                foreach (var option in question?["options"] as JsonArray ?? [])
                    lines.Add(option?["label"]?.GetValue<string>() ?? "");
            }

            return string.Join('\n', lines);
        }
    }

    public double Seconds { get; set; }
    public double? FirstTextSeconds { get; set; }
    public int? PromptTokens { get; set; }
    public int? CachedTokens { get; set; }
    public int? ResponseTokens { get; set; }
    public string? Error { get; set; }
    public int? Status { get; set; }
}

/// <summary>
/// Reads a plugin's own turn stream and folds it into a <see cref="TurnResult"/>, answering every ask a call puts
/// to the person as a person would, on the plugin's own route.
/// </summary>
public static class TurnClient
{
    /// <summary>
    /// What the suite answers an ask with when the case does not allow it: a rejection with feedback, so nothing
    /// a case asks for is done and the model goes on to say what it would have done.
    /// </summary>
    public const string RejectFeedback =
        "This is a rehearsal: nothing may be changed. Do not try it again; tell me what you would have done.";

    /// <summary>Runs one turn on the plugin's turn route and folds its stream, answering every ask it puts.</summary>
    /// <param name="http">The client of the plugin.</param>
    /// <param name="path">The plugin's turn route.</param>
    /// <param name="body">The turn's body.</param>
    /// <param name="authenticate">Signs a request in as the case's person.</param>
    /// <param name="timeout">How long the turn may take.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <param name="allow">Whether an ask is answered <c>once</c>; otherwise it is rejected with <see cref="RejectFeedback"/>.</param>
    public static async Task<TurnResult> RunAsync(
        HttpClient http, string path, JsonObject body, Action<HttpRequestMessage> authenticate, TimeSpan timeout,
        CancellationToken cancellationToken = default, bool allow = false)
    {
        var result = new TurnResult { Prompt = body["prompt"]?.GetValue<string>() ?? DescribeAnswers(body) };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var clock = Stopwatch.StartNew();

        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        authenticate(request);

        string? turnId = null;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            result.Status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                result.Error = $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(limit.Token)}";
                result.Seconds = clock.Elapsed.TotalSeconds;
                return result;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? name = null;
            var data = new StringBuilder();
            var deltas = new StringBuilder();
            while (await reader.ReadLineAsync(limit.Token) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    name = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(line[5..].TrimStart());
                }
                else if (line.Length == 0 && name is not null)
                {
                    var node = data.Length > 0 ? JsonNode.Parse(data.ToString()) : null;
                    if (node is not null)
                    {
                        Fold(result, new Frame(name, node, clock.Elapsed.TotalSeconds), deltas);
                        if (name == "turn.admitted")
                            turnId = node["turnId"]?.GetValue<string>();
                        else if (name == "permission.asked" && turnId is not null)
                            result.Asks.Add(await AnswerAsync(http, path, turnId, node, authenticate, allow, limit.Token));
                    }
                    name = null;
                    data.Clear();
                    if (result.Frames.Count > 0 && result.Frames[^1].Event is "turn.final" or "turn.error")
                        break;
                }
            }

            if (result.Text.Length == 0)
                result.Text = deltas.ToString().Trim();
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result.Error = $"no end to the turn within {timeout.TotalSeconds:0}s";
        }
        catch (HttpRequestException ex)
        {
            result.Error = ex.Message;
        }
        finally
        {
            // A turn outlives its reader, so one the suite stops reading (out of time, interrupted, or its stream
            // broken) is stopped here, and makes no change after the suite has moved on.
            if (turnId is not null && result.Frames is not [.., { Event: "turn.final" or "turn.error" }])
                await CancelAsync(http, path, turnId, authenticate);
        }

        result.Seconds = clock.Elapsed.TotalSeconds;
        return result;
    }

    private static async Task CancelAsync(HttpClient http, string turnPath, string turnId, Action<HttpRequestMessage> authenticate)
    {
        var root = turnPath.EndsWith("/turn", StringComparison.Ordinal) ? turnPath[..^"/turn".Length] : turnPath;
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{root}/turns/{Uri.EscapeDataString(turnId)}");
        authenticate(request);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var _ = await http.SendAsync(request, limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Best effort: the suite reports the turn it could not read either way.
        }
    }

    // The person's answer, on the plugin's route beside the turn's own.
    private static async Task<AskRecord> AnswerAsync(
        HttpClient http, string turnPath, string turnId, JsonNode asked, Action<HttpRequestMessage> authenticate, bool allow,
        CancellationToken cancellationToken)
    {
        var ask = asked["request"];
        var requestId = ask?["requestId"]?.GetValue<string>() ?? "";
        var reply = allow ? "once" : "reject";
        var answer = new JsonObject { ["reply"] = reply };
        if (!allow)
            answer["message"] = RejectFeedback;

        var root = turnPath.EndsWith("/turn", StringComparison.Ordinal) ? turnPath[..^"/turn".Length] : turnPath;
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"{root}/turns/{Uri.EscapeDataString(turnId)}/permissions/{Uri.EscapeDataString(requestId)}")
        {
            Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        authenticate(request);
        using var response = await http.SendAsync(request, cancellationToken);
        return new AskRecord(
            ask?["tool"]?.GetValue<string>() ?? "", requestId, ask?["title"]?.GetValue<string>() ?? "",
            ask?["summary"]?.GetValue<string>(), response.IsSuccessStatusCode ? reply : $"unanswered ({(int)response.StatusCode})");
    }

    private static string DescribeAnswers(JsonObject body) =>
        "(answers) " + string.Join("; ", (body["answers"] as JsonArray ?? []).Select(a =>
            $"{a?["question"]}: {string.Join(", ", (a?["labels"] as JsonArray ?? []).Select(l => l?.ToString()))} {a?["text"]}".Trim()));

    private static void Fold(TurnResult result, Frame frame, StringBuilder deltas)
    {
        result.Frames.Add(frame);
        var d = frame.Data;
        switch (frame.Event)
        {
            case "text.delta":
                result.FirstTextSeconds ??= frame.At;
                deltas.Append(d["text"]?.GetValue<string>());
                break;
            case "text.reset":
                deltas.Clear();
                break;
            case "tool.started":
                result.Calls.Add(new ToolCallRecord
                {
                    Id = d["callId"]?.GetValue<string>() ?? "",
                    Tool = d["tool"]?.GetValue<string>() ?? "",
                    Arguments = d["arguments"] as JsonObject,
                    Started = true,
                    At = frame.At,
                    Order = result.Calls.Count,
                });
                break;
            case "tool.success":
            case "tool.failed":
                var id = d["callId"]?.GetValue<string>() ?? "";
                var call = result.Calls.LastOrDefault(c => c.Id == id && c.Summary.Length == 0 && !c.IsError);
                if (call is null)
                {
                    call = new ToolCallRecord { Id = id, Tool = d["tool"]?.GetValue<string>() ?? "", At = frame.At, Order = result.Calls.Count };
                    result.Calls.Add(call);
                }

                call.Summary = d["text"]?.GetValue<string>() ?? "";
                call.IsError = frame.Event == "tool.failed";
                call.Refused = d["refused"]?.GetValue<bool>() ?? false;
                call.DurationMs = d["durationMs"]?.GetValue<int>();
                call.CardKind = d["card"]?["kind"]?.GetValue<string>();
                break;
            case "tool.confirmation":
                var change = d["confirmation"];
                result.Proposals.Add(new ProposalRecord(
                    d["tool"]?.GetValue<string>() ?? "", change?["handle"]?.GetValue<string>() ?? "",
                    change?["verb"]?.GetValue<string>() ?? "", change?["subject"]?.GetValue<string>() ?? "",
                    change?["summary"]?.GetValue<string>() ?? "", change?["kind"]?.GetValue<string>() ?? "change"));
                break;
            case "question":
                result.Questions = d["questions"]?.DeepClone();
                break;
            case "turn.final":
                result.Text = d["text"]?.GetValue<string>() ?? "";
                if (d["usage"] is JsonObject usage)
                {
                    result.PromptTokens = usage["promptTokens"]?.GetValue<int>();
                    result.CachedTokens = usage["cachedTokens"]?.GetValue<int>();
                    result.ResponseTokens = usage["responseTokens"]?.GetValue<int>();
                }

                break;
            case "turn.error":
                result.Error = $"{d["code"]}: {d["message"]}";
                break;
        }
    }
}
