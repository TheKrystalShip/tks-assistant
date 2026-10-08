using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Commands;

/// <summary>The bodies behind the baseline commands.</summary>
internal static class BaselineCommandHandlers
{
    public static Task<IResult> Help(CommandInvocation run, CancellationToken ct)
    {
        var commands = run.Http.RequestServices.GetRequiredService<AssistantCommands>();
        return Task.FromResult(Results.Ok(new CommandResultDto(
            run.Command.Name,
            "Here's what you can type here.",
            Commands: [.. commands.Catalog.For(run.Held).Select(CommandDto.From)])));
    }

    public static async Task<IResult> Tools(CommandInvocation run, CancellationToken ct)
    {
        var offer = run.Http.RequestServices.GetRequiredService<IAssistantToolOffer>();
        return Results.Ok(new CommandResultDto(
            run.Command.Name,
            "Here's what I can do for you.",
            Tools: await offer.OfferedAsync(run.Caller, ct)));
    }

    public static async Task<IResult> Memory(CommandInvocation run, CancellationToken ct)
    {
        // The conversation's owner, so typing this in a room shows what that ROOM remembers rather than
        // what the person asking does.
        if (run.Conversation.MemoryOwner.Length == 0)
            return Results.Ok(new CommandResultDto(
                run.Command.Name,
                run.Conversation.Shared
                    ? "Nothing is remembered in a conversation several people share. Only your own chats keep memories."
                    : "Nothing is remembered in this conversation.",
                Memories: []));

        var memories = run.Http.RequestServices.GetRequiredService<IMemoryStore>();
        var remembered = (await memories.ListAsync(run.Conversation.MemoryOwner, ct)).Select(MemoryDto.From).ToArray();
        return Results.Ok(new CommandResultDto(
            run.Command.Name,
            remembered.Length == 0
                ? "I haven't written anything down yet."
                : $"Here's what I remember ({remembered.Length}).",
            Memories: remembered));
    }

    public static async Task<IResult> New(CommandInvocation run, string clearSharedAction, CancellationToken ct)
    {
        var services = run.Http.RequestServices;
        var conversations = services.GetRequiredService<IConversationStore>();
        var consumer = services.GetRequiredService<IOptions<AssistantConsumerOptions>>().Value.Consumer;

        // A shared conversation has nowhere to start over TO. Its key is derived from the place it
        // happens in, so the next thing said there resolves back to the same key however many ids are
        // minted — starting fresh can only mean the conversation itself starting fresh, which is a
        // reset: it stops replaying anything from before this moment, and the transcript keeps it all.
        if (run.Conversation.Shared)
        {
            // Its own action, where the same command in a private chat needs nothing more. Clearing a
            // shared conversation is one person acting on a conversation everybody there is holding.
            if (!run.Held(clearSharedAction))
                return Results.Json(
                    new { error = $"Clearing a shared conversation needs {clearSharedAction}." },
                    statusCode: StatusCodes.Status403Forbidden);

            await conversations.ResetAsync(consumer, run.Conversation.Key, ct);
            return Results.Ok(new CommandResultDto(
                run.Command.Name, "Cleared this conversation. I've forgotten what we were talking about."));
        }

        // The id is the client's to offer (it is what the next turn will carry), but the conversation is
        // the assistant's to create — so a fresh chat exists, lists, and is resumable from another device
        // the moment it is started rather than only once it is spoken into.
        var chatId = run.Conversation.ChatId;
        if (string.IsNullOrEmpty(chatId))
            return Results.BadRequest(new { error = "/new needs the id of the conversation to start." });

        // The offered id is taken up only while it holds nothing — a surface that minted one and is
        // asking for it to be brought into being. Typed INTO a conversation that has been spoken in,
        // "start a fresh conversation" has to mean a different one, so the assistant names it and the
        // surface follows: the answer always says which conversation is now the fresh one.
        var started = (await conversations.GetHistoryAsync(consumer, run.Conversation.Key, ct)).Count == 0
            ? chatId
            : Guid.NewGuid().ToString("N");

        var callers = services.GetRequiredService<IAssistantCallers>();
        var fresh = callers.Conversation(run.Http, run.Caller, started);
        await conversations.CreateConversationAsync(consumer, fresh.Key, ct);

        // The conversation itself rides the answer, not only its id, read back by the host as its
        // listing states it — so the surface that asked adopts the identical row every other surface
        // reads.
        var row = await services.GetRequiredService<IAssistantConversationEvents>()
            .StartedAsync(run.Caller, fresh, run.Origin, ct);
        return Results.Ok(new CommandResultDto(
            run.Command.Name, "Started a fresh conversation.", ConversationId: started, Conversation: row));
    }

    public static async Task<IResult> Compact(CommandInvocation run, CancellationToken ct)
    {
        var services = run.Http.RequestServices;
        var consumer = services.GetRequiredService<IOptions<AssistantConsumerOptions>>().Value.Consumer;
        var result = await services.GetRequiredService<IConversationCompactor>()
            .CompactAsync(consumer, run.Conversation.Key, ct);
        if (result.IsFailure)
            return Results.Problem(result.Error, statusCode: StatusCodes.Status502BadGateway);

        var outcome = result.Value!;
        var n = outcome.MessagesCompacted;
        // A checkpoint is a transcript change, so the caller's other surfaces re-read it.
        if (outcome.Compacted)
            services.GetRequiredService<IAssistantConversationEvents>().Changed(run.Caller, run.Conversation, run.Origin);

        return Results.Ok(new CommandResultDto(
            run.Command.Name,
            outcome.Compacted
                ? $"Compacted {n} message{(n == 1 ? "" : "s")} into a summary."
                : "Nothing to compact yet.",
            Compaction: new CompactionResultDto(outcome.Compacted, n, outcome.Summary)));
    }

    public static async Task<IResult> Think(CommandInvocation run, CancellationToken ct)
    {
        var services = run.Http.RequestServices;
        var conversations = services.GetRequiredService<IConversationStore>();
        var consumer = services.GetRequiredService<IOptions<AssistantConsumerOptions>>().Value.Consumer;
        var thinkDefault = services.GetRequiredService<IOptions<LlmBackendOptions>>().Value.Think;

        var standing = (await conversations.GetPreferencesAsync(consumer, run.Conversation.Key, ct)).Think ?? thinkDefault;
        var next = run.Requested ?? !standing;
        await conversations.SetPreferencesAsync(consumer, run.Conversation.Key, new ConversationPreferences(next, null), ct);
        await services.GetRequiredService<IAssistantConversationEvents>()
            .SwitchesChangedAsync(run.Caller, run.Conversation, run.Origin, ct);

        return Results.Ok(new CommandResultDto(
            run.Command.Name,
            next
                ? "Thinking on — I'll reason it through before answering."
                : "Thinking off — I'll answer directly.",
            State: next));
    }
}
