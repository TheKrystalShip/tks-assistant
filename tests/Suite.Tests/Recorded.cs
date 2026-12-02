using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Assistant.Suite.Turns;

namespace TheKrystalShip.Assistant.Suite.Tests;

/// <summary>Turns built from frames as the harness writes them, and cases built from their JSON.</summary>
internal static class Recorded
{
    public static RecordedFrame Frame(string name, string data) => new(name, new RawJson(data), 0);

    /// <summary>A turn folded from <paramref name="frames"/>, its calls numbered from <paramref name="order"/>.</summary>
    public static TurnResult Turn(int order, params RecordedFrame[] frames)
    {
        var result = new TurnResult();
        var folder = new TurnFolder(result, order);
        foreach (var frame in frames)
        {
            // The runner rejects every ask a case does not allow, and records it so.
            if (folder.Fold(frame) is { } asked)
                result.Asks.Add(new AskRecord(asked.Tool, asked.RequestId, asked.Title, "reject"));
        }
        return result;
    }

    public static TurnResult Turn(params RecordedFrame[] frames) => Turn(0, frames);

    public static RecordedFrame Started(string callId, string tool, string arguments = "{}") =>
        Frame("tool.started", $$"""{"type":"tool.started","seq":1,"callId":"{{callId}}","tool":"{{tool}}","arguments":{{arguments}}}""");

    public static RecordedFrame Success(string callId, string tool, string text) =>
        Frame("tool.success", $$"""{"type":"tool.success","seq":2,"callId":"{{callId}}","tool":"{{tool}}","text":{{Quote(text)}},"durationMs":3}""");

    public static RecordedFrame Failed(string callId, string tool, string text) =>
        Frame("tool.failed", $$"""{"type":"tool.failed","seq":2,"callId":"{{callId}}","tool":"{{tool}}","text":{{Quote(text)}},"durationMs":3}""");

    public static RecordedFrame Asked(string tool, string title = "Do it") =>
        Frame("permission.asked", $$$"""{"type":"permission.asked","seq":3,"request":{"requestId":"per_1","callId":"c1","tool":"{{{tool}}}","permission":"{{{tool}}}","patterns":["x"],"always":["x"],"title":"{{{title}}}","notification":true}}""");

    public static RecordedFrame Final(string text) =>
        Frame("turn.final", $$"""{"type":"turn.final","seq":9,"text":{{Quote(text)}},"recordId":4,"outcome":"ok"}""");

    /// <summary>A call that ran and answered, with the reply that followed it.</summary>
    public static IEnumerable<RecordedFrame> Call(string callId, string tool, string arguments = "{}", string result = "done") =>
        [Started(callId, tool, arguments), Success(callId, tool, result)];

    public static SuiteCase Case(string json, string? path = null)
    {
        var file = path ?? Path.Combine(Path.GetTempPath(), "suite-case-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, json);
        try
        {
            return SuiteCases.Load(file).Single();
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string Quote(string text) =>
        "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
}
