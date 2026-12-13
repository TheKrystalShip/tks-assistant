using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// The files of an agent's indexed mount that bear on a message, found by the harness on every message and shown beside it,
/// after the memory's entries, so the model sees where to look without having to search a mount it cannot list whole.
/// </summary>
/// <remarks>
/// <para>
/// Three searches find them, merged by reciprocal rank (<see cref="Fuse"/>): the message's vector against the pictures' own
/// vectors, against a floor of its own; its vector against the vectors of the files' names and texts, against another; and
/// the full text of the index over the message's words (<see cref="Words"/>), which keep bare numbers, since a value asked
/// alone ("4721") is a word in the text of a screenshot and nothing else finds it. At most
/// <see cref="HarnessOptions.FileMatchLimit"/> lines are written, each a path with its day, place and what the file is.
/// </para>
/// <para>
/// A line the conversation still replays beside an earlier message (<c>above</c>: the path, and when that message's turn began)
/// keeps its place among the best and is not written out again. The lines stand in the turn's reminder, after the message, so
/// what stands before the newest message never changes (<c>kgsm-docs/decisions/0152</c>).
/// </para>
/// </remarks>
public sealed class FileMatches(IFileIndexStore index, ITextEmbedder embedder, ProfileRegistry registry, IOptions<HarnessOptions> options)
{
    /// <summary>How many files each search reads before the best are merged.</summary>
    private const int Searched = 12;

    /// <summary>The longest description shown on a line, in characters.</summary>
    private const int WhatChars = 100;

    /// <summary>The words of <paramref name="message"/> the full text is asked for.</summary>
    internal static IReadOnlyList<string> Words(string? message) => MemoryMatches.ContentWords(message, keepNumbers: true);

    public async Task<MemoryMatchResult> ComposeAsync(
        string subject, string plugin, string message, IReadOnlyDictionary<string, DateTimeOffset>? above, CancellationToken cancellationToken)
    {
        var limit = options.Value.FileMatchLimit;
        if (limit <= 0 || string.IsNullOrEmpty(subject) || string.IsNullOrWhiteSpace(message)
            || registry.Current(plugin)?.Profile.Mount is not { Indexed: true } mount
            || await index.CountAsync(subject, plugin, cancellationToken) == 0)
            return MemoryMatchResult.None;

        var byWords = await index.SearchAsync(subject, plugin, Words(message), Searched, cancellationToken);
        var byPicture = new List<string>();
        var byText = new List<string>();
        var asked = await embedder.EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, message.Trim()), cancellationToken);
        if (asked is not null)
        {
            if (embedder.EmbedsPictures)
                byPicture = await NearestAsync(subject, plugin, FileVectorKinds.Picture, asked, options.Value.FilePictureFloor, cancellationToken);
            byText = await NearestAsync(subject, plugin, FileVectorKinds.Text, asked, options.Value.FileTextFloor, cancellationToken);
        }

        var best = Fuse([byPicture, byText, byWords]).Take(limit).ToList();
        var shown = best.Where(p => !(above is not null && above.ContainsKey(Key(mount, p)))).ToList();
        if (shown.Count == 0)
            return MemoryMatchResult.None;

        var text = new StringBuilder(
            $"Files in {mount.Path} that may bear on this message, best match first. Use one only when it bears on the request; "
            + $"to see one, call the '{ReadTool}' tool with its path.\n");
        var used = new List<MemoryUseRecord>();
        foreach (var path in shown)
        {
            if (await index.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
                continue;
            var line = Line(mount, row);
            text.Append("- ").Append(line).Append('\n');
            used.Add(new MemoryUseRecord(
                Key(mount, path), line,
                (byWords.Contains(path), byPicture.Contains(path) || byText.Contains(path)) switch
                {
                    (true, true) => MemoryMatchKinds.Both,
                    (false, true) => MemoryMatchKinds.Meaning,
                    _ => MemoryMatchKinds.Words,
                }, File: true));
        }

        return used.Count == 0 ? MemoryMatchResult.None : new MemoryMatchResult(text.ToString().TrimEnd('\n'), used);
    }

    private const string ReadTool = Llm.Files.FileTools.Read;

    /// <summary>The whole path of a file: the mount's, then the file's inside it.</summary>
    internal static string Key(AgentMount mount, string path) => $"{mount.Path}/{path}";

    private async Task<List<string>> NearestAsync(
        string subject, string plugin, string kind, TextEmbedding asked, double floor, CancellationToken cancellationToken) =>
    [
        .. (await index.VectorsAsync(subject, plugin, kind, asked.Model, cancellationToken))
            .Select(v => (v.Path, Score: MemorySearch.Cosine(asked.Vector, v.Vector)))
            .Where(s => s.Score >= floor)
            .OrderByDescending(s => s.Score)
            .Take(Searched)
            .Select(s => s.Path),
    ];

    /// <summary>
    /// The paths of every list as one, best first: each ranked by the sum over the lists of 1 / (60 + its place in that list)
    /// (reciprocal rank fusion), so a file several searches find leads, and one only a search finds still counts.
    /// </summary>
    internal static IReadOnlyList<string> Fuse(IReadOnlyList<IReadOnlyList<string>> lists)
    {
        const double K = 60;
        var score = new Dictionary<string, double>(StringComparer.Ordinal);
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Count; i++)
            {
                score[list[i]] = score.GetValueOrDefault(list[i]) + 1 / (K + i + 1);
                first.TryAdd(list[i], first.Count);
            }
        }

        return [.. score.OrderByDescending(s => s.Value).ThenBy(s => first[s.Key]).Select(s => s.Key)];
    }

    /// <summary>One line: the file's whole path, then what it is, its day and its place.</summary>
    internal static string Line(AgentMount mount, FileIndexEntry row)
    {
        var what = row.Kind switch
        {
            FileKinds.Picture => Described(row) is { } shows ? $"a picture: {shows}" : "a picture",
            FileKinds.Document => "a document",
            FileKinds.File => "a text file",
            FileKinds.Video => "a video",
            _ => "a file",
        };
        return $"{Key(mount, row.Path)} ({string.Join(", ", new[] { what, row.Day, row.Place }.Where(s => !string.IsNullOrEmpty(s)))})";
    }

    // What a description says the picture is: its first line.
    private static string? Described(FileIndexEntry row)
    {
        if (string.IsNullOrWhiteSpace(row.Text))
            return null;
        var first = row.Text.Split('\n')[0].Trim().TrimEnd('.');
        return first.Length == 0 ? null : first.Length > WhatChars ? first[..WhatChars].TrimEnd() + "…" : first;
    }
}
