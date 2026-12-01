using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// A conversation's schedules: a `schedule` entry made, a `schedule-removed` entry taken back, and a `schedule-run`
// entry for what came of each due time. A schedule's state is the fold of its entries in order.
public sealed partial class SqliteConversationStore
{
    public Task AddScheduleAsync(string plugin, string conversationId, ScheduleSpec schedule, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindSchedule, schedule.CreatedAt,
                JsonSerializer.Serialize(schedule, StoreJsonContext.Default.ScheduleSpec));
        });

    public Task RemoveScheduleAsync(
        string plugin, string conversationId, string scheduleId, string by, DateTimeOffset at,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindScheduleRemoved, at,
                JsonSerializer.Serialize(new ScheduleRemovedPayload(scheduleId, by), StoreJsonContext.Default.ScheduleRemovedPayload));
        });

    public Task RecordScheduleRunAsync(string plugin, string conversationId, ScheduleRun run, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindScheduleRun, run.At,
                JsonSerializer.Serialize(run, StoreJsonContext.Default.ScheduleRun));
        });

    public Task<IReadOnlyList<ScheduleState>> ListSchedulesAsync(
        string? plugin, string? conversationId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListSchedules(plugin, conversationId));

    private IReadOnlyList<ScheduleState> ListSchedules(string? plugin, string? conversationId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT plugin, conversation_id, kind, created_at, payload FROM conversation_entries
            WHERE kind IN ('schedule', 'schedule-removed', 'schedule-run')
              AND ($plugin IS NULL OR plugin = $plugin)
              AND ($cid IS NULL OR conversation_id = $cid)
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", (object?)plugin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cid", (object?)conversationId ?? DBNull.Value);

        var made = new List<(string Plugin, string Key, ScheduleSpec Spec)>();
        var removed = new Dictionary<(string, string, string), (DateTimeOffset At, string By)>();
        var runs = new Dictionary<(string, string, string), List<ScheduleRun>>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var owner = reader.GetString(0);
            var key = reader.GetString(1);
            var kind = reader.GetString(2);
            var payload = reader.GetString(4);
            switch (kind)
            {
                case KindSchedule when JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ScheduleSpec) is { } spec:
                    made.Add((owner, key, spec));
                    break;
                case KindScheduleRemoved when JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ScheduleRemovedPayload) is { } gone:
                    removed.TryAdd((owner, key, gone.ScheduleId), (DateTimeOffset.Parse(reader.GetString(3)), gone.By));
                    break;
                case KindScheduleRun when JsonSerializer.Deserialize(payload, StoreJsonContext.Default.ScheduleRun) is { } run:
                    if (!runs.TryGetValue((owner, key, run.ScheduleId), out var list))
                        runs[(owner, key, run.ScheduleId)] = list = [];
                    list.Add(run);
                    break;
            }
        }

        return
        [
            .. made.Select(m =>
            {
                var gone = removed.TryGetValue((m.Plugin, m.Key, m.Spec.Id), out var r) ? r : ((DateTimeOffset At, string By)?)null;
                return new ScheduleState(
                    m.Plugin, m.Key, m.Spec, gone?.At, gone?.By,
                    runs.TryGetValue((m.Plugin, m.Key, m.Spec.Id), out var list) ? list : []);
            }),
        ];
    }
}
