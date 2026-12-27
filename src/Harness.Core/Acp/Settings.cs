using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// The settings of one conversation as the protocol has them: the mode it works in, for an agent that has modes, whether it
/// thinks before it answers, its model, and what it may do there without asking.
/// </summary>
/// <param name="harness">The harness, as the person.</param>
/// <param name="conversationId">The conversation. One that is not there has the settings one begins with.</param>
/// <param name="thinking">What the client calls the thinking.</param>
internal sealed class Settings(IPersonHarness harness, string conversationId, string thinking)
{
    private const string Mode = "mode";
    private const string Think = "think";
    private const string Model = "model";
    private const string Allow = "allow:";

    private readonly Lock _gate = new();
    private bool _thinks;
    private ListOption? _mode;
    private ListOption? _model;
    private IReadOnlyList<ConversationRule> _rules = [];

    /// <summary>All of them, as they were read or told of last.</summary>
    public IReadOnlyList<ConfigOption> Options
    {
        get
        {
            lock (_gate)
                return
                [
                    .. _mode is null ? [] : new ConfigOption[] { _mode },
                    new SwitchOption(Think, thinking, _thinks, "thought_level"),
                    .. _model is null ? [] : new ConfigOption[] { _model },
                    .. _rules.Select(r => new SwitchOption(
                        Allow + r.Permission, r.Permission == ConversationRules.EveryAsk ? "Allow everything here" : $"Allow here: {r.Title}", r.Allowed, "_allow", r.Title)),
                ];
        }
    }

    public async Task<IReadOnlyList<ConfigOption>> ReadAsync(CancellationToken cancellationToken)
    {
        var (settings, rules) = (await harness.SettingsAsync(conversationId, cancellationToken), await harness.RulesAsync(conversationId, cancellationToken));
        lock (_gate)
        {
            // The model is chosen from a list that holds the one the harness runs.
            var model = settings.Model;
            (_thinks, _model, _rules) = (settings.Think, new(Model, "Model", model.Id, [new ListValue(model.Id, model.Name)], "model"), rules);
            _mode = ModeOf(settings);
        }

        return Options;
    }

    /// <summary>Changes one of them. They have been read before.</summary>
    /// <returns>All of them as they stand after, or null when there is no such setting, or it does not take the value.</returns>
    public async Task<IReadOnlyList<ConfigOption>?> SetAsync(SetConfigParams set, CancellationToken cancellationToken)
    {
        if (set is { ConfigId: Mode, Value.Choice: { } mode } && _mode?.Options.Any(o => o.Value == mode) == true)
        {
            var settings = await harness.ModeAsync(conversationId, mode, cancellationToken);
            lock (_gate)
                _mode = ModeOf(settings);
        }
        else if (set is { ConfigId: Think, Value.On: { } think })
        {
            var thinks = await harness.ThinkAsync(conversationId, think, cancellationToken);
            lock (_gate)
                _thinks = thinks;
        }
        else if (set is { ConfigId: { } configId, Value.On: { } allowed } && _rules.FirstOrDefault(r => Allow + r.Permission == configId) is { } rule)
        {
            var rules = await harness.AllowAsync(conversationId, rule.Permission, allowed, cancellationToken);
            lock (_gate)
                _rules = rules;
        }
        // The model in use is the one there is: choosing it changes nothing.
        else if (set.ConfigId != Model || set.Value?.Choice is not { } model || model != _model?.CurrentValue)
            return null;

        return Options;
    }

    /// <summary>Takes a change that was made somewhere, here or on another surface.</summary>
    /// <returns>Whether it changed anything of what stood.</returns>
    public bool Take(PersonEvent changed)
    {
        lock (_gate)
            switch (changed)
            {
                case SwitchesChanged switched when switched.Think != _thinks || Moves(switched.Mode):
                    _thinks = switched.Think;
                    _mode = Moves(switched.Mode) ? _mode! with { CurrentValue = switched.Mode! } : _mode;
                    return true;
                case RulesChanged ruled when !ruled.Rules.Select(r => r.Allowed).SequenceEqual(_rules.Select(r => r.Allowed)):
                    _rules = ruled.Rules;
                    return true;
                default:
                    return false;
            }
    }

    private static ListOption? ModeOf(ConversationSettings settings) =>
        settings.Mode is { } mode ? new(Mode, "Mode", mode, [.. settings.Modes.Select(m => new ListValue(m.Id, m.Name))], "mode") : null;

    private bool Moves(string? mode) => mode is not null && _mode is not null && mode != _mode.CurrentValue;

    /// <summary>A change that names no setting there is, or a value the setting does not take.</summary>
    public static RpcException Refused(SetConfigParams set) => RpcException.InvalidParams(
        set is { ConfigId: Model, Value.Choice: { } choice } ? $"There is no model {choice}." : $"There is no setting {set.ConfigId} that takes this value.");
}
