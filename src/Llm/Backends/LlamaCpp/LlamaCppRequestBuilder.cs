using System.Globalization;

using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Builds the <c>/v1/chat/completions</c> request body. Three things differ from Ollama's native
/// shape and all of them are handled here:
/// <list type="bullet">
/// <item>a tool call's arguments travel as a JSON <b>string</b>, not an object;</item>
/// <item>a tool result is addressed by <c>tool_call_id</c>, not by tool name;</item>
/// <item>images travel inside <c>content</c> as typed parts, not in a field of their own.</item>
/// </list>
/// <para>
/// A call and its result are paired by id wherever both carry one: the id the backend gave the call
/// travels with it, and the result names it. A call that has no id (a replayed turn, whose calls
/// are rebuilt from the recorded trajectory) is assigned one here, per request, by walking the
/// history in order, and a result that names none claims the oldest outstanding call of the same
/// tool name. The conversation is rebuilt on every request, so the same history always produces the
/// same ids and none of this has to be persisted.
/// </para>
/// <para>
/// A Gemma 4 template pairs a result with its call by <b>position</b> — llama.cpp folds the
/// assistant/tool run into one turn and matches the nth result to the nth call, reading the id only
/// to recover a missing name. So the order results are appended in is what actually carries the
/// pairing there, and the agent loop guarantees it by walking one index over both the calls and
/// their outputs. The ids remain correct for a server that does match on them.
/// </para>
/// </summary>
public static class LlamaCppRequestBuilder
{
    public static LlamaCppChatRequest Build(
        LlmBackendOptions options,
        LlamaCppOptions llamaCpp,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools,
        bool stream,
        LlmRequestOptions? request = null,
        ModelProfileSource? model = null,
        IReadOnlyList<int>? tokensBarredWithoutThinking = null,
        IReadOnlyList<int>? tokensBarredWithoutTools = null)
    {
        bool hasTools = tools is { Count: > 0 };

        // A value is the request's own if it set one, else the model profile's.
        model ??= ModelProfileSource.Generic();
        var profile = model.Profile;
        var thinkingKwarg = model.Dialect.ThinkingTemplateKwarg;
        var think = request?.Think ?? options.Think;
        var toolChoice = request?.ToolChoice ?? llamaCpp.ToolChoice;

        // A tool round's reasoning goes back only on a request that reasons: one without reasoning reads its calls as
        // they stand.
        var replay = think && model.Dialect.ReasoningReplay == ReasoningReplay.ReasoningContent;
        var payloads = BuildMessages(messages, model.Dialect, replay);

        // The template writes reasoning only after the last message in the person's role, which a tool's picture is.
        var keepKwarg = model.Dialect.KeepThinkingTemplateKwarg;
        var keep = keepKwarg is not null
            && payloads.FindLastIndex(p => p.Role == "user") > payloads.FindIndex(p => p.ReasoningContent is not null)
            && payloads.Exists(p => p.ReasoningContent is not null);
        var kwargs = new Dictionary<string, bool>();
        if (thinkingKwarg is not null)
            kwargs[thinkingKwarg] = think;
        if (keep)
            kwargs[keepKwarg!] = true;

        return new LlamaCppChatRequest
        {
            Model = model.Current.Id ?? options.Model,
            Stream = stream,
            Temperature = request?.Temperature ?? profile.Temperature,
            Messages = payloads,
            TopP = request?.TopP ?? profile.TopP,
            TopK = request?.TopK ?? profile.TopK,
            MaxTokens = request?.MaxTokens,

            // A request that names its slot gets the slot's cached prefix, so the prompt it shares with
            // the slot's last request is not read again.
            IdSlot = request?.Slot,
            CachePrompt = request?.Slot is null ? null : true,

            // Only sent when explicitly configured (the eval harness's reproducible-run mode); an
            // absent seed leaves the backend's own unseeded sampling untouched.
            Seed = options.Seed,

            // Without this the stream carries no token counts at all, and every turn would report
            // usage as unknown.
            StreamOptions = stream ? new LlamaCppStreamOptions() : null,

            Tools = hasTools ? tools!.Select(t => ToolSchema.BuildFunction(t, model.Projection)).ToList() : null,
            ParallelToolCalls = hasTools ? llamaCpp.ParallelToolCalls : null,

            // Only meaningful alongside a tool set; a server told to require a call from none of them
            // has nothing to do but fail.
            ToolChoice = hasTools && !string.IsNullOrWhiteSpace(toolChoice) ? toolChoice : null,

            // Reasoning is a property of the chat template, reached through the variable it declares.
            // A template that declares none ignores this, which is the same outcome as not sending it.
            //
            // The value is sent on EVERY request, including when reasoning is off. Omitting it does not
            // mean "off": llama-server's --reasoning defaults to `auto`, which detects that the template
            // supports reasoning and turns it on itself, so an absent variable reads as ENABLED. Measured
            // on gemma4:12b answering "what blueprints do we have installed": absent, every reply carried
            // a reasoning channel and cost 384 completion tokens for a 103-character answer; sent as
            // false, the channel is empty and the same answer costs 29. Tool calls are unaffected either
            // way (identical arguments, 152 tokens against 21).
            ChatTemplateKwargs = kwargs.Count == 0 ? null : kwargs,

            // With reasoning off, a prompt that ends on the person's message ends on an empty reasoning
            // channel the template wrote, and a model that opens another one starts a cycle of a few
            // tokens, which runs to the generation cap. Barring the opening token leaves the answer as the
            // only way to continue. A prompt that ends on a tool
            // result carries no such channel, and the model opens one there itself before it answers, so
            // nothing is barred. -100 is the strongest bias the OpenAI-shaped field is meant to carry.
            // A request with its tools off bars the tokens that open a call too: llama.cpp parses no call on it, so a
            // call the model wrote anyway would reach the person as its markup.
            LogitBias = Barred(
                !think && messages is [.., { Role: LlmRole.User }] ? tokensBarredWithoutThinking : null,
                string.Equals(request?.ToolChoice, "none", StringComparison.OrdinalIgnoreCase) ? tokensBarredWithoutTools : null),
        };
    }

