using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A window that never changes.</summary>
internal sealed class FixedWindow(int tokens) : ILlmContextWindow
{
    public int Current => tokens;

    public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(tokens);
}

/// <summary>A backend's answer about images that never changes, for tests.</summary>
internal sealed class FixedImages(ImageInput input) : ILlmImageInput
{
    public ImageInput Input { get; set; } = input;

    public ImageInput Current => Input;

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Input);
}

/// <summary>The pre-flight budget pieces over a given scheduler and store, for tests of what sits above them.</summary>
internal sealed class TestContext
{
    public TestContext(IBackendScheduler scheduler, IConversationStore store, int window = 16_384, ContextOptions? options = null)
    {
        var context = Options.Create(options ?? new ContextOptions());
        Window = new FixedWindow(window);
        Images = new FixedImages(new ImageInput(true, 1800));
        Calibration = new TokenCalibration(context);
        Compactor = new ConversationCompactor(
            scheduler, store, Window, Calibration, context, NullLogger<ConversationCompactor>.Instance);
        Fitter = new ContextFitter(
            Window, Images, Calibration, store, Compactor, context, NullLogger<ContextFitter>.Instance);
    }

    public FixedWindow Window { get; }

    public FixedImages Images { get; }

    public TokenCalibration Calibration { get; }

    public ConversationCompactor Compactor { get; }

    public ContextFitter Fitter { get; }

    public LlmAgent Agent(
        IBackendScheduler scheduler, IToolDispatcher dispatcher, IConversationStore store,
        IOptions<LlmAgentOptions> options) =>
        new(scheduler, dispatcher, store, Fitter, Calibration, Images, options, Options.Create(new ConversationOptions()), NullLogger<LlmAgent>.Instance);

    /// <summary>An agent over a roomy window, for tests that are not about the budget.</summary>
    public static LlmAgent RoomyAgent(
        IBackendScheduler scheduler, IToolDispatcher dispatcher, IConversationStore store,
        IOptions<LlmAgentOptions> options) =>
        new TestContext(scheduler, store, window: 1_000_000).Agent(scheduler, dispatcher, store, options);
}
