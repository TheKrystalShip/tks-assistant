using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// Wires the voice pipeline into a host's container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything between a voice connection and a finished sentence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The graph registers itself because most of its shape is not the host's business.</b> Three
    /// of these registrations are factories rather than instances, and each one breaks a cycle the
    /// container would otherwise refuse at startup: the session owns the connection, so answering out
    /// loud goes back through it, while recognising is downstream of the session and answering is
    /// downstream of recognising. A host copying that wiring by hand is copying the reasons too, and
    /// the second copy is the one that drifts.
    /// </para>
    /// <para>
    /// <b>Four things are the host's to supply</b>, and none of them has a default here because each
    /// is a different answer per product: a <c>DiscordSocketClient</c>,
    /// <see cref="ISpeechToText"/>, <see cref="ISpeechEngine"/>, and the
    /// <see cref="IVoiceCommandHandler"/> that decides what a spoken request means. The last one is
    /// the whole point of the seam — one product answers with a language model and another with a
    /// lookup table, and neither is this library's business.
    /// </para>
    /// <para>
    /// <b>One more is the host's to offer</b>: an <see cref="IVoiceCommandCompleteness"/>, for a host
    /// that can tell a whole request the moment it is said and wants it acted on before the speaker
    /// stops talking. Registered or not, before or after this call.
    /// </para>
    /// <para>
    /// Nothing here reads configuration on its own: bind <see cref="DiscordVoiceOptions"/> however
    /// the host binds its settings and register it as <see cref="IOptions{T}"/>.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddDiscordVoice(this IServiceCollection services)
    {
        // libdave writes its own messages to standard output unless given somewhere else to put
        // them, and nothing downstream can filter what it writes there.
        services.AddHostedService<DaveLogRouting>();

        // What became of everything heard, as counts and never as content. The numbers are only worth
        // reading as one sequence — heard, recognised, addressed, answered — so both the recogniser
        // and the sink report into the same instance.
        services.AddSingleton<IVoiceTally, VoiceTally>();

        // Who the bot is waiting to hear back from. Its own singleton because the sink reads it and
        // the handler writes it, and wiring those two to each other directly is the circle.
        services.AddSingleton<VoiceAttention>();

        // Whether the encrypted session is still carrying anything. A singleton because the two
        // halves of the signal come from opposite ends of the process: failures are only visible in
        // Discord.Net's log stream, and successes only in the loop reading frames.
        services.AddSingleton<VoiceDecryptHealth>();

        // The handoff between hearing and answering, and what makes the wiring acyclic.
        services.AddSingleton<VoiceCommandQueue>();

        // Drains that queue, so a turn taking seconds does not run on the loop that closes other
        // speakers' sentences.
        services.AddHostedService<VoiceCommandWorker>();

        // The session arrives as a factory because it is built with the recogniser. It is needed
        // because the trigger, recognised in here, is also what stops an answer the session is
        // part-way through saying.
        services.AddSingleton<IVoiceUtteranceSink>(sp => new RecognisingUtteranceSink(
            sp.GetRequiredService<ISpeechToText>(),
            sp.GetRequiredService<VoiceCommandQueue>(),
            sp.GetRequiredService<IVoiceTally>(),
            sp.GetRequiredService<VoiceAttention>(),
            sp.GetRequiredService<IVoiceChimes>(),
            sp.GetRequiredService<IVoiceSessions>,
            sp.GetRequiredService<IOptions<DiscordVoiceOptions>>(),
            sp.GetRequiredService<ILogger<RecognisingUtteranceSink>>(),
            sp.GetService<IVoiceCommandCompleteness>()));

        // The voice connections. A singleton because it owns them: Discord allows one per guild, and
        // a second instance would hold a connection the first does not know about and cannot be told
        // to leave.
        services.AddSingleton<IVoiceSessions, VoiceSessionService>();

        // The tones marking whose turn it is to talk, resolved on the first tone — by which point
        // everything exists.
        services.AddSingleton<IVoiceChimes>(sp => new SessionVoiceChimes(
            sp.GetRequiredService<IVoiceSessions>,
            sp.GetRequiredService<IOptions<DiscordVoiceOptions>>(),
            sp.GetRequiredService<ILogger<SessionVoiceChimes>>()));

        return services;
    }
}
