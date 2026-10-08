using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// The memory surface a person reads and prunes for themselves: <c>GET /memories</c>,
/// <c>PUT</c>/<c>DELETE /memories/{key}</c>, the limits, and the <c>/memory</c> command. The claim these
/// hold is that the owner comes from the host's seam, so what a caller sees and what they can change is
/// only ever their own — or, in a shared conversation, the conversation's.
/// </summary>
public sealed class MemoryEndpointTests : IAsyncLifetime
{
    private readonly TestHost _host = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>Writes straight into the store, so a test can set up what is remembered without a turn.</summary>
    private void Remember(string owner, string key, string summary, string body = "") =>
        _host.Services.GetRequiredService<IMemoryStore>()
            .WriteAsync(owner, new MemoryRecord(key, summary, body, DateTimeOffset.UtcNow, owner, "assistant"))
            .GetAwaiter().GetResult();

    private IMemoryStore Store => _host.Services.GetRequiredService<IMemoryStore>();

    [Fact]
    public async Task Memories_RequireACaller()
    {
        var response = await _host.Anonymous().GetAsync("/memories");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Memories_ListsTheCallersOwn()
    {
        var client = _host.As("listing-user");
        Remember("web:listing-user", "preferred-game", "Tests with Factorio.", "Boots fast.");

        var memories = await client.GetFromJsonAsync<MemoryDto[]>("/memories");

        memories.Should().ContainSingle();
        memories![0].Key.Should().Be("preferred-game");
        memories[0].Summary.Should().Be("Tests with Factorio.");
        memories[0].Body.Should().Be("Boots fast.");
        memories[0].WrittenAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task Memories_NeverShowSomebodyElses()
    {
        // The owner comes off the seam, so there is no id a caller could send to reach another person's
        // memory — the listing simply has nothing of theirs in it.
        Remember("web:other-person", "secret", "Something private.");

        var memories = await _host.As("nosy-user").GetFromJsonAsync<MemoryDto[]>("/memories");

        memories.Should().NotBeNull();
        memories!.Should().NotContain(m => m.Summary == "Something private.");
    }

    [Fact]
    public async Task Memories_InASharedConversation_AreTheConversations()
    {
        // A room owns its own memory: speaking into it reads what IT remembers, not what the person
        // asking does.
        Remember("web:room-member", "mine", "Only mine.");
        Remember("room:lounge", "house-rule", "No spoilers.");

        var memories = await _host.As("room-member", room: "lounge").GetFromJsonAsync<MemoryDto[]>("/memories");

        memories!.Select(m => m.Key).Should().BeEquivalentTo(["house-rule"]);
    }

    [Fact]
    public async Task Memories_NothingRemembered_IsAnEmptyList()
    {
        var memories = await _host.As("brand-new-user").GetFromJsonAsync<MemoryDto[]>("/memories");
        memories.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Delete_DropsIt()
    {
        var client = _host.As("pruning-user");
        Remember("web:pruning-user", "stale-note", "No longer true.");

        var response = await client.DeleteAsync("/memories/stale-note");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<MemoryDto[]>("/memories"))!.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_IsIdempotent()
    {
        // Forgetting what is already forgotten is the state the caller asked for, not an error.
        var client = _host.As("idempotent-user");

        (await client.DeleteAsync("/memories/never-existed")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync("/memories/never-existed")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Delete_CannotReachAnotherPersonsMemory()
    {
        Remember("web:victim", "keep-this", "Still true.");

        var response = await _host.As("attacker").DeleteAsync("/memories/keep-this");

        // It answers 204 — the ATTACKER has no such memory, and that is the honest outcome. What matters
        // is that the victim's is untouched: the key never addressed it.
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Store.GetAsync("web:victim", "keep-this")).Should().NotBeNull();
    }

    [Fact]
    public async Task MemoryCommand_ListsWhatIsRemembered()
    {
        var client = _host.As("command-user");
        Remember("web:command-user", "preferred-game", "Tests with Factorio.");

        var response = await client.PostAsJsonAsync("/commands/memory", new CommandRequest(null, null));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("memories").EnumerateArray()
            .Select(m => m.GetProperty("key").GetString())
            .Should().Contain("preferred-game");
        body.GetProperty("message").GetString().Should().Be("Here's what I remember (1).");
    }

    [Fact]
    public async Task MemoryCommand_SaysSoWhenNothingIsRemembered()
    {
        var response = await _host.As("quiet-user").PostAsJsonAsync("/commands/memory", new CommandRequest(null, null));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("message").GetString().Should().Be("I haven't written anything down yet.");
        body.GetProperty("memories").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task MemoryCommand_InARoom_ShowsTheRoomsMemory()
    {
        Remember("room:den", "house-rule", "No spoilers.");

        var response = await _host.As("den-member", room: "den")
            .PostAsJsonAsync("/commands/memory", new CommandRequest("anything"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("memories").EnumerateArray().Select(m => m.GetProperty("key").GetString())
            .Should().BeEquivalentTo(["house-rule"]);
    }

    [Fact]
    public async Task MemoryCommand_InARoomThatKeepsNoMemory_SaysNothingIsRememberedThere()
    {
        _host.Callers.RoomsRemember = false;

        var response = await _host.As("den-member", room: "den")
            .PostAsJsonAsync("/commands/memory", new CommandRequest(null, null));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.GetProperty("message").GetString().Should().Be(
            "Nothing is remembered in a conversation several people share. Only your own chats keep memories.");
        body.GetProperty("memories").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task TheRoutes_WhereTheConversationKeepsNoMemory_TouchNothing()
    {
        _host.Callers.RoomsRemember = false;
        var client = _host.As("den-member", room: "den");

        var listed = await client.GetAsync("/memories");
        var written = await client.PutAsJsonAsync("/memories/house-rule", new MemoryWriteRequest("No spoilers."));
        var dropped = await client.DeleteAsync("/memories/house-rule");

        foreach (var response in new[] { listed, written, dropped })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()
                .Should().Be("Nothing is remembered in this conversation.");
        }

        (await Store.ListAsync("")).Should().BeEmpty("an owner of nobody is a key every such conversation would share");
    }

    // ---- writing one by hand -----------------------------------------------------------------

    [Fact]
    public async Task Write_RequiresACaller()
    {
        var response = await _host.Anonymous().PutAsJsonAsync("/memories/anything", new MemoryWriteRequest("Something."));
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Write_StoresItUnderTheCallersOwnOwner()
    {
        var client = _host.As("writing-user");

        var response = await client.PutAsJsonAsync(
            "/memories/preferred-game", new MemoryWriteRequest("Tests with Factorio.", "Boots fast."));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var written = await response.Content.ReadFromJsonAsync<MemoryDto>();
        written!.Key.Should().Be("preferred-game");
        written.Summary.Should().Be("Tests with Factorio.");
        written.Body.Should().Be("Boots fast.");

        var listed = await client.GetFromJsonAsync<MemoryDto[]>("/memories");
        listed.Should().ContainSingle().Which.Summary.Should().Be("Tests with Factorio.");

        var stored = await Store.GetAsync("web:writing-user", "preferred-game");
        stored.Should().NotBeNull();
        // The host's own consumer name is recorded as the one that made it, and rides the listing.
        stored!.Consumer.Should().Be("assistant");
        listed!.Single().Consumer.Should().Be("assistant");
    }

    [Fact]
    public async Task Write_ByHand_IsSourcedToThePerson()
    {
        // Origin null is what the record reserves for a memory somebody entered themselves, and it is the
        // only thing that lets a surface say why a memory exists.
        var client = _host.As("sourcing-user");
        Remember("web:sourcing-user", "learned-note", "The assistant worked this out.");

        await client.PutAsJsonAsync("/memories/typed-note", new MemoryWriteRequest("I typed this."));

        var listed = (await client.GetFromJsonAsync<MemoryDto[]>("/memories"))!;
        listed.Single(m => m.Key == "typed-note").Source.Should().Be("you");
        listed.Single(m => m.Key == "learned-note").Source.Should().Be("conversation");
    }

    [Fact]
    public async Task Write_SameKeyAgain_SupersedesRatherThanDuplicating()
    {
        var client = _host.As("correcting-user");

        await client.PutAsJsonAsync("/memories/note", new MemoryWriteRequest("First reading."));
        await client.PutAsJsonAsync("/memories/note", new MemoryWriteRequest("Corrected reading."));

        var listed = await client.GetFromJsonAsync<MemoryDto[]>("/memories");
        listed.Should().ContainSingle().Which.Summary.Should().Be("Corrected reading.");
    }

    [Fact]
    public async Task Write_CorrectingOneTheAssistantWrote_MakesItThePersons()
    {
        var client = _host.As("reclaiming-user");
        Remember("web:reclaiming-user", "note", "What the chat concluded.");

        await client.PutAsJsonAsync("/memories/note", new MemoryWriteRequest("What I actually meant."));

        var listed = await client.GetFromJsonAsync<MemoryDto[]>("/memories");
        listed.Should().ContainSingle().Which.Source.Should().Be("you");
    }

    [Fact]
    public async Task Write_KeyIsSanitizedTheSameWayTheListingShowsIt()
    {
        // A key read out of a listing must address the row it was shown, and a key a person typed in
        // their own spelling must land on the same one — or a correction files a near-duplicate.
        var client = _host.As("spelling-user");

        await client.PutAsJsonAsync("/memories/Preferred Game!", new MemoryWriteRequest("First."));
        await client.PutAsJsonAsync("/memories/preferred-game", new MemoryWriteRequest("Second."));

        var listed = await client.GetFromJsonAsync<MemoryDto[]>("/memories");
        listed.Should().ContainSingle().Which.Key.Should().Be("preferred-game");
        listed![0].Summary.Should().Be("Second.");
    }

    [Theory]
    [InlineData("!!!")]
    [InlineData("---")]
    public async Task Write_KeyThatNamesNothing_IsRefused(string key)
    {
        var response = await _host.As("unnameable-user")
            .PutAsJsonAsync("/memories/" + Uri.EscapeDataString(key), new MemoryWriteRequest("Something."));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()
            .Should().Be("A memory needs a name made of letters and numbers.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Write_WithoutASummary_IsRefused(string? summary)
    {
        // The summary is the line every later turn reads. A memory without one is a note that says
        // nothing, injected into every prompt.
        var client = _host.As("blank-user");

        var response = await client.PutAsJsonAsync("/memories/blank", new MemoryWriteRequest(summary));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetFromJsonAsync<MemoryDto[]>("/memories"))!.Should().BeEmpty();
    }

    [Fact]
    public async Task Write_OverlongSummary_IsRefusedNamingTheLimit()
    {
        var client = _host.As("verbose-user");
        var limits = await client.GetFromJsonAsync<MemoryLimitsDto>("/memories/limits");

        var response = await client.PutAsJsonAsync(
            "/memories/long", new MemoryWriteRequest(new string('a', limits!.MaxSummaryLength + 1)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be(
            $"That summary is {limits.MaxSummaryLength + 1} characters and the limit is {limits.MaxSummaryLength}. "
            + "Shorten it to the fact itself and put the detail in the body.");
    }

    [Fact]
    public async Task Write_OverlongBody_IsRefusedNamingTheLimit()
    {
        var client = _host.As("essay-user");
        var limits = await client.GetFromJsonAsync<MemoryLimitsDto>("/memories/limits");

        var response = await client.PutAsJsonAsync("/memories/long-body",
            new MemoryWriteRequest("Fine.", new string('a', limits!.MaxBodyLength + 1)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Contain(limits.MaxBodyLength.ToString());
    }

    [Fact]
    public async Task Write_AtTheCap_RefusesANewOneAndStillAcceptsACorrection()
    {
        // The two halves of the cap are one test because they are one rule: the count is what is capped,
        // and a rewrite adds nothing to it. Refusing the correction would leave somebody full and unable
        // to fix a memory that is wrong.
        var client = _host.As("full-user");
        var limits = (await client.GetFromJsonAsync<MemoryLimitsDto>("/memories/limits"))!;

        for (var i = 0; i < limits.MaxPerOwner; i++)
            Remember("web:full-user", "note-" + i, "Note " + i);

        var overflow = await client.PutAsJsonAsync("/memories/one-too-many", new MemoryWriteRequest("Would be the next one."));
        overflow.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var refusal = await overflow.Content.ReadFromJsonAsync<JsonElement>();
        refusal.GetProperty("error").GetString().Should().Contain(limits.MaxPerOwner.ToString());

        var correction = await client.PutAsJsonAsync("/memories/note-0", new MemoryWriteRequest("Corrected at the cap."));
        correction.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Write_CannotReachAnotherPersonsMemory()
    {
        Remember("web:write-victim", "keep-this", "Still true.");

        var response = await _host.As("write-attacker")
            .PutAsJsonAsync("/memories/keep-this", new MemoryWriteRequest("Overwritten."));

        // It succeeds — for the ATTACKER, who now has a memory of their own by that name. The victim's is
        // untouched, because the key never addressed it.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Store.GetAsync("web:write-victim", "keep-this"))!.Summary.Should().Be("Still true.");
    }

    [Fact]
    public async Task Limits_DescribeTheHost()
    {
        var limits = await _host.As("limits-user").GetFromJsonAsync<MemoryLimitsDto>("/memories/limits");

        limits!.MaxPerOwner.Should().BePositive();
        limits.MaxSummaryLength.Should().BePositive();
        limits.MaxBodyLength.Should().BeGreaterThan(limits.MaxSummaryLength);
    }
}
