using System.Collections.Concurrent;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Prompts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Prompts;

/// <summary>What the model is given before the conversation: the system prompt and the tools on offer.</summary>
/// <param name="SystemPrompt">The base prompt, the plugin's appendix and the skills catalog, the harness's skills among them.</param>
/// <param name="Tools">The base tools and then the profile's tools, the deferred ones left out when they are bridged.</param>
/// <param name="BasePromptFile">The file the base prompt was read from.</param>
/// <param name="Parts">How many characters of <paramref name="SystemPrompt"/> each of its parts takes.</param>
/// <param name="BaseToolCount">How many of <paramref name="Tools"/> come first as the harness's own.</param>
/// <param name="Bridged">
/// The deferred tools when <paramref name="Tools"/> leaves them out, the harness's own and then the
/// profile's, reached through <c>tool_call</c> (<see cref="ToolBridge"/>); empty when they are declared.
/// </param>
public sealed record ComposedPrompt(
    string SystemPrompt, IReadOnlyList<LlmToolDefinition> Tools, string BasePromptFile, PromptParts Parts, int BaseToolCount,
    IReadOnlyList<LlmToolDefinition> Bridged);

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
/// The system prompt is the model profile's base prompt, or the prompt of helpers for one (<see cref="ForHelper"/>), then the environment of an agent with a shell, then the plugin's appendix wrapped in
/// <c>&lt;plugin name="..."&gt;</c>, then the skills catalog of the profile's skills and the harness's, separated by
/// blank lines. Nothing that varies
/// by turn is in it: the clock, a voice style and a plugin's live blocks travel on the user message
/// (<see cref="TurnReminder"/>).
/// </para>
/// <para>
/// The tools are the base tools and then the profile's tools in the order the profile lists them. The deferred ones,
/// the profile's and the harness's own a skill lists (<see cref="DeferredBaseTools"/>), are among them while
/// their declarations fit <see cref="ToolOptions.DeclareDeferredShare"/> of the model's window;
/// past it they are left out, the base tools carry <c>tool_call</c>, and the deferred tools are reached through it
/// (<see cref="ComposedPrompt.Bridged"/>). Which of the two a profile gets is decided from its declarations and the
/// window alone, so it holds for every request on a window, and <see cref="ProfilePrompt"/> composes again when the
/// window changes.
/// </para>
/// </remarks>
public sealed class PromptComposer
{
    private readonly HarnessOptions _options;
    private readonly ModelProfileSource _model;
    private readonly PromptDirectory _prompts;
    private readonly BaseToolCatalog _baseTools;
    private readonly ILlmContextWindow _window;
    private readonly double _share;
    private readonly double _charsPerToken;
    private readonly ILogger<PromptComposer> _logger;

    public PromptComposer(
        IOptions<HarnessOptions> options,
        ModelProfileSource model,
        BaseToolCatalog baseTools,
        ILlmContextWindow window,
        IOptions<ToolOptions> tools,
        IOptions<ContextOptions> context,
        ILogger<PromptComposer> logger)
    {
        _options = options.Value;
        _logger = logger;
        _model = model;
        _baseTools = baseTools;
        _window = window;
        _share = tools.Value.DeclareDeferredShare;
        _charsPerToken = context.Value.CharsPerToken;
        _prompts = new PromptDirectory(
            string.IsNullOrWhiteSpace(_options.PromptsDirectory)
                ? Path.Combine(AppContext.BaseDirectory, "prompts")
                : _options.PromptsDirectory,
            logger);
    }

    /// <summary>The prefix of <paramref name="profile"/>, composed for each window it is asked for.</summary>
    public ProfilePrompt For(PluginProfile profile) => new(this, profile, DeferredTokens(profile), _window);

    /// <summary>
    /// The prefix of a helper's <paramref name="profile"/>: on the prompt of helpers in place of the model's base prompt, whose rules speak
    /// of a person to answer and ask, of the memory and of skills, none of which a helper has.
    /// </summary>
    public ProfilePrompt ForHelper(PluginProfile profile) => new(this, profile, DeferredTokens(profile), _window, HelperPrompt);

    /// <summary>The file with the prompt of helpers.</summary>
    public const string HelperPrompt = "helper.md";

    /// <summary>The prefix of <paramref name="profile"/> on the window the model has now.</summary>
    /// <exception cref="AssistantTextUnavailableException">The base prompt file is missing or blank.</exception>
    public ComposedPrompt Compose(PluginProfile profile) =>
        Compose(profile, DeclaresDeferred(DeferredTokens(profile), _window.Current));

    /// <summary>
    /// The tokens the declarations of <paramref name="profile"/>'s deferred tools take, estimated from their characters
    /// at the configured ratio, so the estimate never moves with calibration.
    /// </summary>
    public int DeferredTokens(PluginProfile profile) =>
        (int)Math.Ceiling(DeferredDefinitions(profile).Sum(TokenCalibration.Characters) / _charsPerToken);

    // The declarations of every deferred tool: the harness's, then the profile's own.
    private static IEnumerable<LlmToolDefinition> DeferredDefinitions(PluginProfile profile) =>
        DeferredBaseTools.For(profile).Concat(profile.Tools.Where(t => t.Deferred).Select(DefinitionOf));

