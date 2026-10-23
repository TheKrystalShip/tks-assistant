using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The three memory tools as the model meets them: what they store, and — mostly — how they refuse.
/// Every refusal here has to name what to do instead, because a refusal that does not gets the
/// identical call re-sent.
/// </summary>
public sealed class MemoryToolTests
{
    private static readonly MemoryToolNames Names = new("remember", "forget", "recall");

    private const string Plugin = "kgsm";

    private readonly InMemoryMemoryStore _memories = new(maxPerPerson: 3);

    private MemoryTools Tools => new(_memories, new MemoryOptions { MaxPerOwner = 3, MaxSummaryLength = 200 }, Plugin);

    // The in-memory store completes every call before it returns, so a test can read the answer directly.
    private string Remember(params (string Key, string? Value)[] args) =>
        Tools.RememberAsync(Call("remember", args), Names).GetAwaiter().GetResult().Summary;

    private string Forget(params (string Key, string? Value)[] args) =>
        Tools.ForgetAsync(Call("forget", args), Names).GetAwaiter().GetResult().Summary;

    private string Recall(params (string Key, string? Value)[] args) =>
        Tools.RecallAsync(Call("recall", args), Names).GetAwaiter().GetResult().Summary;

    private static LlmToolCall Call(string name, (string Key, string? Value)[] args) =>
        LlmToolCall.Create(new Tool(name), args.ToDictionary(p => p.Key, p => p.Value));

    // ── writing ──────────────────────────────────────────────────────────────

    [Fact]
    public void Remember_StoresItAgainstTheTurnsOwner()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        var reply = Remember(("key", "Preferred test game"), ("summary", "Tests with Factorio."), ("body", "Detail."));

