using Discord.LibDave;
using Discord.LibDave.Binding;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// Sends libdave's own log messages through the host's logging instead of straight to its output.
/// </summary>
/// <remarks>
/// <para>
/// <b>Left alone, libdave writes to standard output and nothing filters it.</b> Its messages bypass
/// both Discord.Net's log and the host's, so they carry no category, no level and no way to be turned
/// down — and during a quiet stretch it reports every silent frame it skips, several a second. Measured
/// on a real session, seven lines in ten in the bot's journal were that one message.
/// </para>
/// <para>
/// <b>Routed, it takes levels one step below what libdave calls them.</b> libdave's "info" is per-frame
/// statistics and group bookkeeping: worth having when a voice connection is being diagnosed and noise
/// the rest of the time, so it arrives as debug and its verbose output as trace. Warnings and errors
/// arrive as themselves. Everything is under the <c>Discord.LibDave</c> category, so
/// <c>Logging:LogLevel:Discord.LibDave=Debug</c> brings the detail back without touching anything else.
/// </para>
/// <para>
/// <b>One sink for the whole process</b>, because libdave holds one. It is set when the host starts,
/// before any voice connection exists to log anything.
/// </para>
/// </remarks>
public sealed class DaveLogRouting(ILoggerFactory loggers) : IHostedService
{
    /// <summary>The category libdave's messages are logged under.</summary>
    public const string Category = "Discord.LibDave";

    /// <summary>
    /// Held for the life of the process. The native library keeps a pointer to the delegate behind it,
    /// and a delegate the collector has taken is a callback into freed memory.
    /// </summary>
    private static DaveLogSinkDelegate? _sink;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ILogger logger = loggers.CreateLogger(Category);

        _sink = (severity, file, line, message) =>
        {
            // This runs on libdave's threads, inside native code. Nothing may escape back into it.
            try
            {
                LogLevel level = LevelFor(severity);
                if (level != LogLevel.None && logger.IsEnabled(level))
                    logger.Log(level, "{Message} ({File}:{Line})", message, file, line);
            }
            catch
            {
            }
        };

        try
        {
            Dave.SetLogSink(_sink);
        }
        catch (DllNotFoundException)
        {
            // No libdave on this machine. Voice connections will say so themselves when one is tried;
            // there is nothing to route.
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>libdave's severity, one step quieter.</summary>
    public static LogLevel LevelFor(LoggingSeverity severity) => severity switch
    {
        LoggingSeverity.Verbose => LogLevel.Trace,
        LoggingSeverity.Info => LogLevel.Debug,
        LoggingSeverity.Warning => LogLevel.Warning,
        LoggingSeverity.Error => LogLevel.Error,
        _ => LogLevel.None,
    };
}
