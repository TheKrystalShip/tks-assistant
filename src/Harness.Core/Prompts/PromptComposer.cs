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
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Prompts;

/// <summary>What the model is given before the conversation: the system prompt and the tools on offer.</summary>
/// <param name="SystemPrompt">The base prompt, the plugin's appendix and the skills catalog.</param>
/// <param name="Tools">The base tools and then the profile's non-deferred tools.</param>
/// <param name="BasePromptFile">The file the base prompt was read from.</param>
/// <param name="Parts">How many characters of <paramref name="SystemPrompt"/> each of its parts takes.</param>
/// <param name="BaseToolCount">How many of <paramref name="Tools"/> come first as the harness's own.</param>
public sealed record ComposedPrompt(
    string SystemPrompt, IReadOnlyList<LlmToolDefinition> Tools, string BasePromptFile, PromptParts Parts, int BaseToolCount);

/// <summary>
/// The characters of a system prompt by part, each part with the blank line that opens it, so the three add up to the
/// prompt's length.
/// </summary>
/// <param name="Base">The base prompt and the steering note.</param>
/// <param name="Product">The plugin's appendix with its wrapper.</param>
/// <param name="Skills">The skills catalog.</param>
public sealed record PromptParts(int Base, int Product, int Skills);

/// <summary>
/// Builds the prompt prefix of a profile. The prefix is the same bytes every turn for the same profile
/// and model, because a backend reuses its cache of a prompt only up to the first byte that differs.
/// </summary>
/// <remarks>
/// <para>
/// The system prompt is the model profile's base prompt, then the plugin's appendix wrapped in
/// <c>&lt;plugin name="..."&gt;</c>, then the skills catalog, separated by blank lines. Nothing that varies
/// by turn is in it: the clock, a voice style and a plugin's live blocks travel on the user message
/// (<see cref="TurnReminder"/>).
/// </para>
/// <para>
/// The tools are the base tools and then the profile's tools in the order the profile lists them,
/// leaving out the ones it declares deferred.
/// </para>
/// </remarks>
public sealed class PromptComposer
{
    private readonly HarnessOptions _options;
    private readonly ModelProfileSource _model;
    private readonly PromptDirectory _prompts;
    private readonly BaseToolCatalog _baseTools;

    public PromptComposer(
        IOptions<HarnessOptions> options,
        ModelProfileSource model,
        BaseToolCatalog baseTools,
        ILogger<PromptComposer> logger)
    {
        _options = options.Value;
        _model = model;
        _baseTools = baseTools;
        _prompts = new PromptDirectory(
            string.IsNullOrWhiteSpace(_options.PromptsDirectory)
                ? Path.Combine(AppContext.BaseDirectory, "prompts")
                : _options.PromptsDirectory,
            logger);
    }

    /// <summary>The prefix of <paramref name="profile"/> for the model profile's base prompt.</summary>
    /// <exception cref="AssistantTextUnavailableException">The base prompt file is missing or blank.</exception>
    public ComposedPrompt Compose(PluginProfile profile)
    {
        var file = _model.Profile.BasePrompt;
        // Hermes's steering note stands with the base prompt's guidance: every profile has tools, so every turn can be steered.
        var prompt = new StringBuilder(_prompts.Require(file)).Append("\n\n").Append(SteerMarker.Note);

        var baseLength = prompt.Length;
        var appendix = profile.PromptAppendix.Trim();
        if (appendix.Length > 0)
            prompt.Append("\n\n<plugin name=\"").Append(profile.Id).Append("\">\n").Append(appendix).Append("\n</plugin>");

        var productLength = prompt.Length - baseLength;
        var skills = SkillCatalog.Render(profile.Skills);
        if (skills.Length > 0)
            prompt.Append("\n\n").Append(skills);

        var skillsLength = prompt.Length - baseLength - productLength;
        var tools = new List<LlmToolDefinition>(_baseTools.For(profile));
        var baseToolCount = tools.Count;
        foreach (var tool in profile.Tools.Where(t => !t.Deferred))
            tools.Add(new LlmToolDefinition(new Tool(tool.Name), tool.Description, tool.Parameters)
            {
                ResultLimit = tool.ResultLimit,
                Title = tool.Title,
                Kind = tool.Class,
                Repeatable = tool.Repeatable,
                FailureTolerant = tool.FailureTolerant,
            });

        return new ComposedPrompt(prompt.ToString(), tools, file, new PromptParts(baseLength, productLength, skillsLength), baseToolCount);
    }
}
