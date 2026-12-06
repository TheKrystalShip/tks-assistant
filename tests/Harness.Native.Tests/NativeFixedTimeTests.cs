using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>A host that opens the harness with <c>Harness:FixedTime</c> gets every clock of the harness at that instant.</summary>
public sealed class NativeFixedTimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-fixed-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ServiceProvider Open(Dictionary<string, string>? settings)
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        return NativeCalls.Build(
            new NativeOpen
            {
                StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192, Settings = settings,
            },
            new NoEngine());
    }

    [Fact]
    public async Task The_fixed_time_is_what_every_clock_reads_and_what_a_turn_is_told()
    {
        using var services = Open(new Dictionary<string, string> { ["Harness:FixedTime"] = "2026-11-20T16:05:00+01:00" });
        var at = new DateTimeOffset(2026, 11, 20, 15, 5, 0, TimeSpan.Zero);

        var clock = services.GetRequiredService<TimeProvider>();
        clock.GetUtcNow().Should().Be(at);
        clock.GetUtcNow().Should().Be(at, "the time stands still");
        services.GetRequiredService<TurnManager>().Now.Should().Be(at);

        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        var reminder = await services.GetRequiredService<TurnReminder>()
            .ComposeAsync(new ReminderRequest("pocket", new TurnRequest(), madrid), CancellationToken.None);
        reminder.Text.Should().Contain("The current time is 2026-11-20 16:05 +01:00 (Friday).");
    }

    [Fact]
    public void Without_it_the_clocks_read_the_systems_time()
    {
        using var services = Open(null);

        services.GetRequiredService<TimeProvider>().Should().BeSameAs(TimeProvider.System);
    }

    // An engine no test here sends to: the clock is read without a model.
    private sealed class NoEngine : ILiteRtLmEngine
    {
        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken) => Task.CompletedTask;

        public IAsyncEnumerable<LiteRtLmChunk> SendAsync(LiteRtLmMessage message, int? maxTokens, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No model is asked here.");
    }
}
