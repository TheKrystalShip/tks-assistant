using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Shell;

/// <summary>
/// The commands that ask the person every time (<see cref="AlwaysAskRules"/>), as the person reads them, and the one exception
/// they may make: a push from one project's folder. The exception is kept with the person's approvals under the agent, by a
/// permission no tool may ask under (<see cref="Owns"/>), so it is erased with them and nothing inside a project can grant it.
/// </summary>
internal static class AlwaysAskBook
{
    // The permission an exception is kept under.
    private const string Kept = $"{ShellTool.Name}:push";

    /// <summary>
    /// Whether a permission is the shell's own or, as "s*" does, takes it in: the person's answers under it decide for the shell's commands,
    /// so no other tool asks under it.
    /// </summary>
    public static bool Owns(string permission) =>
        PermissionRules.Matches(permission, ShellTool.Name) || PermissionRules.Matches(permission, Kept) || permission.StartsWith(ShellTool.Name + ":", StringComparison.Ordinal);

    private static readonly (string Rule, string Title)[] Titles =
    [
        (AlwaysAskRules.Push, "Push to a remote"),
        (AlwaysAskRules.Download, "Run what it downloads"),
        (AlwaysAskRules.Source, "Add a package source"),
        (AlwaysAskRules.Delete, "Delete a system folder, a home or the project"),
        (AlwaysAskRules.Disk, "Overwrite a disk"),
        (AlwaysAskRules.Publish, "Publish a package"),
        (AlwaysAskRules.Unclear, "Run a command that can't be checked"),
    ];

    /// <summary>The rules as they stand for a person with these approvals; null on a host with no shell, or whose shell asks nothing.</summary>
    public static IReadOnlyList<AlwaysAsk>? Listed(ShellOptions options, IReadOnlyList<Approval> approvals) =>
        !options.Offered || options.Ask == ShellAsk.None
            ? null
            : [.. Titles.Select(t => t.Rule == AlwaysAskRules.Push
                ? new AlwaysAsk { Rule = t.Rule, Title = t.Title, Folder = options.WorkingDirectory, Asks = !PushesFreely(options.WorkingDirectory, approvals) }
                : new AlwaysAsk { Rule = t.Rule, Title = t.Title })];

    /// <summary>Whether the person said that a push from <paramref name="folder"/> need not ask.</summary>
    public static bool PushesFreely(string folder, IReadOnlyList<Approval> approvals) => approvals.Any(a => Holds(a) && a.Pattern == folder);

    /// <summary>Whether an approval is such an exception, which is no approval of an ask.</summary>
    public static bool Holds(Approval approval) => approval.Permission == Kept;

    /// <summary>Keeps whether <paramref name="rule"/> asks in its folder.</summary>
    public static async Task SetAsync(
        IApprovalStore approvals, string plugin, string subject, AlwaysAsk rule, bool asks, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (!asks)
        {
            await approvals.SaveAsync(plugin, subject, Kept, rule.Folder!, rule.Title, at, cancellationToken);
            return;
        }

        foreach (var held in (await approvals.ListAsync(plugin, subject, cancellationToken)).Where(a => Holds(a) && a.Pattern == rule.Folder))
            await approvals.RemoveAsync(plugin, subject, held.Id, cancellationToken);
    }
}
