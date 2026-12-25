using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Subagents;

namespace TheKrystalShip.Harness.Turns;

/// <summary>A wait of sub-agents' reports in a conversation's inbox, and when it ends whatever the other sub-agents do.</summary>
internal readonly record struct ReportWait(string Plugin, string ConversationKey, DateTimeOffset Until);

/// <summary>
/// The reports of a conversation's inbox that one turn tells: those of its sub-agents, which wait for one another, and the
/// ends of its background commands, which wait for nothing. Reports are told together with those of the same kind and the same
/// <see cref="InputSource.Attended"/>, which decides the permission rules their turn runs under.
/// </summary>
internal static class WaitingReports
{
    /// <summary>
    /// The longest a sub-agent's report waits for the conversation's other sub-agents, from the first that waits.
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

    /// <summary>Whether the row is told with others like it.</summary>
    public static bool Joins(InboxRow row) => row.Source is { Kind: InputSources.SubagentReport or InputSources.Shell };

    /// <summary>Whether the row is a sub-agent's report.</summary>
    public static bool IsSubagents(InboxRow row) => row.Source is { Kind: InputSources.SubagentReport };

    /// <summary>The rows of <paramref name="inbox"/> one turn tells with <paramref name="row"/>, itself among them, oldest first.</summary>
    public static IReadOnlyList<InboxRow> With(InboxRow row, IEnumerable<InboxRow> inbox) =>
        Joins(row) ? [.. inbox.Where(r => r.Id == row.Id || r.Delivery == InputDeliveries.Queue && Alike(r, row))] : [row];

    /// <summary>When the wait of a sub-agent's report ends whatever the others do.</summary>
    public static DateTimeOffset Until(InboxRow report, IEnumerable<InboxRow> inbox) => With(report, inbox)[0].CreatedAt + Longest;

    /// <summary>The source of the turn that tells <paramref name="rows"/>.</summary>
    public static InputSource SourceOf(IReadOnlyList<InboxRow> rows) => rows[0].Source! with
    {
        Title = string.Join(", ", rows.Select(r => r.Source!.Title)),
        Reports = [.. rows.SelectMany(r => r.Source!.Reports ?? [])],
    };

    /// <summary>
    /// What the model reads of <paramref name="rows"/>: each report's block, oldest first, after the names of the sub-agents
    /// that <paramref name="work"/> still, when any does.
    /// </summary>
    public static string TextOf(IReadOnlyList<InboxRow> rows, IReadOnlyList<string> work) =>
        string.Join("\n\n", work.Count > 0 ? rows.Select(r => r.Text).Prepend(SubagentTools.StillWorking(work)) : rows.Select(r => r.Text));

    private static bool Alike(InboxRow one, InboxRow other) =>
        one.Source is { } source && source.Kind == other.Source!.Kind && (source.Attended == true) == (other.Source.Attended == true);
}
