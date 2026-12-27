using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

/// <summary>What answers a client and tells it what happens in the person's conversations, whichever kind of client it is.</summary>
/// <param name="harness">The harness, as the person.</param>
/// <param name="client">The client.</param>
internal abstract class Agent(IPersonHarness harness, Connection client)
{
    public const int Version = 2;

    protected static readonly AcpJsonContext Json = AcpJsonContext.Default;

    /// <summary>The harness, as the person.</summary>
    protected IPersonHarness Person { get; } = harness;

    protected Connection Client { get; } = client;

    protected CancellationToken Stopping { get; } = client.Ended;

    /// <summary>Whether the client has said which version it speaks. Nothing else is answered before.</summary>
    protected bool Initialized { get; set; }

    /// <summary>Follows the person's events until the connection ends.</summary>
    public abstract Task FollowAsync();

    protected abstract void Initialize(RequestId id, byte[] line);

    protected abstract void Asked(RequestId id, string method, byte[] line);

    protected abstract void Notified(string method, byte[] line);

    /// <summary>A refusal of the harness's as this kind of client is told it.</summary>
    protected abstract RpcError ErrorOf(HarnessError refusal);

    /// <summary>What is answered where a conversation is named that is not there.</summary>
    protected abstract Exception Unknown(string? conversationId);

    /// <summary>
    /// Takes a request or a notification. Called for one message at a time, in the order they were sent: what depends on that
    /// order is done before this returns.
    /// </summary>
    public void Take(Envelope message, byte[] line)
    {
        try
        {
            if (message.Id.Kind == RequestIdKind.Null)
                throw new RpcException(ErrorCodes.InvalidRequest, "A request id is a string or an integer.");
            if (message.Id.Kind == RequestIdKind.Absent)
            {
                if (Initialized)
                    Notified(message.Method!, line);
            }
            else if (message.Method == "initialize")
                Initialize(message.Id, line);
            else if (!Initialized)
                throw new RpcException(ErrorCodes.InvalidRequest, "The connection is not initialized.");
            else
                Asked(message.Id, message.Method!, line);
        }
        catch (RpcException ex)
        {
            if (message.Id.Kind != RequestIdKind.Absent)
                Client.Fail(message.Id, ex.Error);
        }
    }

    /// <summary>Does what a request asks, which ends with its answer, or with the error that it is.</summary>
    protected async void Run(RequestId id, Func<Task> work)
    {
        RpcError error;
        try
        {
            await work();
            return;
        }
        catch (RpcException ex)
        {
            error = ex.Error;
        }
        catch (RefusedException ex)
        {
            Client.Logger.LogWarning("The harness refused: {Why}", ex.Message);
            error = ErrorOf(ex.Refusal);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Nothing awaits this: an exception that left it would end the harness.
            Client.Logger.LogError(ex, "A client's request failed");
            error = ErrorOf(new HarnessError { Error = "failed" });
        }

        if (id.Kind != RequestIdKind.Absent)
            Client.Fail(id, error);
    }

    // ---- what a client does with a conversation, open or not ------------------------------------

    protected async Task NameAsync(RequestId id, TitleParams named)
    {
        var (conversationId, title) = (named.SessionId ?? "", named.Title?.Trim() ?? "");
        if (title.Length == 0)
            throw RpcException.InvalidParams("A title holds something.");
        if (!await Person.NameConversationAsync(conversationId, title, Stopping))
            throw Unknown(conversationId);
        // The name as it is kept, which may be shorter than the one asked for.
        var kept = (await Person.ConversationAsync(conversationId, Stopping))?.Title;
        Client.Answer(id, new TitleResult(kept is { Length: > 0 } ? kept : title), Json.AnswerTitleResult);
    }

    protected async Task DeleteAsync(RequestId id, string conversationId)
    {
        await Person.DeleteConversationAsync(conversationId, Stopping);
        Client.Answer(id, new Empty(), Json.AnswerEmpty);
    }

    protected async Task StopCommandAsync(RequestId id, string conversationId, string commandId)
    {
        if (!await Person.StopCommandAsync(conversationId, commandId, Stopping))
            throw new RefusedException(new HarnessError { Error = HarnessErrors.NotFound, Message = "No such command runs." });
        Client.Answer(id, new Empty(), Json.AnswerEmpty);
    }
}
