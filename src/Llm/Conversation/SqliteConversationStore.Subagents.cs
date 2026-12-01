using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// A conversation's sub-agents: a `subagent` entry of the parent names each child, and a `subagent-report` entry of the
// child says each time its run ended.
public sealed partial class SqliteConversationStore
{
    public Task AddSubagentAsync(string plugin, string parentId, SubagentSpec spec, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), parentId, KindSubagent, spec.CreatedAt,
                JsonSerializer.Serialize(spec, StoreJsonContext.Default.SubagentSpec));
        });

    public Task RecordSubagentReportAsync(
        string plugin, string childId, SubagentReport report, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), childId, KindSubagentReport, report.At,
                JsonSerializer.Serialize(report, StoreJsonContext.Default.SubagentReport));
        });

    public Task<IReadOnlyList<SubagentLink>> ListSubagentsAsync(
        string plugin, string? parentId, string? scopeKey, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListSubagents(Required(plugin), parentId, null, scopeKey));

    public Task<SubagentLink?> FindSubagentAsync(string plugin, string childId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ListSubagents(Required(plugin), null, childId, null).FirstOrDefault());

    public Task<SubagentReport?> GetSubagentReportAsync(string plugin, string childId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT payload FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $cid AND kind = $kind "
                + "ORDER BY id DESC LIMIT 1;";
            cmd.Parameters.AddWithValue("$plugin", Required(plugin));
            cmd.Parameters.AddWithValue("$cid", childId);
            cmd.Parameters.AddWithValue("$kind", KindSubagentReport);
            return cmd.ExecuteScalar() is string payload
                ? JsonSerializer.Deserialize(payload, StoreJsonContext.Default.SubagentReport)
                : null;
        });

    private IReadOnlyList<SubagentLink> ListSubagents(string plugin, string? parentId, string? childId, string? scopeKey)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT conversation_id, payload FROM conversation_entries
            WHERE plugin = $plugin AND kind = $kind
              AND ($parent IS NULL OR conversation_id = $parent)
              AND ($child IS NULL OR json_extract(payload, '$.childKey') = $child)
              AND ($scope IS NULL OR conversation_id LIKE $scope || ':%')
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$kind", KindSubagent);
        cmd.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$child", (object?)childId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$scope", (object?)scopeKey ?? DBNull.Value);

        var links = new List<SubagentLink>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.SubagentSpec) is { } spec)
                links.Add(new SubagentLink(reader.GetString(0), spec));
        return links;
    }
}