    // The logit bias that bars every token of the lists given; null when none bars anything.
    private static Dictionary<string, double>? Barred(params IReadOnlyList<int>?[] lists)
    {
        var ids = lists.Where(l => l is not null).SelectMany(l => l!).Distinct().ToList();
        return ids.Count == 0 ? null : ids.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture), _ => -100.0);
    }

    private static List<LlamaCppMessage> BuildMessages(
        IReadOnlyList<LlmMessage> messages, Dialect dialect, bool replayReasoning)
    {
        var laterSystem = dialect.LaterSystemMessages;
        var payloads = new List<LlamaCppMessage>(messages.Count);

        // Assistant tool calls awaiting their result, oldest first, as (tool name, assigned id).
        var outstanding = new List<(string Name, string Id)>();
        var nextId = 0;

        foreach (var message in messages)
        {
            switch (message.Role)
            {
                case LlmRole.Assistant when message.ToolCalls is { Count: > 0 }:
                {
                    var calls = new List<LlamaCppToolCall>(message.ToolCalls.Count);
                    foreach (var call in message.ToolCalls)
                    {
                        var id = string.IsNullOrEmpty(call.Id) ? $"call_{nextId++}" : call.Id;
                        outstanding.Add((call.Name.Name, id));
                        calls.Add(new LlamaCppToolCall
                        {
                            Id = id,
                            Function = new LlamaCppToolCallFunction
                            {
                                Name = call.Name.Name,
                                Arguments = ToolArguments.Raw(call.Arguments),
                            },
                        });
                    }

                    payloads.Add(new LlamaCppMessage
                    {
                        Role = "assistant",
                        Content = message.Content ?? string.Empty,
                        ToolCalls = calls,
                    });
                    break;
                }

                // A template that accepts a system message only first reads a later one as a reminder in a user turn.
                case LlmRole.System when payloads.Count > 0 && laterSystem == LaterSystemMessages.Reminder:
                    payloads.Add(new LlamaCppMessage
                    {
                        Role = "user",
                        Content = new LlamaCppContent($"<system-reminder>\n{Enclosed.In("system-reminder", message.Content ?? string.Empty)}\n</system-reminder>", null),
                    });
                    break;

                // A model trained on one system turn reads what stands with the first message at that message's end.
                case LlmRole.System when payloads is [{ Role: "system" } first] && laterSystem == LaterSystemMessages.JoinFirst:
                    payloads[0] = first with { Content = new LlamaCppContent($"{first.Content.Text}\n\n{message.Content}", null) };
                    break;

                case LlmRole.Tool:
                    payloads.Add(new LlamaCppMessage
                    {
                        Role = "tool",
                        Content = message.Content ?? string.Empty,
                        ToolCallId = ClaimCallId(outstanding, message.ToolCallId, message.ToolName?.Name),
                    });
                    break;

                default:
                    payloads.Add(new LlamaCppMessage
                    {
                        Role = message.Role.ToString().ToLowerInvariant(),

                        // Images ride on the content, which the OpenAI format spells as an array of
                        // parts when there are any and as a plain string when there are none.
                        Content = new LlamaCppContent(message.Content ?? string.Empty,
                            dialect.Pictures is { } budget && message.Images is { Count: > 0 } images
                                ? [.. images.Select(image => PictureScale.Fit(image, budget))]
                                : message.Images),
                    });
                    break;
            }
        }

        if (replayReasoning)
            ReplayReasoning(messages, payloads, pastPictures: dialect.KeepThinkingTemplateKwarg is not null);

        return payloads;
    }

    /// <summary>
    /// Sends the reasoning of each tool round after the person's last message as that round's <c>reasoning_content</c>,
    /// where a template that renders it reads it (Gemma 4's and Qwen 3.5's render it only there). The reasoning of a
    /// round before that message goes nowhere. The person's last message is the last payload in the user role, a later system message sent as a reminder among
    /// them. The pictures a tool showed are no message of the person's where the template can keep reasoning past them.
    /// </summary>
    private static void ReplayReasoning(IReadOnlyList<LlmMessage> messages, List<LlamaCppMessage> payloads, bool pastPictures)
    {
        var joined = Joined(messages, payloads);
        var lastUser = payloads.Count - 1;
        while (lastUser >= 0 && (payloads[lastUser].Role != "user" || (pastPictures && messages[lastUser + joined].FromTool)))
            lastUser--;
        for (var i = lastUser + 1; i < payloads.Count; i++)
        {
            if (payloads[i].ToolCalls is { Count: > 0 } && !string.IsNullOrEmpty(messages[i + joined].Reasoning))
                payloads[i] = payloads[i] with { ReasoningContent = messages[i + joined].Reasoning };
        }
    }

    /// <summary>
    /// How many system messages went into the first payload beside its own (<see cref="LaterSystemMessages.JoinFirst"/>). They
    /// stand right behind the first message, so every payload after the first is of the message this many places on.
    /// </summary>
    internal static int Joined(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlamaCppMessage> payloads) => messages.Count - payloads.Count;

    /// <summary>
    /// The id a result is sent under. A result that names its call keeps that id, and the call it
    /// names is no longer outstanding. Otherwise it takes the oldest outstanding call of the given
    /// tool, or the oldest of any tool when the name matches nothing — a replayed history that was
    /// trimmed mid-round can hold a result whose call is no longer in the window, and dropping the id
    /// there would make the whole request invalid. Returns null only when the result names no call and
    /// nothing is outstanding at all.
    /// </summary>
    private static string? ClaimCallId(List<(string Name, string Id)> outstanding, string? callId, string? toolName)
    {
        if (!string.IsNullOrEmpty(callId))
        {
            outstanding.RemoveAll(c => string.Equals(c.Id, callId, StringComparison.Ordinal));
            return callId;
        }

        if (outstanding.Count == 0)
            return null;

        var index = toolName is null
            ? 0
            : outstanding.FindIndex(c => string.Equals(c.Name, toolName, StringComparison.Ordinal));

        if (index < 0)
            index = 0;

        var id = outstanding[index].Id;
        outstanding.RemoveAt(index);
        return id;
    }
}
