using System.Text;
using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Notices a model calling the same tool with the same arguments over and over. The third identical
/// call in a row is a loop, not progress, and the agent loop answers it instead of running it. A call
/// made again later in the turn, with other calls between, runs, since what it reads may have changed;
/// when its answer is the one it gave before, the model is told so. Two calls are the same when their
/// tool is and their arguments are equal as JSON, whatever order the properties were written in.
/// </summary>
internal sealed class RepeatedCallGuard
{
    /// <summary>Identical consecutive calls a turn may make; the next one is refused.</summary>
    internal const int Allowed = 2;

    /// <summary>Added to what the model reads of an answer that a call already gave this turn.</summary>
    internal const string SameAnswerNote =
        "\n\n(This exact call was already made this turn and gave this same answer. Making it again will not "
        + "change it: use what it says, make a different call, or answer.)";

    private readonly Dictionary<string, HashSet<string>> _answers = new(StringComparer.Ordinal);
    private string? _last;
    private int _run;

    /// <summary>How many calls in a row, the last recorded one included, have been that same call.</summary>
    public int Run => _run;

    /// <summary>Records <paramref name="call"/> and says whether it is one call too many in a row.</summary>
    public bool IsRepeat(LlmToolCall call)
    {
        var signature = $"{call.Name.Name}\n{Canonical(call.Arguments)}";
        _run = string.Equals(signature, _last, StringComparison.Ordinal) ? _run + 1 : 1;
        _last = signature;
        return _run > Allowed;
    }

    /// <summary>
    /// Records what <paramref name="call"/> answered and says whether an identical call already gave
    /// that same answer this turn.
    /// </summary>
    public bool AnsweredBefore(LlmToolCall call, string output)
    {
        var signature = $"{call.Name.Name}\n{Canonical(call.Arguments)}";
        if (!_answers.TryGetValue(signature, out var seen))
            _answers[signature] = seen = new HashSet<string>(StringComparer.Ordinal);
        return !seen.Add(output);
    }

    public static string Refusal(Tool tool) =>
        $"Error: the '{tool.Name}' tool was already called with exactly these arguments {Allowed} times in a row, "
        + "so this call was not run. Use the results you already have, change the arguments, or answer without it.";

    /// <summary>The JSON text of <paramref name="value"/> with object properties in a fixed order.</summary>
    internal static string Canonical(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, value);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray())
                    Write(writer, element);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
