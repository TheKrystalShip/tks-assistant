using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>Flat tool arguments, the way the harness sends them.</summary>
public static class ToolArguments
{
    /// <summary>The arguments of a call from names and values: strings, numbers, booleans, null or a <see cref="JsonElement"/>.</summary>
    public static Dictionary<string, JsonElement> Of(params (string Name, object? Value)[] arguments)
    {
        var flat = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            JsonNode? node = value switch
            {
                JsonElement element => JsonNode.Parse(element.GetRawText()),
                string text => JsonValue.Create(text),
                bool flag => JsonValue.Create(flag),
                int number => JsonValue.Create(number),
                long number => JsonValue.Create(number),
                double number => JsonValue.Create(number),
                null => null,
                _ => throw new ArgumentException($"A tool argument is a string, a number, a boolean, null or a JsonElement, not {value.GetType().Name}."),
            };
            using var document = JsonDocument.Parse(node?.ToJsonString() ?? "null");
            flat[name] = document.RootElement.Clone();
        }

        return flat;
    }
}

/// <summary>A read call and what its result must show.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Arguments">The call's arguments.</param>
/// <param name="Verify">Asserts what the result holds.</param>
public sealed record ReadCase(string Tool, Dictionary<string, JsonElement> Arguments, Action<CallToolResult> Verify);

/// <summary>A call that asks the person before it changes anything.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Arguments">The call's arguments.</param>
/// <param name="Ran">Whether the call's change happened, read from the running server's services.</param>
/// <param name="ChangeWorld">
/// Changes what the ask shows (a setting or file the tool reads) through the running server's services, as the world
/// may between the ask and the answer.
/// </param>
public sealed record AskCase(
    string Tool, Dictionary<string, JsonElement> Arguments, Func<IServiceProvider, bool> Ran, Action<IServiceProvider> ChangeWorld);

/// <summary>A call that questions the person.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Arguments">The call's arguments.</param>
/// <param name="Answer">What an accepted answer holds, by the question's property keys.</param>
/// <param name="VerifyAnswered">Asserts what the result holds once the question is answered.</param>
public sealed record QuestionCase(
    string Tool, Dictionary<string, JsonElement> Arguments, Dictionary<string, JsonElement> Answer, Action<CallToolResult> VerifyAnswered);

/// <summary>A reversible call.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Arguments">The call's arguments.</param>
/// <param name="Changed">Whether the call's change is in place, read from the running server's services.</param>
public sealed record ChangeCase(string Tool, Dictionary<string, JsonElement> Arguments, Func<IServiceProvider, bool> Changed);

/// <summary>A call whose work goes on after it, which the harness follows with the work's own read.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Arguments">Arguments of a call that begins work of two parts or more, or of its first part when <paramref name="More"/> adds one.</param>
/// <param name="EndPart">Makes one part of the work end well while another goes on, through the running server's services.</param>
/// <param name="Finish">Makes all that is left of the work end.</param>
/// <param name="Stop">Stops the work as the person does on the product's own surface.</param>
/// <param name="More">Arguments of a second call that adds to the same work; null when the first call begins every part.</param>
public sealed record WorkCase(
    string Tool, Dictionary<string, JsonElement> Arguments, Action<IServiceProvider> EndPart, Action<IServiceProvider> Finish,
    Action<IServiceProvider> Stop, Dictionary<string, JsonElement>? More = null);

/// <summary>An event type a server offers, and the means to make it happen.</summary>
/// <param name="Name">The event type's name.</param>
/// <param name="Arguments">Subscription arguments that match what <paramref name="Publish"/> makes happen.</param>
/// <param name="Publish">Makes one occurrence that matches <paramref name="Arguments"/> happen, through the running server's services.</param>
/// <param name="Delivery">The delivery modes the event type offers, which the cases that poll and stream run for.</param>
/// <param name="OutsiderActions">
/// The actions of a person who may not subscribe with <paramref name="Arguments"/>; null when every person may.
/// </param>
public sealed record EventCase(
    string Name, Dictionary<string, JsonElement> Arguments, Action<IServiceProvider> Publish,
    EventDelivery Delivery = EventDelivery.Poll | EventDelivery.Push, IReadOnlyList<string>? OutsiderActions = null);
