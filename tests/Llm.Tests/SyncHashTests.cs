using FluentAssertions;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// An entry's name is a SHA-256 over its tag and columns, each column a 4-byte big-endian length and its UTF-8 bytes
/// and an absent column the length 0xFFFFFFFF. The vectors were worked out independently of the code, so a change of
/// the encoding fails here rather than quietly renaming every entry on one side.
/// </summary>
public sealed class SyncHashTests
{
    private const string At = "2026-11-25T10:00:00.0000000+00:00";

    [Fact]
    public void A_conversation_entry_hashes_to_the_pinned_vector()
    {
        SyncHash.Conversation("pocket", "c1", "turn", At, "{\"a\":1}", null)
            .Should().Be("e9d8693300fd786d94cdd5ba72af07eafcc263219e945ecd646b41ebb5850e10");
    }

    [Fact]
    public void A_replay_point_and_non_ascii_text_hash_to_the_pinned_vector()
    {
        SyncHash.Conversation("pocket", "c1", "checkpoint", At, "summary héllo", "abc")
            .Should().Be("f67c6dd303a328e1fe4df7728ec215e21e6fe5459b1ed30901d94459e9218596");
    }

    [Fact]
    public void Every_store_hashes_to_its_pinned_vector()
    {
        SyncHash.Memory("pocket", "likes-tea", "write", At, "{\"summary\":\"Likes tea\"}")
            .Should().Be("90103174cb4d27bab79b6160d1448c1e422ddb475d6326b23d5e7848186691be");
        SyncHash.Profile("pocket", "fact", "name", "write", At, "{\"value\":\"Ana\"}")
            .Should().Be("feafc0e31a6cd0d0d83183b5517d990f67fe19a5655787c828ee9e4e02d9c1bc");
        SyncHash.Approval("pocket", "bash", "git *", "granted", At)
            .Should().Be("05cfb8d43cb9bda82cb6e6e842a9ac0b79874b766b088cb368128cc536bba749");
        SyncHash.Attachment("pocket", "a_1")
            .Should().Be("582494d14c17da35506f42ba259441fe2d1dd73c39c5dd5852d49cb18215006f");
    }

    [Fact]
    public void An_absent_column_is_not_an_empty_one_and_a_boundary_is_not_a_join()
    {
        SyncHash.Of("t", null).Should().NotBe(SyncHash.Of("t", ""));
        SyncHash.Of("t", "ab", "c").Should().NotBe(SyncHash.Of("t", "a", "bc"));
        SyncHash.Memory("p", "k", "write", At, "x").Should().NotBe(SyncHash.Profile("p", "k", "write", At, "x", ""));
    }
}
