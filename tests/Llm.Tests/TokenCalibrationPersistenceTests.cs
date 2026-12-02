using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The learned token ratio outlives the process that learned it, for the model it was learned for.</summary>
public sealed class TokenCalibrationPersistenceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"calibration-{Guid.NewGuid():N}.db");

    // A fresh store and calibration over the same file: what a restarted process builds.
    private TokenCalibration Start(string model = "gemma-a")
    {
        var store = new SqliteCalibrationStore(
            Options.Create(new ConversationOptions { DatabasePath = _dbPath }), NullLogger<SqliteCalibrationStore>.Instance);
        return new TokenCalibration(
            Options.Create(new ContextOptions()), store, Options.Create(new LlmBackendOptions { Model = model }));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    [Fact]
    public void ALearnedRatio_IsUsedByAFreshInstanceOverTheSameStore()
    {
        Start().Observe("chat", characters: 4000, promptTokens: 1000);

        var restarted = Start();

        restarted.CharsPerToken("chat").Should().Be(4.0);
        restarted.CharsPerToken("other").Should().Be(3.0);
    }

    [Fact]
    public void AnotherModel_StartsFromTheDefault_AndItsOwnRatioReplacesTheFirst()
    {
        Start("gemma-a").Observe("chat", 4000, 1000);

        var other = Start("gemma-b");
        other.CharsPerToken("chat").Should().Be(3.0);

        other.Observe("chat", 5000, 1000);

        Start("gemma-b").CharsPerToken("chat").Should().Be(5.0);
        Start("gemma-a").CharsPerToken("chat").Should().Be(3.0);
    }

    [Fact]
    public void ARatioThatMovedLittle_IsNotWrittenAgain()
    {
        var calibration = Start();
        calibration.Observe("chat", 4000, 1000);
        calibration.Observe("chat", 4020, 1000);

        Start().CharsPerToken("chat").Should().Be(4.0);
    }

    [Fact]
    public void ARatioThatMovedMuch_IsWrittenAgain()
    {
        var calibration = Start();
        calibration.Observe("chat", 4000, 1000);
        calibration.Observe("chat", 6000, 1000);

        Start().CharsPerToken("chat").Should().Be(calibration.CharsPerToken("chat"));
        Start().CharsPerToken("chat").Should().BeGreaterThan(4.0);
    }
}
