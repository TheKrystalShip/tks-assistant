using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The pictures the harness draws: kept per plugin, person and conversation, undecided until the person
/// keeps one, deleted at once on a discard and removed when nobody decided in time.
/// </summary>
public sealed class SqliteImageStoreTests : IDisposable
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private const string Plugin = "kgsm";
    private static readonly DateTimeOffset Drawn = new(2026, 10, 9, 14, 3, 0, TimeSpan.Zero);

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"images-{Guid.NewGuid():N}.db");

    private IImageStore Open() => new SqliteImageStore(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static Task Save(IImageStore store, string id, string owner = Alice, string conversation = "alice:c1", DateTimeOffset? at = null, string plugin = Plugin) =>
        store.SaveAsync(plugin, owner, conversation, id, $$"""{"prompt":"{{id}}"}""", "image/png", [1, 2, (byte)id.Length], at ?? Drawn);

    [Fact]
    public async Task APicture_IsKeptUndecided_WithItsJobAndItsBytes()
    {
        var store = Open();
        await Save(store, "img_1");

        var held = (await store.GetAsync(Plugin, "img_1"))!;

        held.State.Should().Be(ImageDecisions.Undecided);
        (held.Owner, held.ConversationId, held.MimeType, held.Size).Should().Be((Alice, "alice:c1", "image/png", 3L));
        held.CreatedAt.Should().Be(Drawn);
        held.Job.Should().Be("""{"prompt":"img_1"}""");
        held.Bytes.Should().Equal(1, 2, 5);
    }

    [Fact]
    public async Task APictureSurvivesReopeningTheStore()
    {
        await Save(Open(), "img_1");

        var held = (await Open().GetAsync(Plugin, "img_1"))!;

        held.Bytes.Should().Equal(1, 2, 5);
    }

    [Fact]
    public async Task AnUnknownPicture_IsNull_AndAnotherPluginsIsNotVisible()
    {
        var store = Open();
        await Save(store, "img_1");

        (await store.GetAsync(Plugin, "img_2")).Should().BeNull();
        (await store.GetAsync("movies", "img_1")).Should().BeNull();
    }

    [Fact]
    public async Task AList_IsOneConversationsOfOnePerson_OldestFirst()
    {
        var store = Open();
        await Save(store, "img_b", at: Drawn.AddMinutes(2));
        await Save(store, "img_a", at: Drawn.AddMinutes(1));
        await Save(store, "img_other", conversation: "alice:c2");
        await Save(store, "img_bobs", owner: Bob, conversation: "bob:c1");
        await Save(store, "img_movies", plugin: "movies");

        var listed = await store.ListAsync(Plugin, Alice, "alice:c1");

        listed.Select(i => i.Id).Should().Equal("img_a", "img_b");
    }

    [Fact]
    public async Task Keeping_IsTheOwnersAlone_AndIsIdempotent()
    {
        var store = Open();
        await Save(store, "img_1");

        (await store.KeepAsync(Plugin, Bob, "img_1")).Should().BeFalse();
        (await store.KeepAsync("movies", Alice, "img_1")).Should().BeFalse();
        (await store.GetAsync(Plugin, "img_1"))!.State.Should().Be(ImageDecisions.Undecided);

        (await store.KeepAsync(Plugin, Alice, "img_1")).Should().BeTrue();
        (await store.KeepAsync(Plugin, Alice, "img_1")).Should().BeTrue();
        (await store.GetAsync(Plugin, "img_1"))!.State.Should().Be(ImageDecisions.Kept);
        (await store.KeepAsync(Plugin, Alice, "img_missing")).Should().BeFalse();
    }

    [Fact]
    public async Task Discarding_DeletesAtOnce_KeptOrNot_AndIsTheOwnersAlone()
    {
        var store = Open();
        await Save(store, "img_1");
        await Save(store, "img_2");
        await store.KeepAsync(Plugin, Alice, "img_2");

        (await store.DiscardAsync(Plugin, Bob, "img_1")).Should().BeFalse();
        (await store.DiscardAsync(Plugin, Alice, "img_1")).Should().BeTrue();
        (await store.DiscardAsync(Plugin, Alice, "img_2")).Should().BeTrue();

        (await store.GetAsync(Plugin, "img_1")).Should().BeNull();
        (await store.GetAsync(Plugin, "img_2")).Should().BeNull();
        (await store.DiscardAsync(Plugin, Alice, "img_1")).Should().BeFalse();
    }

    [Fact]
    public async Task TheSweep_RemovesTheUndecidedDrawnBeforeTheInstant_AndNamesThem_AndNeverAKeptOne()
    {
        var store = Open();
        await Save(store, "img_old", at: Drawn);
        await Save(store, "img_kept", at: Drawn);
        await Save(store, "img_new", at: Drawn.AddDays(10), conversation: "alice:c2");
        await Save(store, "img_bobs", owner: Bob, conversation: "bob:c1", at: Drawn);
        await store.KeepAsync(Plugin, Alice, "img_kept");

        var removed = await store.RemoveUndecidedBeforeAsync(Drawn.AddDays(1));

        removed.Should().BeEquivalentTo(
        [
            new RemovedImage(Plugin, Alice, "alice:c1", "img_old"),
            new RemovedImage(Plugin, Bob, "bob:c1", "img_bobs"),
        ]);
        (await store.GetAsync(Plugin, "img_old")).Should().BeNull();
        (await store.GetAsync(Plugin, "img_kept")).Should().NotBeNull("the person kept it");
        (await store.GetAsync(Plugin, "img_new")).Should().NotBeNull("it is not yet old enough");
        (await store.RemoveUndecidedBeforeAsync(Drawn.AddDays(1))).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSweepsInstant_IsExclusive()
    {
        var store = Open();
        await Save(store, "img_1", at: Drawn);

        (await store.RemoveUndecidedBeforeAsync(Drawn)).Should().BeEmpty("a picture drawn at the instant is not before it");
        (await store.RemoveUndecidedBeforeAsync(Drawn.AddTicks(1))).Should().ContainSingle();
    }

    [Fact]
    public async Task ASharedFile_HoldsConversationsAttachmentsAndPicturesTogether()
    {
        var conversations = new SqliteConversationStore(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));
        var images = Open();

        await conversations.SaveAsync(Plugin, Alice, new TurnAttachment { Id = "a", Kind = TurnAttachment.Image, Name = "n.png", MimeType = "image/png", Size = 1 }, [9]);
        await Save(images, "img_1");

        (await conversations.GetAsync(Plugin, "a"))!.Bytes.Should().Equal(9);
        (await images.GetAsync(Plugin, "img_1"))!.Bytes.Should().Equal(1, 2, 5);
    }
}
