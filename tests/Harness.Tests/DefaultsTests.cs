using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Harness.Models;
using TheKrystalShip.Harness.Speech;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What a harness configured with nothing of a host's does: it keeps its state in the profile of the account it runs as, and
/// runs with no speech daemon and no card broker until their sockets are named.
/// </summary>
public class DefaultsTests
{
    [Fact]
    public async Task The_state_is_kept_in_the_account_s_own_state_directory_unless_a_file_is_named()
    {
        await using var unnamed = HarnessHost.Build([]);
        await using var named = HarnessHost.Build(["--Conversation:DatabasePath=/srv/assistant/state.db"]);

        unnamed.Configuration["Conversation:DatabasePath"].Should().Be(Path.Combine(HarnessHost.UserStateDirectory(), "assistant.db"));
        named.Configuration["Conversation:DatabasePath"].Should().Be("/srv/assistant/state.db");
    }

    [Fact]
    public void The_state_directory_is_under_the_account_s_profile()
    {
        var profile = Environment.GetFolderPath(OperatingSystem.IsWindows()
            ? Environment.SpecialFolder.LocalApplicationData
            : Environment.SpecialFolder.UserProfile);
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } xdg && !OperatingSystem.IsWindows() ? xdg : profile;

        HarnessHost.UserStateDirectory().Should().StartWith(state).And.EndWith("tks-assistant");
    }

    [Fact]
    public async Task With_no_sockets_named_there_is_no_speech_daemon_and_no_card_broker()
    {
        await using var app = HarnessHost.Build([]);

        app.Services.GetRequiredService<ISpeechBackend>().Should().BeOfType<NoSpeechBackend>();
        app.Services.GetRequiredService<ICardShare>().Should().BeOfType<NoCardShare>();
    }
}
