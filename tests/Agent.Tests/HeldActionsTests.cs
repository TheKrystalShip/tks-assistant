using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Confirmations;

namespace TheKrystalShip.Agent.Tests;

/// <summary>An action waiting on a person is redeemed once, in time, by whoever it belongs to.</summary>
public sealed class HeldActionsTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private DateTimeOffset InTenMinutes => _clock.GetUtcNow().AddMinutes(10);

    [Fact]
    public void A_handle_is_32_hex_characters_and_never_repeats()
    {
        var handles = Enumerable.Range(0, 1000).Select(_ => ConfirmationHandle.New()).ToList();

        handles.Should().AllSatisfy(h => h.Should().MatchRegex("^[0-9a-f]{32}$"));
        handles.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void An_action_is_redeemed_once()
    {
        var held = new HeldActions<string>(_clock);
        var handle = held.Hold("download Heat", InTenMinutes);

        held.TryTake(handle, "anyone", out var action).Should().BeTrue();
        action.Should().Be("download Heat");
        held.TryTake(handle, "anyone", out _).Should().BeFalse();
    }

    [Fact]
    public void An_action_nobody_answered_in_time_cannot_be_redeemed()
    {
        var held = new HeldActions<string>(_clock);
        var handle = held.Hold("download Heat", InTenMinutes);

        _clock.Advance(TimeSpan.FromMinutes(11));

        held.TryPeek(handle, out _).Should().BeFalse();
        held.TryTake(handle, null, out _).Should().BeFalse();
    }

    [Fact]
    public void Somebody_else_presenting_an_owned_handle_leaves_it_standing_for_its_owner()
    {
        var held = new HeldActions<string>(_clock);
        var handle = held.Hold("restart Ketchup", InTenMinutes, owner: "haru");

        held.TryTake(handle, "mika", out _).Should().BeFalse();
        held.TryTake(handle, null, out _).Should().BeFalse();
        held.TryTake(handle, "haru", out _).Should().BeTrue();
    }

    [Fact]
    public void Peeking_leaves_the_action_waiting()
    {
        var held = new HeldActions<string>(_clock);
        var handle = held.Hold("keep Heat", InTenMinutes);

        held.TryPeek(handle, out var peeked).Should().BeTrue();
        peeked.Should().Be("keep Heat");
        held.TryTake(handle, null, out _).Should().BeTrue();
    }

    [Fact]
    public void Unknown_and_absent_handles_redeem_nothing()
    {
        var held = new HeldActions<string>(_clock);

        held.TryTake(null, null, out _).Should().BeFalse();
        held.TryTake(ConfirmationHandle.New(), null, out _).Should().BeFalse();
    }

    [Fact]
    public void An_action_carrying_its_own_handle_is_held_under_it()
    {
        var held = new HeldActions<string>(_clock);
        var handle = ConfirmationHandle.New();

        held.Hold(handle, "fetch subtitles", InTenMinutes);

        held.TryTake(handle, null, out var action).Should().BeTrue();
        action.Should().Be("fetch subtitles");
    }
}
