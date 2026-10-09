using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>
/// Has the backend compute a profile's prompt prefix as soon as the profile is registered, so the
/// profile's first turn finds it cached.
/// </summary>
/// <remarks>
/// The warm-up runs behind the registration, not inside it: it queues behind whatever its slot is
/// generating, and a plugin's registration should not wait on that. A warm-up that fails is logged and
/// costs the first turn a cold read of the prompt; the scheduler sends it again after a backend restart.
/// </remarks>
public sealed class ProfileWarmer(
    IBackendScheduler scheduler, IHostApplicationLifetime lifetime, ILogger<ProfileWarmer> logger)
{
    public void Warm(RegisteredProfile profile)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await scheduler.WarmAsync(
                    profile.Family, profile.Prompt.SystemPrompt, profile.Prompt.Tools,
                    cancellationToken: lifetime.ApplicationStopping);
                if (result.IsFailure)
                    logger.LogWarning(
                        "Warming the prompt of {Plugin} ({Hash}) failed: {Error}",
                        profile.Plugin, profile.Hash, result.Error);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Warming the prompt of {Plugin} ({Hash}) failed", profile.Plugin, profile.Hash);
            }
        });
    }
}
