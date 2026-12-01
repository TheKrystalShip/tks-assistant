using System.Text.Json;

using ModelContextProtocol.Protocol;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>
/// How the fake harness answers the elicitations a call makes, and what it saw. A script answers every elicitation
/// with <see cref="Answer"/>, and runs <see cref="Before"/> first.
/// </summary>
public sealed class ElicitationScript
{
    private readonly List<ElicitRequestParams> _seen = [];

    /// <summary>Answers an elicitation.</summary>
    public Func<ElicitRequestParams, ElicitResult> Answer { get; set; } = _ => new ElicitResult { Action = "cancel" };

    /// <summary>Runs before the answer goes back, as the harness's own work does while it waits for a person.</summary>
    public Action<ElicitRequestParams>? Before { get; set; }

    /// <summary>The elicitations the server put, in order.</summary>
    public IReadOnlyList<ElicitRequestParams> Seen
    {
        get { lock (_seen) return [.. _seen]; }
    }

    /// <summary>A script that answers an ask with <paramref name="reply"/>.</summary>
    public static ElicitationScript Replying(string reply, string action = "accept") => new()
    {
        Answer = _ => new ElicitResult
        {
            Action = action,
            Content = action == "accept"
                ? new Dictionary<string, JsonElement> { [McpKeys.ReplyProperty] = ToolArguments.Of(("v", reply))["v"] }
                : null,
        },
    };

    /// <summary>A script that answers a question with <paramref name="content"/>.</summary>
    public static ElicitationScript Answering(Dictionary<string, JsonElement> content) => new()
    {
        Answer = _ => new ElicitResult { Action = "accept", Content = content },
    };

    internal ValueTask<ElicitResult> HandleAsync(ElicitRequestParams? request)
    {
        if (request is null)
            return ValueTask.FromResult(new ElicitResult { Action = "cancel" });
        lock (_seen)
            _seen.Add(request);
        Before?.Invoke(request);
        return ValueTask.FromResult(Answer(request));
    }
}
