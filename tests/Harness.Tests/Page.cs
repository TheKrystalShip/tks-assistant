using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A person's page at an agent: what a site's chat is to the harness, over the same connection. A wait on it that nothing ends fails
/// with what was told so far.
/// </summary>
internal sealed class Page(HarnessFixture fx, AcpSocket socket, string agent) : IAsyncDisposable
{
    /// <summary>Everything this page is told and may ask.</summary>
    public AcpSurface Surface { get; } = new(new AcpClient(socket));

    /// <summary>The page is opened again, or closed: the opener says so.</summary>
    public Task OpenAsync(AcpOpening opening) => socket.OpenAsync(opening, CancellationToken.None);

    /// <summary>Sends a message.</summary>
    /// <exception cref="AcpRefusedException">The harness refuses it.</exception>
    public async Task<Turn> SayAsync(
        string prompt, string conversation = "c1", string? messageId = null, AcpTerms? terms = null, IReadOnlyList<string>? files = null)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        var sent = await Surface.SendAsync(conversation, prompt, ceiling.Token, messageId, terms, files);
        return new Turn(fx, this, agent, Surface.Turn(sent.TurnId!, conversation), sent.Held);
    }

    /// <summary>Has a turn shown that another client began, or the harness.</summary>
    public async Task<Turn> ShowAsync(string turnId, string conversation = "c1")
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        return new Turn(fx, this, agent, await Surface.ShowAsync(conversation, turnId, ceiling.Token), held: false);
    }

    /// <summary>The person is followed from now on: what stands, and what happens after.</summary>
    public async Task<PersonStanding> FollowAsync()
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        return await Surface.FollowAsync(ceiling.Token);
    }

    /// <summary>Sends a message as it is written, and gives the answer to the request it is, as that was written.</summary>
    public async Task<string> AnswerToAsync(string message, long id)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        return System.Text.Encoding.UTF8.GetString(
            await Surface.Client.AskRawAsync(System.Text.Encoding.UTF8.GetBytes(message), id, ceiling.Token));
    }

    /// <summary>Waits until everything the page or its opener said so far has been taken.</summary>
    public async Task FollowedOnceAsync()
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        await Surface.SetAsync("c1", "think", "false", ceiling.Token);
    }

    /// <summary>The next thing of its kind that happens to the person, each told once.</summary>
    public async Task<T> HappenedAsync<T>(Func<T, bool>? which = null) where T : PersonEvent
    {
        T? found = null;
        await Eventually.Holds(() =>
        {
            var happened = Surface.HappenedSoFar;
            var at = _told.TryGetValue(typeof(T), out var known) ? known : 0;
            for (; at < happened.Count; at++)
                if (happened[at] is T it && which?.Invoke(it) != false)
                {
                    _told[typeof(T)] = at + 1;
                    found = it;
                    return true;
                }

            return false;
        }, $"{typeof(T).Name} is told");
        return found!;
    }

    private readonly Dictionary<Type, int> _told = [];

    public async ValueTask DisposeAsync()
    {
        await Surface.DisposeAsync();
        socket.Dispose();
    }
}

/// <summary>A turn as its page is told it. Disposing it closes the page when the turn opened it.</summary>
internal sealed class Turn(HarnessFixture fx, Page page, string agent, AcpToldTurn told, bool held) : IAsyncDisposable
{
    private int _asks;

    public Page Page { get; } = page;

    /// <summary>What was told so far.</summary>
    public AcpToldTurn Told { get; } = told;

    /// <summary>The turn's id; that of the turn it waits behind when it is <see cref="Held"/>.</summary>
    public string Id => Told.Id;

    /// <summary>Whether the message waits in the conversation's inbox, and opened no turn.</summary>
    public bool Held { get; } = held;

    /// <summary>Whether the page is this turn's alone.</summary>
    public bool OwnsPage { get; init; }

    /// <summary>The turn once it has ended.</summary>
    public Task<AcpToldTurn> EndedAsync() => UntilAsync(t => t.StopReason is not null);

    /// <summary>The turn once it has ended, each ask it puts meanwhile answered with <paramref name="reply"/>.</summary>
    public async Task<AcpToldTurn> EndedAsync(string reply, string? words = null)
    {
        while (true)
        {
            var told = await UntilAsync(t => t.StopReason is not null || t.Asks.Count > _asks);
            if (told.Asks.Count == _asks)
                return told;
            await ReplyAsync(await AskedAsync(), reply, words);
        }
    }

    /// <summary>The turn once it has ended, its app answering every call it is handed meanwhile.</summary>
    public Task<AcpToldTurn> EndedAsync(Func<HostCall, ToolResultPost> app) => UntilAsync(t => t.StopReason is not null, app);