        reply.Should().Be(
            "Remembered, under the key 'preferred-test-game': Tests with Factorio.\n"
            + "It will be there at the start of every later conversation with this person. "
            + "Write it again under the same key to correct it, or forget to drop it.");
        var stored = _memories.Get("web:alice", "preferred-test-game");
        stored.Should().NotBeNull();
        stored!.Summary.Should().Be("Tests with Factorio.");
        stored.Body.Should().Be("Detail.");
        stored.Origin.Should().Be("web:alice", "a memory the model wrote is sourced to a conversation");
    }

    [Fact]
    public void Remember_SameKeyAgain_Corrects()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        Remember(("key", "game"), ("summary", "Factorio."));
        Remember(("key", "game"), ("summary", "Terraria now."));

        _memories.List("web:alice").Should().ContainSingle().Which.Summary.Should().Be("Terraria now.");
    }

    [Fact]
    public void Remember_WithNoOwner_RefusesAndOffersNothing()
    {
        // No MemoryOwner scope: a turn whose conversation resolved to no owner.
        var reply = Remember(("key", "game"), ("summary", "Factorio."));

        reply.Should().StartWith("Error:");
        reply.Should().Contain("no memory");
        // It must tell the model not to promise remembering, or the reply offers what cannot happen.
        reply.Should().Contain("do not offer to remember");
        _memories.Count("web:alice").Should().Be(0);
    }

    [Fact]
    public void Remember_WithoutAKey_SaysWhatAKeyIs()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        var reply = Remember(("summary", "Tests with Factorio."));

        reply.Should().StartWith("Error: remember needs a 'key'");
    }

    [Fact]
    public void Remember_WithoutASummary_SaysWhatASummaryIs()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        var reply = Remember(("key", "game"));

        reply.Should().StartWith("Error: remember needs a 'summary'");
    }

    [Fact]
    public void Remember_OversizedSummary_IsRefusedRatherThanTruncated()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        var reply = Remember(("key", "game"), ("summary", new string('x', 400)));

        // Truncating would store something the model believes it wrote and did not.
        reply.Should().StartWith("Error:");
        reply.Should().Contain("200");
        _memories.Get("web:alice", "game").Should().BeNull();
    }

    [Fact]
    public void Remember_AtTheCap_RefusesAndNamesTheWayOut()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember(("key", "one"), ("summary", "One."));
        Remember(("key", "two"), ("summary", "Two."));
        Remember(("key", "three"), ("summary", "Three."));

        var reply = Remember(("key", "four"), ("summary", "Four."));

        reply.Should().StartWith("Error:");
        reply.Should().Contain("3");
        // The refusal has to name the action that clears the way, in the deployment's own name for it.
        reply.Should().Contain("Use forget on one");
        _memories.Get("web:alice", "one").Should().NotBeNull("nothing is evicted to make room");
    }

    // ── forgetting ───────────────────────────────────────────────────────────

    [Fact]
    public void Forget_DropsIt()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember(("key", "game"), ("summary", "Factorio."));

        var reply = Forget(("key", "game"));

        reply.Should().Be("Forgotten: 'game' is no longer remembered about this person.");
        _memories.Get("web:alice", "game").Should().BeNull();
    }

    [Fact]
    public void Forget_UnknownKey_ListsWhatDoesExist()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember(("key", "preferred-game"), ("summary", "Factorio."));

        var reply = Forget(("key", "nonsense"));

        // Naming the keys that exist is what stops the model re-sending the same wrong key.
        reply.Should().Be("There is no memory called 'nonsense'. What is remembered: 'preferred-game'.");
    }

    // ── the card a surface reads ─────────────────────────────────────────────

    private static System.Text.Json.JsonElement CardOf(ToolOutput output)
    {
        output.Data.Should().NotBeNull("a change to the person's memory carries a card for the surface");
        return output.Data!.Value;
    }

    [Fact]
    public void Remember_CarriesTheMemoryWritten()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        var card = CardOf(Tools.RememberAsync(Call("remember", [("key", "Game"), ("summary", "Tests with Factorio.")]), Names).GetAwaiter().GetResult());

        card.GetProperty("kind").GetString().Should().Be("memory");
        card.GetProperty("action").GetString().Should().Be("remembered");
        card.GetProperty("key").GetString().Should().Be("game");
        card.GetProperty("summary").GetString().Should().Be("Tests with Factorio.");
    }

    [Fact]
    public void Forget_CarriesTheLineThatWasForgotten()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember(("key", "game"), ("summary", "Tests with Factorio."));

        var card = CardOf(Tools.ForgetAsync(Call("forget", [("key", "game")]), Names).GetAwaiter().GetResult());

        card.GetProperty("action").GetString().Should().Be("forgotten");
        card.GetProperty("summary").GetString().Should().Be("Tests with Factorio.");
    }

    [Fact]
    public void A_RefusedWrite_CarriesNoCard()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");

        Tools.RememberAsync(Call("remember", [("key", "game")]), Names).GetAwaiter().GetResult().Data.Should().BeNull();
        Tools.ForgetAsync(Call("forget", [("key", "nothing")]), Names).GetAwaiter().GetResult().Data.Should().BeNull();
    }

    // ── recalling ────────────────────────────────────────────────────────────

    [Fact]
    public void Recall_ReadsTheBody_AndDatesIt()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Remember(("key", "game"), ("summary", "Tests with Factorio."), ("body", "Because it boots fast."));

        var reply = Recall(("key", "game"));

        reply.Should().Contain("Because it boots fast.");
        // Dated, so a memory that has gone stale is at least visibly old.
        reply.Should().MatchRegex(@"^'game' \(written \d{4}-\d{2}-\d{2} \d{2}:\d{2} [+-]\d{2}:\d{2}\): Tests with Factorio\.");
    }

    [Fact]
    public void Recall_NothingRemembered_SaysSo()
    {
        using var _ = MemoryOwner.BeginTurn("web:alice");
        Recall(("key", "game")).Should().Be("Nothing is remembered about this person yet.");
    }

    [Fact]
    public void OneOwnersMemoryIsNeverAnothers()
    {
        using (var _ = MemoryOwner.BeginTurn("web:alice"))
            Remember(("key", "game"), ("summary", "Alice's."));

        using (var _ = MemoryOwner.BeginTurn("web:bob"))
            Recall(("key", "game")).Should().NotContain("Alice's.");
    }

    [Fact]
    public void AMemoryTheToolWrites_RecordsThePluginItRunsFor()
    {
        using var _ = MemoryOwner.BeginTurn("sub-1");

        Remember(("key", "game"), ("summary", "Factorio."));

        _memories.Get("sub-1", "game")!.Plugin.Should().Be(Plugin);
    }

    [Fact]
    public async Task AMemoryAnotherPluginWrote_IsRecalled_AndSaysWhoseItWas()
    {
        await _memories.WriteAsync("sub-1",
            new MemoryRecord("subs", "Wants subtitles on.", "", DateTimeOffset.UtcNow, null, "moviebot"));
        using var _ = MemoryOwner.BeginTurn("sub-1");

        Recall(("key", "subs")).Should().Contain("Wants subtitles on.").And.Contain(" via moviebot):");
        Remember(("key", "game"), ("summary", "Factorio."));
        Recall(("key", "game")).Should().NotContain("via");
    }

    [Fact]
    public void ARoomOwnsItsOwnMemory()
    {
        using (var _ = MemoryOwner.BeginTurn(MemoryScope.OwnerOf("room:g1-v42")))
            Remember(("key", "rules"), ("summary", "No pinging at night."));

        _memories.Get("room:g1-v42", "rules").Should().NotBeNull();
        _memories.Count("web:alice").Should().Be(0);
    }
}
