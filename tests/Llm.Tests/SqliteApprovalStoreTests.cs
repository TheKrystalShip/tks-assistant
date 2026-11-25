using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <see cref="SqliteApprovalStore"/> over a throwaway database: approvals as a log of grants and removals with the
/// newest entry per key standing, ids that follow the key, and a file holding the row table carried into the log.
/// </summary>
public sealed class SqliteApprovalStoreTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"approval-store-{Guid.NewGuid():N}.db");

    private SqliteApprovalStore Create() => new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task AGrantIsListed_AndSavingItAgainKeepsTheOneHeld()
    {
        var store = Create();
        var first = await store.SaveAsync("kgsm", "alice", "server_action", "valheim", "Stop valheim", T0);
        var again = await store.SaveAsync("kgsm", "alice", "server_action", "valheim", "Stop it", T0.AddMinutes(5));

        again.Should().Be(first);
        (await store.ListAsync("kgsm", "alice")).Should().Equal(first);
        Scalar("SELECT COUNT(*) FROM approval_entries").Should().Be(1);
    }

    [Fact]
    public async Task RemovingByIdAppendsAnEntry_AndGrantingAgainStandsAsANewGrant()
    {
        var store = Create();
        var granted = await store.SaveAsync("kgsm", "alice", "server_action", "valheim", "Stop valheim", T0);

        (await store.RemoveAsync("kgsm", "alice", granted.Id)).Should().BeTrue();
        (await store.RemoveAsync("kgsm", "alice", granted.Id)).Should().BeFalse();
        (await store.ListAsync("kgsm", "alice")).Should().BeEmpty();
        Scalar("SELECT COUNT(*) FROM approval_entries").Should().Be(2);

        // The removal is stamped by the store's clock, so a grant that stands over it is stamped after it.
        var later = DateTimeOffset.UtcNow.AddHours(1);
        var regranted = await store.SaveAsync("kgsm", "alice", "server_action", "valheim", "Stop valheim again", later);
        regranted.Id.Should().Be(granted.Id);
        (await store.ListAsync("kgsm", "alice")).Should().ContainSingle()
            .Which.Should().Match<TheKrystalShip.Llm.Models.Approval>(a => a.Title == "Stop valheim again" && a.CreatedAt == later);
        Scalar("SELECT COUNT(*) FROM approval_entries").Should().Be(3);
    }

    [Fact]
    public async Task IdsFollowTheKey_NotThePerson_AndAreScopedToThePersonAndPlugin()
    {
        var store = Create();
        var a = await store.SaveAsync("kgsm", "alice", "server_action", "valheim", "t", T0);
        var b = await store.SaveAsync("kgsm", "bob", "server_action", "valheim", "t", T0);
        var c = await store.SaveAsync("kgsm", "alice", "server_action", "factorio", "t", T0.AddMinutes(1));

        b.Id.Should().Be(a.Id);
        c.Id.Should().NotBe(a.Id);
        (await store.ListAsync("kgsm", "alice")).Select(x => x.Pattern).Should().Equal("factorio", "valheim");

        (await store.RemoveAsync("other", "alice", a.Id)).Should().BeFalse();
        (await store.RemoveAsync("kgsm", "carol", a.Id)).Should().BeFalse();
        (await store.RemoveAsync("kgsm", "alice", a.Id)).Should().BeTrue();
        (await store.ListAsync("kgsm", "bob")).Should().ContainSingle();
        (await store.ListAsync("kgsm", "alice")).Should().ContainSingle().Which.Pattern.Should().Be("factorio");
    }

    [Fact]
    public async Task AFileHoldingTheRowTableIsCarriedIntoTheLogOnce()
    {
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                PRAGMA user_version = 2;
                CREATE TABLE permission_approvals (
                    id TEXT PRIMARY KEY, plugin TEXT NOT NULL, person TEXT NOT NULL, permission TEXT NOT NULL,
                    pattern TEXT NOT NULL, title TEXT NOT NULL, created_at TEXT NOT NULL,
                    UNIQUE (plugin, person, permission, pattern));
                INSERT INTO permission_approvals VALUES
                    ('apr_old1', 'kgsm', 'alice', 'server_action', 'valheim', 'Stop valheim', '2026-01-01T12:00:00.0000000+00:00'),
                    ('apr_old2', 'moviebot', 'alice', 'download', '*', 'Download', '2026-02-01T12:00:00.0000000+00:00');
                """;
            cmd.ExecuteNonQuery();
        }

        var store = Create();
        var kgsm = (await store.ListAsync("kgsm", "alice")).Should().ContainSingle().Subject;
        kgsm.Should().Match<TheKrystalShip.Llm.Models.Approval>(a =>
            a.Permission == "server_action" && a.Pattern == "valheim" && a.Title == "Stop valheim" && a.CreatedAt == T0);
        (await store.ListAsync("moviebot", "alice")).Should().ContainSingle();
        Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'permission_approvals'").Should().Be(0);
        Scalar("SELECT COUNT(*) FROM approval_entries WHERE kind = 'granted'").Should().Be(2);

        var reopened = Create();
        (await reopened.ListAsync("kgsm", "alice")).Should().Equal(kgsm);
        Scalar("SELECT COUNT(*) FROM approval_entries").Should().Be(2);

        (await reopened.RemoveAsync("kgsm", "alice", kgsm.Id)).Should().BeTrue();
        (await reopened.ListAsync("kgsm", "alice")).Should().BeEmpty();
    }
}
