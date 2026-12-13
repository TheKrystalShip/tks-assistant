using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

using FileKinds = TheKrystalShip.Agent.Contracts.FileKinds;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// The files of an agent's indexed mount that bear on a message, found on every message and shown beside it, after the
/// memory's entries, so the model sees where to look without having to search a mount it cannot list whole.
/// </summary>
/// <remarks>
/// <para>
/// tks-embedding's search beside a message finds them (<see cref="MountIndex.SearchAsync"/>): the message's vector against
/// the pictures' own vectors and against the files' name-and-text vectors, each over a floor of its own, and the index's
/// words over the message's content words with bare numbers kept, merged. At most
/// <see cref="HarnessOptions.FileMatchLimit"/> lines are written, each a path with what the file is, its day and its place.
/// </para>
/// <para>
/// A line the conversation still replays beside an earlier message (<c>above</c>: the whole path, and when that message's
/// turn began) keeps its place among the best and is not written out again. The lines stand in the turn's reminder, after
/// the message, so what stands before the newest message never changes (<c>kgsm-docs/decisions/0152</c>).
/// </para>
/// </remarks>
public sealed class FileMatches(EmbeddingEngine engine, ProfileRegistry registry, IOptions<HarnessOptions> options)
{
    /// <summary>The longest description shown on a line, in characters.</summary>
    private const int WhatChars = 100;

    public async Task<MemoryMatchResult> ComposeAsync(
        string subject, string plugin, string message, IReadOnlyDictionary<string, DateTimeOffset>? above, CancellationToken cancellationToken)
    {
        var limit = options.Value.FileMatchLimit;
        if (limit <= 0 || string.IsNullOrEmpty(subject) || string.IsNullOrWhiteSpace(message)
            || registry.Current(plugin)?.Profile.Mount is not { Indexed: true } mount)
            return MemoryMatchResult.None;

        var prefix = mount.Path + "/";
        var replayed = (above?.Keys ?? []).Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..]).ToList();
        var shown = await engine.Mounts.SearchAsync(
            new MountSearchRequest(FileIndexer.OwnerOf(mount, plugin, subject), message.Trim(), limit) { Replayed = replayed }, cancellationToken);
        if (shown.Count == 0)
            return MemoryMatchResult.None;

        var text = new StringBuilder(
            $"Files in {mount.Path} that may bear on this message, best match first. Use one only when it bears on the request; "
            + $"to see one, call the '{ReadTool}' tool with its path.\n");
        var used = new List<MemoryUseRecord>();
        foreach (var hit in shown)
        {
            var line = Line(mount, hit);
            text.Append("- ").Append(line).Append('\n');
            used.Add(new MemoryUseRecord(
                Key(mount, hit.Path), line,
                hit.Found switch
                {
                    Provenance.Both => MemoryMatchKinds.Both,
                    Provenance.Meaning => MemoryMatchKinds.Meaning,
                    _ => MemoryMatchKinds.Words,
                }, File: true));
        }

        return new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    private const string ReadTool = Llm.Files.FileTools.Read;

    /// <summary>The whole path of a file: the mount's, then the file's inside it.</summary>
    internal static string Key(AgentMount mount, string path) => $"{mount.Path}/{path}";

    /// <summary>One line: the file's whole path, then what it is, its day and its place.</summary>
    internal static string Line(AgentMount mount, MountHit hit)
    {
        var what = MountSource.ToWire(hit.Kind) switch
        {
            FileKinds.Picture => Shows(hit.What) is { } shows ? $"a picture: {shows}" : "a picture",
            FileKinds.Document => "a document",
            FileKinds.File => "a text file",
            FileKinds.Video => "a video",
            _ => "a file",
        };
        return $"{Key(mount, hit.Path)} ({string.Join(", ", new[] { what, hit.Day, hit.Place }.Where(s => !string.IsNullOrEmpty(s)))})";
    }

    // What a description says the picture is, cut to a line's share.
    private static string? Shows(string? what)
    {
        var first = what?.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(first) ? null : first.Length > WhatChars ? first[..WhatChars].TrimEnd() + "…" : first;
    }
}
