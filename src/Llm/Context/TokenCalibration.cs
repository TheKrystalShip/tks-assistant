using System.Collections.Concurrent;
using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Context;

/// <summary>
/// Estimates the tokens of a request without asking the backend: the request's characters divided by a
/// ratio learned per prompt family. Every request the backend answers reports its prompt size, and
/// that measurement moves the family's ratio, so the estimate tracks the tokenizer and the mix of
/// prose, JSON and identifiers a family actually sends.
/// </summary>
public sealed class TokenCalibration
{
    // What the chat template adds around a message that its content does not carry: role markers and
    // separators.
    private const int PerMessageChars = 12;

    // A prompt smaller than this says little about the ratio: the template's fixed tokens dominate it.
    private const int MinObservedTokens = 64;

    private readonly ContextOptions _options;
    private readonly ConcurrentDictionary<string, double> _ratios = new(StringComparer.Ordinal);

    public TokenCalibration(IOptions<ContextOptions> options) => _options = options.Value;

    /// <summary>The characters per token now assumed for <paramref name="family"/>.</summary>
    public double CharsPerToken(string? family) =>
        _ratios.TryGetValue(Key(family), out var ratio) ? ratio : _options.CharsPerToken;

    /// <summary>The estimated tokens of a request.</summary>
    public int Estimate(
        string? family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools) =>
        Tokens(family, Characters(messages, tools));

    /// <summary>The estimated tokens of <paramref name="characters"/> characters.</summary>
    public int Tokens(string? family, int characters) =>
        (int)Math.Ceiling(characters / CharsPerToken(family));

    /// <summary>
    /// Records that a request of <paramref name="characters"/> characters was counted as
    /// <paramref name="promptTokens"/> tokens by the backend.
    /// </summary>
    public void Observe(string? family, int characters, int promptTokens)
    {
        if (promptTokens < MinObservedTokens || characters <= 0)
            return;

        var sample = Math.Clamp(
            characters / (double)promptTokens, _options.MinCharsPerToken, _options.MaxCharsPerToken);
        var weight = Math.Clamp(_options.CalibrationWeight, 0.0, 1.0);
        _ratios.AddOrUpdate(
            Key(family),
            sample,
            (_, current) => (current * (1 - weight)) + (sample * weight));
    }

    /// <summary>The characters a request puts in front of the model.</summary>
    public static int Characters(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools)
    {
        var total = 0;
        foreach (var message in messages)
            total += Characters(message);

        if (tools is not null)
        {
            foreach (var tool in tools)
                total += Characters(tool);
        }

        return total;
    }

    /// <summary>The characters one tool definition puts in front of the model.</summary>
    public static int Characters(LlmToolDefinition tool)
    {
        var total = tool.Name.Length + tool.Description.Length;
        if (tool.ParametersSchema.ValueKind != JsonValueKind.Undefined)
            total += tool.ParametersSchema.GetRawText().Length;
        return total;
    }

    /// <summary>The characters the message's template adds around its content.</summary>
    public static int Overhead => PerMessageChars;

    /// <summary>
    /// How many images a request carries. They are counted apart from its characters: an image costs what
    /// the backend says one does (<see cref="ILlmImageInput"/>), whatever its bytes.
    /// </summary>
    public static int Images(IReadOnlyList<LlmMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
            total += message.Images?.Count ?? 0;
        return total;
    }

    /// <summary>The characters one message puts in front of the model.</summary>
    public static int Characters(LlmMessage message)
    {
        var total = PerMessageChars + message.Content.Length;
        if (message.ToolCalls is { } calls)
        {
            foreach (var call in calls)
                total += Characters(call);
        }

        return total;
    }

    /// <summary>The characters one tool call puts in front of the model.</summary>
    public static int Characters(LlmToolCall call)
    {
        var total = call.Name.Name.Length + (call.Id?.Length ?? 0);
        if (call.Arguments.ValueKind != JsonValueKind.Undefined)
            total += call.Arguments.GetRawText().Length;
        return total;
    }

    private static string Key(string? family) =>
        string.IsNullOrWhiteSpace(family) ? IBackendScheduler.DefaultFamily : family;
}
