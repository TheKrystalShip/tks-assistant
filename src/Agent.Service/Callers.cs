using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Confirmations;

namespace TheKrystalShip.Agent.Service;

/// <summary>A caller the host has resolved.</summary>
/// <param name="OwnerKey">
/// What this person's things are stored under: their memories, the devices they take notifications on,
/// the actions they staged.
/// </param>
/// <param name="DisplayName">For display and attribution only. Never authority.</param>
/// <param name="Principal">
/// The host's own representation of the caller, carried through untouched so the host's seam reads its
/// own type back. Nothing in this package looks inside it.
/// </param>
public sealed record AssistantCaller(string OwnerKey, string DisplayName, object? Principal = null);

/// <summary>The conversation a request addresses, as the host keys it.</summary>
/// <param name="Key">The stored key — what the conversation store, its preferences and its compaction act on.</param>
/// <param name="MemoryOwner">
/// Whose memory belongs to this conversation. A conversation several people share owns its own, so a
/// room's <c>/memory</c> shows what the room remembers, not what the person asking does. Empty for a
/// conversation the host gives no memory: <c>/memory</c> says nothing is remembered there, and the memory
/// routes refuse rather than write under a key no one owns.
/// </param>
/// <param name="ChatId">
/// The per-chat id the client named, sanitised by the host; null when it named none. A shared
/// conversation is keyed by its place and not by this, which is still what the client called it.
/// </param>
/// <param name="Shared">Whether several people hold this conversation, which is what makes clearing it an act on them all.</param>
public sealed record AssistantConversation(string Key, string MemoryOwner, string? ChatId, bool Shared);

/// <summary>
/// Who a caller is and what they may do — the one seam every route in this package stands on.
/// </summary>
/// <remarks>
/// <para>
/// <b>This package never decides either.</b> One host resolves a caller from a cluster session and a
/// replica of its authority, another from an access token and the actions it carries, and each keys
/// conversations its own way. The routes ask this interface and act on the answer; a route that worked
/// either out for itself would be one product's code under a shared name.
/// </para>
/// <para>
/// Registered by the host as a singleton.
/// </para>
/// </remarks>
public interface IAssistantCallers
{
    /// <summary>The caller of this request, or null when it carries nobody the host accepts.</summary>
    AssistantCaller? Caller(HttpContext http);

    /// <summary>
    /// The conversation this request addresses for <paramref name="caller"/>, given the per-chat id the
    /// client named (null for none).
    /// </summary>
    /// <remarks>
    /// One resolution for every route: a turn, a command and a memory read have to name the same
    /// conversation or they are not operating on the same thing.
    /// </remarks>
    AssistantConversation Conversation(HttpContext http, AssistantCaller caller, string? chatId);

    /// <summary>
    /// The caller's own chat named <paramref name="chatId"/> (null for their bare conversation), whatever
    /// the request is about — what the conversation listing, a transcript, a delete and an event stream's
    /// attach address. Never a conversation several people share.
    /// </summary>
    AssistantConversation OwnChat(AssistantCaller caller, string? chatId);

    /// <summary>
    /// The prefix every one of the caller's own chats is stored under: the bare conversation is keyed by it
    /// alone, and a chat by it, a colon and the chat id. What <c>GET /conversations</c> lists.
    /// </summary>
    string ChatsOf(AssistantCaller caller);

    /// <summary>
    /// Which actions <paramref name="caller"/> holds, as a predicate over the host's action names —
    /// evaluated now, so a grant removed since sign-in is already gone.
    /// </summary>
    ValueTask<Func<string, bool>> HeldAsync(AssistantCaller caller, CancellationToken ct);

    /// <summary>
    /// The caller an action was staged by, re-resolved from what was recorded with it, for a request that
    /// arrives with no session — a notification's button. Null when they may no longer act at all.
    /// </summary>
    ValueTask<AssistantCaller?> ResolveRecordedAsync(ConfirmationStager stager, CancellationToken ct);
}
