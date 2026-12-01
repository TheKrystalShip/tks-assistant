using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// A conversation's memory reviews: one `review` entry for each, written whether the review wrote anything or not.
public sealed partial class SqliteConversationStore
{
    public Task RecordMemoryReviewAsync(
        string plugin, string conversationId, MemoryReviewRecord review, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindReview, review.At,
                JsonSerializer.Serialize(
                    new MemoryReviewPayload(review.Remembered, review.Forgotten), StoreJsonContext.Default.MemoryReviewPayload));
        });

    public Task<IReadOnlyList<MemoryReviewRecord>> ListMemoryReviewsAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListMemoryReviews(Required(plugin), conversationId));

    public Task<int> CountAttendedTurnsSinceReviewAsync(
        string plugin, string conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => CountAttendedTurnsSinceReview(Required(plugin), conversationId));

    private IReadOnlyList<MemoryReviewRecord> ListMemoryReviews(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT created_at, payload FROM conversation_entries
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $review
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$review", KindReview);

        var reviews = new List<MemoryReviewRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.MemoryReviewPayload) is { } stored
                && DateTimeOffset.TryParse(reader.GetString(0), out var at))
                reviews.Add(new MemoryReviewRecord(at, stored.Remembered, stored.Forgotten));
        }

        return reviews;
    }

    private int CountAttendedTurnsSinceReview(string plugin, string conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
            SELECT COUNT(*) FROM conversation_entries c
            WHERE plugin = $plugin AND conversation_id = $cid AND kind = $turn
              AND json_extract(payload, '$.outcome') = 'ok'
              AND json_extract(payload, '$.unattended') IS NULL
              AND {NotRewoundSql("c")}
              AND id > COALESCE(
                  (SELECT MAX(id) FROM conversation_entries
                   WHERE plugin = $plugin AND conversation_id = $cid AND kind = $review), 0);
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$turn", KindTurn);
        cmd.Parameters.AddWithValue("$review", KindReview);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
