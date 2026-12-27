using System.Text;

using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Suite.Tests;

/// <summary>Something the runner was told of a turn: an update of the protocol as the harness writes it, or an ask it rejected.</summary>
internal sealed record Told(string? Update, AskRecord? Ask = null);

/// <summary>Turns built from what the harness tells of them, and cases built from their JSON.</summary>
internal static class Recorded
{
    /// <summary>A turn read from what was told of it, its calls numbered from <paramref name="order"/>.</summary>
    public static TurnResult Turn(int order, params Told[] told)
    {
        var turn = new AcpToldTurn("t_1", "suite-x");
        foreach (var update in told.Select(t => t.Update).OfType<string>())
        {
            var line = Encoding.UTF8.GetBytes($$$$$$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"suite-x","update":{{{{{{{update}}}}}}}}}""");
            var message = new AcpMessage("session/update", null, line);
            turn.Take(message.Params(AcpSurfaceJsonContext.Default.AcpCallAcpUpdated).Update, message);
        }

        var result = TurnClient.Read(turn, order);
        result.Asks.AddRange(told.Select(t => t.Ask).OfType<AskRecord>());
        return result;
    }

    public static TurnResult Turn(params Told[] told) => Turn(0, told);

    public static Told Words(string text) => new(
        $$$$$$$"""{"sessionUpdate":"agent_message_chunk","messageId":"t_1/reply","content":{"type":"text","text":{{{{{{{Quote(text)}}}}}}}}}""");

    /// <summary>What was written is taken back, by <paramref name="check"/> when one did it.</summary>
    public static Told TakenBack(string? check = null) => new(
        $$"""{"sessionUpdate":"agent_message","messageId":"t_1/reply","content":[]{{(check is null ? "" : $$$""","_meta":{"thekrystalship.com/hook":{"hook":"{{{check}}}","title":"A check"}}""")}}}""");

    /// <summary>A state of the turn, with what is said of it beside the protocol, as JSON.</summary>
    public static Told State(string facts, string state = "running", string? more = null) => new(
        $$$"""{"sessionUpdate":"state_update","state":"{{{state}}}"{{{more}}},"_meta":{"thekrystalship.com/turnId":"t_1","thekrystalship.com/turn":{{{facts}}}}}""");

    public static Told Started(string callId, string tool, string arguments = "{}", string toolClass = "read") => new(
        $$$$$$$"""{"sessionUpdate":"tool_call_update","toolCallId":"t_1/{{{{{{{callId}}}}}}}","name":"{{{{{{{tool}}}}}}}","status":"in_progress","rawInput":{{{{{{{arguments}}}}}}},"_meta":{"thekrystalship.com/call":{"callId":"{{{{{{{callId}}}}}}}","class":"{{{{{{{toolClass}}}}}}}"}}}""");

    public static Told Success(string callId, string tool, string text, string? card = null) => Ended(callId, tool, text, "completed", card);

    public static Told Failed(string callId, string tool, string text) => Ended(callId, tool, text, "failed", null);

    private static Told Ended(string callId, string tool, string text, string status, string? card) => new(
        $$$$$$$"""{"sessionUpdate":"tool_call_update","toolCallId":"t_1/{{{{{{{callId}}}}}}}","name":"{{{{{{{tool}}}}}}}","status":"{{{{{{{status}}}}}}}","content":[{"type":"content","content":{"type":"text","text":{{{{{{{Quote(text)}}}}}}}}}],"_meta":{"thekrystalship.com/call":{"callId":"{{{{{{{callId}}}}}}}"{{{{{{{(card is null ? "" : ",\"card\":" + card)}}}}}}}}}}""");

    /// <summary>What a call asks the person, as JSON.</summary>
    public static Told Question(string callId, string questions) => new(
        $$$$$$$"""{"sessionUpdate":"tool_call_update","toolCallId":"t_1/{{{{{{{callId}}}}}}}","_meta":{"thekrystalship.com/call":{"callId":"{{{{{{{callId}}}}}}}","questions":{{{{{{{questions}}}}}}}}}}""");

    /// <summary>An ask, which the runner rejects in a case that does not allow it, and records so.</summary>
    public static Told Asked(string tool, string title = "Do it") => new(null, new AskRecord(tool, "per_1", title, "reject"));

    public static Told Final(string text, string more = "") => State(
        $$"""{"recordId":4,"outcome":"ok","text":{{Quote(text)}}{{more}}}""", "idle", ",\"stopReason\":\"end_turn\"");

    public static Told Error(string code, string message) => State(
        $$"""{"code":"{{code}}"}""", "idle", $$""","stopReason":"error","error":{"code":-32603,"message":{{Quote(message)}}}""");

    /// <summary>A call that ran and answered.</summary>
    public static IEnumerable<Told> Call(string callId, string tool, string arguments = "{}", string result = "done") =>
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