    /// <summary>Whether deferred tools taking <paramref name="tokens"/> are declared on a window of <paramref name="window"/>.</summary>
    public bool DeclaresDeferred(int tokens, int window) => tokens <= _share * window;

    /// <summary>
    /// The prefix of <paramref name="profile"/> for the model profile's base prompt, with its deferred tools declared or,
    /// when <paramref name="declareDeferred"/> is false, left out and bridged.
    /// </summary>
    /// <exception cref="AssistantTextUnavailableException">The base prompt file is missing or blank.</exception>
    public ComposedPrompt Compose(PluginProfile profile, bool declareDeferred) => Compose(profile, declareDeferred, BasePrompt);

    /// <summary>The base prompt of the model in use.</summary>
    internal string BasePrompt => _model.Profile.BasePrompt;

    internal ComposedPrompt Compose(PluginProfile profile, bool declareDeferred, string file)
    {
        // Hermes's steering note stands with the base prompt's guidance: every profile has tools, so every turn can be steered.
        // The base prompt's wording about the memory stands for an agent with memory and is dropped for one without.
        var memory = profile.Memory != false;
        var basePrompt = MemoryMarks.Apply(_prompts.Require(file), memory, out var spans);
        if (!memory && spans == 0 && file != HelperPrompt)
            _logger.LogWarning("The base prompt {File} marks no wording about the memory, so {Agent} without memory reads all of it", file, profile.Id);
        var prompt = new StringBuilder(basePrompt).Append("\n\n").Append(SteerMarker.Note);
        // An agent with a shell is told where its commands run, as the open harnesses tell theirs.
        if (_baseTools.For(profile).Any(t => t.Name == BaseTools.Shell))
            prompt.Append("\n\n").Append(Shell.ShellTool.EnvironmentBlock(_options.Shell));

        var baseLength = prompt.Length;
        var appendix = profile.PromptAppendix.Trim();
        if (appendix.Length > 0)
            prompt.Append("\n\n<plugin name=\"").Append(profile.Id).Append("\">\n").Append(appendix).Append("\n</plugin>");

        var productLength = prompt.Length - baseLength;
        var skills = SkillCatalog.Render(profile.Skills);
        if (skills.Length > 0)
            prompt.Append("\n\n").Append(skills);

        var skillsLength = prompt.Length - baseLength - productLength;
        var bridges = !declareDeferred && DeferredDefinitions(profile).Any();
        var tools = new List<LlmToolDefinition>(_baseTools.For(profile, bridges));
        var baseToolCount = tools.Count;
        var bridged = new List<LlmToolDefinition>(bridges ? DeferredBaseTools.For(profile) : []);
        foreach (var tool in profile.Tools)
            (bridges && tool.Deferred ? bridged : tools).Add(DefinitionOf(tool));

        return new ComposedPrompt(
            prompt.ToString(), tools, file, new PromptParts(baseLength, productLength, skillsLength), baseToolCount, bridged);
    }

    /// <summary>A profile's tool as the model reads it.</summary>
    public static LlmToolDefinition DefinitionOf(ProfileTool tool) =>
        new(new Tool(tool.Name), tool.Description, tool.Parameters)
        {
            ResultLimit = tool.ResultLimit,
            Title = tool.Title,
            Kind = tool.Class,
            Repeatable = tool.Repeatable,
            FailureTolerant = tool.FailureTolerant,
        };
}

/// <summary>
/// The prompt prefix of one registered profile. Its deferred tools are declared or bridged by the window
/// (<see cref="PromptComposer"/>), so a window that moves them across the share composes the prefix again, and so does another
/// model in use whose base prompt is another; on one window and one base prompt it is the same composition every time.
/// </summary>
public sealed class ProfilePrompt
{
    private readonly PromptComposer _composer;
    private readonly int _deferredTokens;
    private readonly ILlmContextWindow _window;
    private readonly PluginProfile _profile;
    private readonly ConcurrentDictionary<(string BasePrompt, bool Declared), Lazy<ComposedPrompt>> _composed = new();

    private readonly string? _file;

    internal ProfilePrompt(PromptComposer composer, PluginProfile profile, int deferredTokens, ILlmContextWindow window, string? file = null)
    {
        _file = file;
        _composer = composer;
        _deferredTokens = deferredTokens;
        _window = window;
        _profile = profile;
    }

    /// <summary>The prefix on the window last known.</summary>
    public ComposedPrompt Current => On(_window.Current);

    /// <summary>The prefix on the window the model has now, asked of the backend when it is due.</summary>
    public async Task<ComposedPrompt> CurrentAsync(CancellationToken cancellationToken) =>
        On(await _window.GetAsync(cancellationToken));

    /// <summary>The prefix on a window of <paramref name="window"/> tokens.</summary>
    public ComposedPrompt On(int window) =>
        _composed.GetOrAdd(
            (_file ?? _composer.BasePrompt, _composer.DeclaresDeferred(_deferredTokens, window)),
            key => new Lazy<ComposedPrompt>(() => _composer.Compose(_profile, key.Declared, key.BasePrompt))).Value;
}
