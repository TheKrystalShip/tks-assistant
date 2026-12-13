using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

using FileKinds = TheKrystalShip.Agent.Contracts.FileKinds;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// An agent's mount as tks-embedding's index reads it: its change feed, a file's bytes and a text file's content, each
/// through the agent's hidden storage tools as the person (<see cref="MountReach"/>). The wire's <c>file</c>, a text file,
/// is the index's <c>text</c>.
/// </summary>
internal sealed class MountSource(MountReach mounts, string plugin, string subject) : IMountSource
{
    public async Task<MountAnswer<MountChanges>> ChangesAsync(string? cursor, int limit, CancellationToken cancellationToken)
    {
        var asked = await mounts.ChangesAsync(plugin, subject, new FilesChangesRequest { Since = cursor, Limit = Math.Max(1, limit) }, cancellationToken);
        if (asked.IsFailure)
            return MountAnswer<MountChanges>.Failed(asked.Error ?? "The mount did not answer.");
        var answer = asked.Value!;
        return MountAnswer<MountChanges>.Of(new MountChanges(
            [.. answer.Changed.Select(c => new MountChange(c.Path, c.Version, ToIndex(c.Kind), c.MimeType, DayOf(c.Day), c.Place, c.Size))],
            answer.Removed, answer.Cursor, answer.More));
    }

    public async Task<MountAnswer<MountBytes>> BytesAsync(string path, CancellationToken cancellationToken)
    {
        var bytes = await mounts.BytesAsync(plugin, subject, path, cancellationToken);
        return bytes.IsFailure
            ? MountAnswer<MountBytes>.Failed(bytes.Error ?? "The mount did not answer.")
            : MountAnswer<MountBytes>.Of(new MountBytes(bytes.Value!.MimeType, bytes.Value.Data));
    }

    public async Task<MountAnswer<string>> ContentAsync(string path, CancellationToken cancellationToken)
    {
        var content = await mounts.ContentAsync(plugin, subject, path, cancellationToken);
        return content.IsFailure ? MountAnswer<string>.Failed(content.Error ?? "The mount did not answer.") : MountAnswer<string>.Of(content.Value!.Content);
    }

    /// <summary>A kind of file as the index names it.</summary>
    internal static string ToIndex(string kind) => kind == FileKinds.File ? TheKrystalShip.Embedding.FileKinds.Text : kind;

    /// <summary>A kind of file as the wire names it.</summary>
    internal static string ToWire(string kind) => kind == TheKrystalShip.Embedding.FileKinds.Text ? FileKinds.File : kind;

    private static string? DayOf(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
}
