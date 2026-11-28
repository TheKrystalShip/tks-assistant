using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Prompts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Prompts;

/// <summary>What the model is given before the conversation: the system prompt and the tools on offer.</summary>
/// <param name="SystemPrompt">The base prompt, the plugin's appendix and the skills catalog.</param>
/// <param name="Tools">The base tools and then the profile's non-deferred tools.</param>
/// <param name="BasePromptFile">The file the base prompt was read from.</param>
public sealed record ComposedPrompt(
    string SystemPrompt, IReadOnlyList<LlmToolDefinition> Tools, string BasePromptFile);

/// <summary>
/// Builds the prompt prefix of a profile. The prefix is the same bytes every turn for the same profile
/// and model, because a backend reuses its cache of a prompt only up to the first byte that differs.
/// </summary>
/// <remarks>
/// <para>
/// The system prompt is the base prompt for the model family, then the plugin's appendix wrapped in
/// <c>&lt;plugin name="..."&gt;</c>, then the skills catalog, separated by blank lines. The base prompt
/// is chosen by matching the backend's model id against the configured table, with a default for a
/// model that matches nothing. Nothing that varies by turn is in it: the clock, a voice style and a
/// plugin's live blocks travel on the user message (<see cref="TurnReminder"/>).
/// </para>
/// <para>
/// The tools are the base tools and then the profile's tools in the order the profile lists them,
/// leaving out the ones it declares deferred.
/// </para>
/// </remarks>
public sealed class PromptComposer
{
    // The first rule whose match the model's name contains decides. Gemma 4 E2B, the model a phone runs, has
    // a prompt of its own: the rules of base.gemma.md cost it suite cases its own short prompt passes.
    private static readonly IReadOnlyList<BasePromptRule> BuiltInTable =
    [
        new BasePromptRule { Match = "e2b", File = "base.gemma-e2b.md" },
        new BasePromptRule { Match = "gemma", File = "base.gemma.md" },
    ];

    private readonly HarnessOptions _options;
    private readonly string _modelId;
    private readonly PromptDirectory _prompts;
    private readonly BaseToolCatalog _baseTools;

    public PromptComposer(
        IOptions<HarnessOptions> options,
        IOptions<LlmBackendOptions> backend,
        BaseToolCatalog baseTools,
        ILogger<PromptComposer> logger)
    {
        _options = options.Value;
        _modelId = backend.Value.Model;
        _baseTools = baseTools;
        _prompts = new PromptDirectory(
            string.IsNullOrWhiteSpace(_options.PromptsDirectory)
                ? Path.Combine(AppContext.BaseDirectory, "prompts")
                : _options.PromptsDirectory,
            logger);
    }

    /// <summary>The file the base prompt of <paramref name="modelId"/> is read from.</summary>
    public string BasePromptFileFor(string modelId)
    {
        var table = _options.BasePrompts.Count > 0 ? _options.BasePrompts : BuiltInTable;
        foreach (var rule in table)
            if (!string.IsNullOrEmpty(rule.Match)
                && modelId.Contains(rule.Match, StringComparison.OrdinalIgnoreCase))
                return rule.File;

        return _options.DefaultBasePrompt;
    }

    /// <summary>The prefix of <paramref name="profile"/> for the backend's model.</summary>
    /// <exception cref="AssistantTextUnavailableException">The base prompt file is missing or blank.</exception>
    public ComposedPrompt Compose(PluginProfile profile) => Compose(profile, _modelId);

    /// <summary>The prefix of <paramref name="profile"/> for <paramref name="modelId"/>.</summary>
    /// <exception cref="AssistantTextUnavailableException">The base prompt file is missing or blank.</exception>
    public ComposedPrompt Compose(PluginProfile profile, string modelId)
    {
        var file = BasePromptFileFor(modelId);
        // Hermes's steering note stands with the base prompt's guidance: every profile has tools, so every turn can be steered.
        var prompt = new StringBuilder(_prompts.Require(file)).Append("\n\n").Append(SteerMarker.Note);

        var appendix = profile.PromptAppendix.Trim();
        if (appendix.Length > 0)
            prompt.Append("\n\n<plugin name=\"").Append(profile.Id).Append("\">\n").Append(appendix).Append("\n</plugin>");

        var skills = SkillCatalog.Render(profile.Skills);
        if (skills.Length > 0)
            prompt.Append("\n\n").Append(skills);

        var tools = new List<LlmToolDefinition>(_baseTools.For(profile));
        foreach (var tool in profile.Tools.Where(t => !t.Deferred))
            tools.Add(new LlmToolDefinition(new Tool(tool.Name), tool.Description, tool.Parameters)
            {
                ResultLimit = tool.ResultLimit,
                Title = tool.Title,
                Kind = tool.Class,
                Repeatable = tool.Repeatable,
                FailureTolerant = tool.FailureTolerant,
            });

        return new ComposedPrompt(prompt.ToString(), tools, file);
    }
}
