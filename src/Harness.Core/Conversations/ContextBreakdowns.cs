using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// What is in a conversation's context window, itemized. The request is the one the model reads: the working request of
/// the turn that is running, tool results so far included, or else the one the conversation's next turn would open with
/// (<see cref="ILlmAgent.PreviewAsync"/>). The backend's token counter (<see cref="ILlmTokenCounter"/>) counts each message
/// and tool definition exactly and each goes to the line it belongs to, so the lines add up to the size of the request, which
/// is what the context fitter decides from. A backend that holds the conversation (<see cref="TokenCountBasis.Held"/>)
/// counts what it holds; any other counts the request. A backend that cannot count has no lines.
/// </summary>
internal sealed class ContextBreakdowns(
    ProfileRegistry registry,
    TurnManager turns,
    ILlmAgent agent,
    IConversationStore store,
    PersonKnowledge person,
    TurnZone zone,
    ILlmContextWindow window,
    ILlmImageInput images,
    ILlmTokenCounter counter,
    IOptions<ContextOptions> options)
{
    public async Task<Answer<ContextBreakdown>> ReadAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var found = await RequestAsync(plugin, subject, conversationId, cancellationToken);
        if (found.Refusal is { } refusal)
            return Answer<ContextBreakdown>.Refused(refusal);

        var (registered, view, running) = found.Value!;
        var measured = view.Usage ?? await LatestUsageAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken);
        return Answer<ContextBreakdown>.Of(await ItemizeAsync(registered, view, running, measured, cancellationToken));
    }

    /// <summary>The request in the context window: the running turn's working request, else the next turn's opening request.</summary>
    public async Task<Answer<(RegisteredProfile Profile, AgentRequestView View, bool Running)>> RequestAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<(RegisteredProfile, AgentRequestView, bool)>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");

        var key = ConversationKeys.Of(subject, conversationId);
        var running = turns.OpenTurnsOf(plugin, subject)
            .FirstOrDefault(t => t is { Running: true, Finished: false } && t.ConversationKey == key);
        var registered = running?.Profile ?? registry.Current(plugin);
        if (registered is null)
            return Answer<(RegisteredProfile, AgentRequestView, bool)>.Refused(
                HarnessErrors.AgentUnavailable, "The agent has served no definition yet.");

        var view = running is null ? null : agent.Working(plugin, key);
        return Answer<(RegisteredProfile, AgentRequestView, bool)>.Of(
            (registered, view ?? await PreviewAsync(plugin, subject, key, registered, cancellationToken), view is not null));
    }

    private async Task<AgentRequestView> PreviewAsync(
        string plugin, string subject, string key, RegisteredProfile registered, CancellationToken cancellationToken)
    {
        var replayed = (await store.GetReplayAsync(plugin, key, cancellationToken)).Turns
            .Select(e => e.Turn).OfType<ConversationTurnRecord>().ToList();
        var deferred = new DeferredTools(registered.Profile, DeferredTools.DescribedIn(replayed, registered.Profile));
        var preamble = await person.PreambleAsync(
            registered.Profile, plugin, subject, await zone.ResolveAsync(subject, null, cancellationToken), cancellationToken);
        return await agent.PreviewAsync(
            new AgentTurn
            {
                Plugin = plugin,
                ConversationId = key,
                UserPrompt = "",
                SystemPrompt = registered.Prompt.SystemPrompt,
                Preamble = preamble,
                Tools = registered.Prompt.Tools,
                ExtraTools = deferred.Any ? deferred.Offered : null,
                PromptFamily = registered.Family,
            },
            cancellationToken);
    }

    private async Task<LlmUsage?> LatestUsageAsync(string plugin, string key, CancellationToken cancellationToken) =>
        (await store.GetHistoryAsync(plugin, key, cancellationToken))
            .Select(e => e.Turn?.Usage).LastOrDefault(u => u is not null);

    public async Task<ContextBreakdown> ItemizeAsync(
        RegisteredProfile registered, AgentRequestView view, bool running, LlmUsage? measured, CancellationToken cancellationToken)
    {
        var messages = view.Messages;
        var parts = registered.Prompt.Parts;
        var skillTool = ModelContextProjection.SkillTool;

        // Where the system prompt's parts end, so the counter splits the first message by prefixes.
        var offsets = messages is [{ Role: LlmRole.System } system, ..]
            ? new[] { parts.Base, parts.Base + parts.Product, parts.Base + parts.Product + parts.Skills }
                .Select(o => Math.Min(o, system.Content.Length)).ToArray()
            : [];
        var counted = await counter.CountAsync(
            new TokenCountRequest(messages, view.Tools, new LlmRequestOptions { Think = view.Think }, Itemized: true, offsets, TokenCountBasis.Held),
            cancellationToken);

        var known = await window.GetAsync(cancellationToken);
        var reserve = (int)(known * options.Value.ReserveFraction);
        var reported = measured is null ? null : TurnManager.UsageOf(measured);
        if (counted is null)
        {
            return new ContextBreakdown
            {
                CountAvailable = false,
                WindowTokens = known,
                ReserveTokens = reserve,
                Running = running,
                Measured = reported,
            };
        }

        var tokens = ContextLineKeys.All.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var whole = counted.Messages[i];
            if (i == 0 && message.Role == LlmRole.System)
            {
                var product = counted.SystemPrefixes[1] - counted.SystemPrefixes[0];
                var skills = counted.SystemPrefixes[2] - counted.SystemPrefixes[1];
                tokens[ContextLineKeys.ProductInstructions] += product;
                tokens[ContextLineKeys.Skills] += skills;
                tokens[ContextLineKeys.SystemPrompt] += whole - product - skills;
            }
            else if (message.Role == LlmRole.System)
            {
                tokens[ContextLineKeys.Memory] += whole;
            }
            else if (message.Role == LlmRole.User)
            {
                tokens[ContextLineKeys.Messages] += whole;
            }
            else if (message.Role == LlmRole.Tool)
            {
                tokens[message.ToolName == skillTool ? ContextLineKeys.Skills : ContextLineKeys.ToolCalls] += whole;
            }
            else if (message.ToolCalls is { Count: > 0 } calls)
            {
                tokens[calls.All(c => c.Name == skillTool) ? ContextLineKeys.Skills : ContextLineKeys.ToolCalls] += whole;
            }
            else if (message.Content.StartsWith(CheckpointRecap.LeadIn, StringComparison.Ordinal))
            {
                tokens[ContextLineKeys.Summary] += whole;
            }
            else
            {
                tokens[ContextLineKeys.Replies] += whole;
            }
        }

        var baseTools = Math.Min(registered.Prompt.BaseToolCount, view.Tools.Count);
        var loaded = 0;
        for (var i = 0; i < view.Tools.Count; i++)
        {
            tokens[i < baseTools ? ContextLineKeys.BaseTools : ContextLineKeys.ProductTools] += counted.Tools[i];
            if (i >= registered.Prompt.Tools.Count)
                loaded++;
        }

        var deferred = registered.Profile.Tools.Count(t => t.Deferred) - loaded;
        var input = await images.GetAsync(cancellationToken);
        var imageCount = TokenCalibration.Images(messages);
        tokens[ContextLineKeys.Images] = imageCount * (input.Accepted ? input.TokensPerImage : 0);

        var lines = ContextLineKeys.All.Select(key => new ContextLine
        {
            Key = key,
            Tokens = tokens[key],
            Count = key == ContextLineKeys.DeferredTools ? deferred : key == ContextLineKeys.Images ? imageCount : null,
        }).ToList();

        var total = lines.Sum(l => l.Tokens);
        return new ContextBreakdown
        {
            CountAvailable = true,
            Lines = lines,
            Tokens = total,
            WindowTokens = known,
            ReserveTokens = reserve,
            FreeTokens = Math.Max(0, known - reserve - total),
            Running = running,
            Measured = reported,
        };
    }
}
