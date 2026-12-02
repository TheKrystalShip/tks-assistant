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
/// (<see cref="ILlmAgent.PreviewAsync"/>). Each message and tool definition is counted with the characters the context
/// fitter counts (<see cref="TokenCalibration"/>) and goes to the line it belongs to, so the lines add up to the fitter's
/// own estimate of the request.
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
    TokenCalibration calibration,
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
        var characters = ContextLineKeys.All.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        var messages = view.Messages;
        var parts = registered.Prompt.Parts;
        var skillTool = ModelContextProjection.SkillTool;

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var whole = TokenCalibration.Characters(message);
            if (i == 0 && message.Role == LlmRole.System)
            {
                var product = Math.Min(parts.Product, message.Content.Length);
                var skills = Math.Min(parts.Skills, message.Content.Length - product);
                characters[ContextLineKeys.ProductInstructions] += product;
                characters[ContextLineKeys.Skills] += skills;
                characters[ContextLineKeys.SystemPrompt] += whole - product - skills;
            }
            else if (message.Role == LlmRole.System)
            {
                characters[ContextLineKeys.Memory] += whole;
            }
            else if (message.Role == LlmRole.User)
            {
                characters[ContextLineKeys.Messages] += whole;
            }
            else if (message.Role == LlmRole.Tool)
            {
                characters[message.ToolName == skillTool ? ContextLineKeys.Skills : ContextLineKeys.ToolCalls] += whole;
            }
            else if (message.ToolCalls is { Count: > 0 } calls)
            {
                var skillCalls = calls.Where(c => c.Name == skillTool).Sum(TokenCalibration.Characters);
                characters[ContextLineKeys.Skills] += skillCalls;
                characters[ContextLineKeys.ToolCalls] += whole - skillCalls;
            }
            else if (message.Content.StartsWith(CheckpointRecap.LeadIn, StringComparison.Ordinal))
            {
                characters[ContextLineKeys.Summary] += whole;
            }
            else
            {
                characters[ContextLineKeys.Replies] += whole;
            }
        }

        var baseTools = Math.Min(registered.Prompt.BaseToolCount, view.Tools.Count);
        var loaded = 0;
        for (var i = 0; i < view.Tools.Count; i++)
        {
            var tool = view.Tools[i];
            characters[i < baseTools ? ContextLineKeys.BaseTools : ContextLineKeys.ProductTools] += TokenCalibration.Characters(tool);
            if (i >= registered.Prompt.Tools.Count)
                loaded++;
        }

        var deferred = registered.Profile.Tools.Count(t => t.Deferred) - loaded;
        var input = await images.GetAsync(cancellationToken);
        var imageCount = TokenCalibration.Images(messages);
        var imageTokens = imageCount * (input.Accepted ? input.TokensPerImage : 0);

        // The fitter's estimate is one rounding of every character together. Each line takes the tokens its characters add to
        // the running total, so the lines come to that estimate exactly.
        var lines = new List<ContextLine>(ContextLineKeys.All.Count);
        var runningChars = 0;
        var counted = 0;
        foreach (var key in ContextLineKeys.All)
        {
            runningChars += characters[key];
            var through = calibration.Tokens(registered.Family, runningChars);
            var tokens = key == ContextLineKeys.Images ? imageTokens : through - counted;
            counted = key == ContextLineKeys.Images ? counted : through;
            lines.Add(new ContextLine
            {
                Key = key,
                Tokens = tokens,
                Count = key == ContextLineKeys.DeferredTools ? deferred : key == ContextLineKeys.Images ? imageCount : null,
            });
        }

        var estimated = lines.Sum(l => l.Tokens);
        var known = await window.GetAsync(cancellationToken);
        var reserve = (int)(known * options.Value.ReserveFraction);
        return new ContextBreakdown
        {
            Lines = lines,
            EstimatedTokens = estimated,
            WindowTokens = known,
            ReserveTokens = reserve,
            FreeTokens = Math.Max(0, known - reserve - estimated),
            Running = running,
            Measured = measured is null ? null : TurnManager.UsageOf(measured),
        };
    }
}