    /// <summary>The turn once <paramref name="holds"/>, its app answering every call it is handed meanwhile.</summary>
    public async Task<AcpToldTurn> UntilAsync(Func<AcpToldTurn, bool> holds, Func<HostCall, ToolResultPost> app)
    {
        var there = UntilAsync(holds);
        var answered = new HashSet<HostCall>(ReferenceEqualityComparer.Instance);
        while (!there.IsCompleted)
        {
            foreach (var call in Handed.Where(answered.Add))
                Answer(call, app(call)).Should().BeNull();
            await Task.WhenAny(there, Task.Delay(5));
        }

        return await there;
    }

    /// <summary>The turn once <paramref name="holds"/>.</summary>
    public async Task<AcpToldTurn> UntilAsync(Func<AcpToldTurn, bool> holds)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        try
        {
            return await Told.UntilAsync(holds, ceiling.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"The turn did not get there. It was told: {string.Join(", ", Told.Updates.Select(u => u.SessionUpdate))}");
        }
    }

    /// <summary>The next ask it puts to the person.</summary>
    public async Task<AcpToldAsk> AskedAsync()
    {
        var next = _asks++;
        return (await UntilAsync(t => t.Asks.Count > next)).Asks[next];
    }

    private int _replies;

    /// <summary>How the next ask of its was answered, on whichever surface, and the call that asked.</summary>
    public async Task<(AcpAskReply Reply, string CallId)> RepliedAsync()
    {
        var next = _replies++;
        static IEnumerable<AcpCallFacts> Of(AcpToldTurn t) => t.Updates.Select(u => u.Beside?.Call).OfType<AcpCallFacts>().Where(c => c.Reply is not null);
        var call = Of(await UntilAsync(t => Of(t).Count() > next)).ElementAt(next);
        return (call.Reply!, call.CallId!);
    }

    /// <summary>The next call of a tool that the agent's own app runs, as that app is handed it.</summary>
    public Task<HostCall> CalledAsync() => fx.CalledAsync(Id);

    /// <summary>Every call it handed to the agent's own app.</summary>
    public IReadOnlyList<HostCall> Handed => fx.Handed(Id);

    /// <summary>The app's answer to a call of its tool.</summary>
    public HarnessError? Answer(HostCall call, ToolResultPost post) => fx.Core.AnswerTool(agent, Id, call.CallId, post);

    public HarnessError? Answer(HostCall call, string text) => Answer(call, new ToolResultPost { Text = text });

    /// <summary>The person answers an ask on this page.</summary>
    public Task ReplyAsync(AcpToldAsk ask, string reply, string? words = null) => Page.Surface.AnswerAsync(ask, reply, CancellationToken.None, words);

    /// <summary>
    /// The turn is told as cut off, with nothing of it: the harness holds it no more, or never held it for this person of this agent.
    /// </summary>
    public async Task IsNotShownAsync()
    {
        var told = await EndedAsync();
        (told.StopReason, told.Reply, told.Calls.Count, told.Messages.Count).Should().Be(("error", "", 0, 1));
    }

    public Task StopAsync() => Page.Surface.StopAsync(Told, CancellationToken.None);

    public ValueTask DisposeAsync() => OwnsPage ? Page.DisposeAsync() : ValueTask.CompletedTask;
}

/// <summary>What the tests read of a turn often.</summary>
internal static class ToldTurns
{
    /// <summary>What the model was given of its one call.</summary>
    public static string Result(this AcpToldTurn turn) => turn.Calls.Should().ContainSingle().Which.Text;

    /// <summary>What the model was given of its one call of <paramref name="tool"/>.</summary>
    public static string Result(this AcpToldTurn turn, string tool) => turn.Calls.Should().ContainSingle(c => c.Tool == tool).Which.Text;

    /// <summary>Its calls that did what they were asked.</summary>
    public static IEnumerable<AcpToldCall> Done(this AcpToldTurn turn) => turn.Calls.Where(c => c.Status == "completed");

    /// <summary>Its calls that failed.</summary>
    public static IEnumerable<AcpToldCall> Failed(this AcpToldTurn turn) => turn.Calls.Where(c => c.Failed);

    /// <summary>All that was told of it, as it was written.</summary>
    public static string Wire(this AcpToldTurn turn) => string.Join('\n', turn.Messages.Select(m => System.Text.Encoding.UTF8.GetString(m.Message.Line)));

    /// <summary>What a call's result is drawn from.</summary>
    public static JsonElement Drawn(this AcpToldCall call) => JsonDocument.Parse(call.Card!).RootElement;

    /// <summary>What the model sent.</summary>
    public static JsonElement Sent(this AcpToldCall call) => JsonDocument.Parse(call.Arguments).RootElement;
}
