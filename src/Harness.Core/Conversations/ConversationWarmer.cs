using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// Reads a conversation's next request, everything but its new message, ahead of the person's message
/// (<see cref="SchedulerOptions.WarmConversations"/>), so the message is read alone when it is sent. The request is the
/// one the next turn opens with (<see cref="ContextBreakdowns.RequestAsync"/>), with the reasoning choice a turn takes
/// when the person's message does not say.
/// </summary>
/// <remarks>
/// An empty conversation id warms the opening of a conversation not yet started: the instruction, the tools and the
/// preamble, with no history, which is what a new conversation's first request opens with.
/// <para>
/// The warm-up runs behind the call: the answer says it started, and the backend reads the prefix meanwhile. A
/// conversation with a turn running is not warmed, and the scheduler never lets a warm-up stand ahead of a request
/// (<see cref="IBackendScheduler.WarmConversationAsync"/>).
/// </para>
/// </remarks>
internal sealed class ConversationWarmer(
    ContextBreakdowns breakdowns,
    IConversationStore store,
    IBackendScheduler scheduler,
    IOptions<SchedulerOptions> scheduling,
    IOptions<LlmBackendOptions> backend,
    IHostApplicationLifetime lifetime,
    ILogger<ConversationWarmer> logger)
{
    public async Task<Answer<ConversationWarming>> WarmAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        if (!scheduling.Value.WarmConversations)
            return Answer<ConversationWarming>.Of(new ConversationWarming { Warming = false });

        // A conversation no one has started holds nothing; an id no conversation has stands for it.
        if (string.IsNullOrEmpty(conversationId))
            conversationId = $"unstarted-{Guid.NewGuid():N}";

        var found = await breakdowns.RequestAsync(plugin, subject, conversationId, cancellationToken);
        if (found.Refusal is { } refusal)
            return Answer<ConversationWarming>.Refused(refusal);

        var (registered, view, running) = found.Value!;
        if (running)
            return Answer<ConversationWarming>.Of(new ConversationWarming { Warming = false });

        var preferences = await store.GetPreferencesAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken);
        var options = new LlmRequestOptions { Think = preferences.Think ?? backend.Value.Think };
        Start(registered, view.Messages, view.Tools, options);
        return Answer<ConversationWarming>.Of(new ConversationWarming { Warming = true });
    }

    private void Start(
        RegisteredProfile registered, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition> tools, LlmRequestOptions options) =>
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await scheduler.WarmConversationAsync(
                    registered.Family, messages, tools, options, lifetime.ApplicationStopping);
                if (result.IsFailure)
                    logger.LogWarning("Warming a conversation of {Plugin} failed: {Error}", registered.Plugin, result.Error);
                else if (!result.Value)
                    logger.LogInformation("A conversation of {Plugin} was not warmed: a request came first", registered.Plugin);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Warming a conversation of {Plugin} failed", registered.Plugin);
            }
        });
}
