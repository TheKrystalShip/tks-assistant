using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>The profile a plugin composes, for a suite that must know which tools are on demand and which skill brings which.</summary>
public static class SuiteProfile
{
    /// <summary>
    /// The profile of the plugin <paramref name="build"/> builds. The host is built and never started, so
    /// nothing is registered anywhere and nothing is written; it is given the arguments
    /// <c>--Assistant:PluginKey=suite</c> so it builds without a key of its own.
    /// </summary>
    /// <param name="build">The plugin's <c>Build(args)</c>.</param>
    public static PluginProfile Compose(Func<string[], WebApplication> build)
    {
        using var app = build(["--Assistant:PluginKey=suite"]);
        return app.Services.GetRequiredService<PluginRegistration>().Profile;
    }
}
