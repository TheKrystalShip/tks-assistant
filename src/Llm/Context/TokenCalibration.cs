using System.Collections.Concurrent;
using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Context;

/// <summary>
/// Estimates the tokens of a request without asking the backend: the request's characters divided by a
/// ratio learned per prompt family. Every request the backend answers reports its prompt size, and
/// that measurement moves the family's ratio, so the estimate tracks the tokenizer and the mix of
/// prose, JSON and identifiers a family actually sends. A ratio is saved to the <see cref="ICalibrationStore"/>
/// once it has moved meaningfully and is read back on start, each for the model it was learned on, so a restart does not
/// return the estimate to its default.
/// </summary>
public sealed class TokenCalibration
{
    // What the chat template adds around a message that its content does not carry: role markers and
    // separators.
    private const int PerMessageChars = 12;

    // A prompt smaller than this says little about the ratio: the template's fixed tokens dominate it.
    private const int MinObservedTokens = 64;

    // A learned ratio is written again only after it has moved by this share of what was last saved.
    private const double SaveAfterShift = 0.01;

    private readonly ContextOptions _options;
    private readonly ICalibrationStore? _store;
    private readonly Func<string> _model;
    private readonly ConcurrentDictionary<(string Model, string Family), double> _ratios = new();
    private readonly ConcurrentDictionary<(string Model, string Family), double> _saved = new();

    /// <param name="options">The context budget's settings.</param>
    /// <param name="store">Where ratios persist; without one they live for the process only.</param>
    /// <param name="backend">The configured backend, whose model the saved ratios belong to.</param>
    /// <param name="models">The models there are and the one in use; without it, <paramref name="backend"/>'s alone.</param>
    public TokenCalibration(
        IOptions<ContextOptions> options, ICalibrationStore? store = null, IOptions<LlmBackendOptions>? backend = null,
        ModelProfileSource? models = null)
    {
        _options = options.Value;
        _store = store;
        var configured = backend?.Value.Model ?? string.Empty;
        _model = () => models?.Current.Id ?? configured;
        if (store is null)
            return;

        foreach (var model in models?.Models.Select(m => m.Id ?? configured) ?? [configured])
        {
            foreach (var (family, ratio) in store.Load(model))
            {
                var clamped = Math.Clamp(ratio, _options.MinCharsPerToken, _options.MaxCharsPerToken);
                _ratios[(model, family)] = clamped;
                _saved[(model, family)] = clamped;
            }
        }
    }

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
        var key = Key(family);
        var updated = _ratios.AddOrUpdate(
            key,
            sample,
            (_, current) => (current * (1 - weight)) + (sample * weight));

        if (_store is null)
            return;

        if (_saved.TryGetValue(key, out var saved) && Math.Abs(updated - saved) < saved * SaveAfterShift)
            return;

        _saved[key] = updated;
        _store.Save(key.Family, key.Model, updated);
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

    private (string Model, string Family) Key(string? family) =>
        (_model(), string.IsNullOrWhiteSpace(family) ? IBackendScheduler.DefaultFamily : family);
}
