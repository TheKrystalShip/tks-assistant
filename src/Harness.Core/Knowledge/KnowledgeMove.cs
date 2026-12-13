using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// Moves a database's confirmed knowledge sections into documents of each agent's folder, once (a mark in the harness's
/// database records that it ran): a folder for each subject and one document for each source and kind of notes
/// (<see cref="KnowledgeDocuments"/>), with its labels and attribution set through the engine. The sections are removed from
/// the store as their document is written; drafts stay. The tables of the earlier per-person index of agents' mounts, if
/// the database still holds them, are dropped in the same run.
/// </summary>
internal static class KnowledgeMove
{
    private const string Agent = "@harness";
    private const string Path = "knowledge-move";

    public static void Run(string databasePath, IMemoryStore memories, AgentKnowledge knowledge, KnowledgeMarks marks, ILogger logger)
    {
        if (marks.Of(Agent, "", KnowledgeMarkKinds.Moved).ContainsKey(Path))
            return;

        DropMountTables(databasePath);
        var documents = 0;
        foreach (var (person, agent) in memories.OwnersAsync().GetAwaiter().GetResult())
        {
            if (!MemoryOwners.IsKnowledge(person))
                continue;
            var confirmed = memories.ListAsync(person, agent).GetAwaiter().GetResult().Where(m => m.Knowledge is { Draft: false }).ToList();
            if (confirmed.Count > 0)
                documents += MoveAgentAsync(agent, confirmed, memories, knowledge).GetAwaiter().GetResult();
        }

        marks.Set(Agent, "", Path, KnowledgeMarkKinds.Moved, "harness", DateTimeOffset.UtcNow);
        if (documents > 0)
            logger.LogInformation("The confirmed knowledge moved into documents of the agents' folders: {Documents} documents", documents);
    }

    private static async Task<int> MoveAgentAsync(string agent, List<MemoryRecord> confirmed, IMemoryStore memories, AgentKnowledge knowledge)
    {
        var count = 0;
        foreach (var document in KnowledgeDocuments.Of(confirmed.Select(KnowledgeBook.SectionOf)))
        {
            var written = await knowledge.PutDocumentAsync(agent, document, createFolder: true, CancellationToken.None);
            if (written.Refusal is not null)
                continue;
            foreach (var key in document.Keys)
                await memories.ForgetAsync(MemoryOwners.Knowledge, agent, key);
            count++;
        }

        return count;
    }

    // The tables the harness kept the per-person index of agents' mounts in.
    private static void DropMountTables(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 5 }.ToString());
        connection.Open();
        using var drop = connection.CreateCommand();
        drop.CommandText = """
            DROP TABLE IF EXISTS file_index_search;
            DROP TABLE IF EXISTS file_index_vectors;
            DROP TABLE IF EXISTS file_index_state;
            DROP TABLE IF EXISTS file_index;
            DROP TABLE IF EXISTS harness_mount_index;
            """;
        drop.ExecuteNonQuery();
    }
}
