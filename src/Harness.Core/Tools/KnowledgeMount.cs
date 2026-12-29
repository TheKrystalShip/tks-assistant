using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

using KnowledgeSourceKinds = TheKrystalShip.Agent.Contracts.KnowledgeSourceKinds;
using MountText = TheKrystalShip.Llm.Files.TextFile;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The agent's knowledge as a mount of the file space, <see cref="AgentKnowledge.MountPath"/>: a folder for each source,
/// and in it the source's documents by their paths. It is read only. <c>read</c> answers a document's whole text through the
/// engine (a PDF's with its page lines, a picture's or other file's description), <c>glob</c> lists documents, and
/// <c>grep</c> searches the text of every document under the path it is given. A path is the model's to choose, and it is
/// only ever a document the index holds: nothing outside the index is reached.
/// </summary>
internal sealed class KnowledgeMount(EmbeddingEngine engine, AgentKnowledge knowledge, string agent) : IFileMount
{
    public string Path => AgentKnowledge.MountPath;

    public string About => knowledge.PersonFiles
        ? "the person's own files, in the folders they gave you"
        : "what you know: the documents of your knowledge, a folder for each source";

    // A person's file is shown as the system names it, so that what opens a file takes the path as it stands.
    public string Shown(string inside)
    {
        var slash = inside.IndexOf('/');
        return knowledge.PersonFiles && slash > 0 && knowledge.Source(agent, inside[..slash]) is { } source && source.Spec.Name != KnowledgeSourceKinds.FolderId
            ? PathForm.Shown(AgentKnowledge.Join(source.Spec.Root, inside[(slash + 1)..]))
            : inside.Length == 0 ? Path : $"{Path}/{inside}";
    }

    public string? InsideOf(string path) => knowledge.InsideOf(agent, path);

    public bool Writable => false;

    public async Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken)
    {
        inside = inside.Trim('/');
        var index = await IndexAsync(cancellationToken);
        if (index.FirstOrDefault(f => string.Equals(f.Display, inside, StringComparison.Ordinal)) is { } found)
        {
            var text = await engine.ReadTextAsync(agent, found.Source, found.File.Path, cancellationToken);
            if (text is null)
                return Result.Failure<FileView>(
                    $"{Shown(inside)} is {Describe(found.File)}, which read does not show: it has no text and no description.");
            var notes = found.File.Kind is FileKinds.Picture or FileKinds.Video or FileKinds.Other
                ? (IReadOnlyList<string>)[$"This is the description of the {found.File.Kind}, not the {found.File.Kind} itself."]
                : [];
            return Result.Success(FileView.Window(text, offset, limit, notes));
        }

        return await Skeleton(index).ReadAsync(inside, offset, limit, cancellationToken);
    }

    public async Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken) =>
        await Skeleton(await IndexAsync(cancellationToken)).GlobAsync(pattern, inside, limit, cancellationToken);

    public async Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken)
    {
        // It opens every file, and a person's folders hold thousands.
        if (knowledge.PersonFiles)
            return Result.Failure<GrepFound>("The person's files are not searched line by line. The recall tool finds files by what is in them.");
        var inside = query.Inside.Trim('/');
        var prefix = inside.Length == 0 ? "" : inside + "/";
        var texts = new List<MountText>();
        foreach (var source in engine.ListCollections(agent).Select(c => c.Spec))
        {
            var root = source.Root;
            foreach (var file in engine.ListTextFiles(agent, [source.Name]))
            {
                var display = $"{source.Name}/{AgentKnowledge.Relative(root, file.Path)}";
                if (inside.Length > 0 && display != inside && !display.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (await engine.ReadTextAsync(agent, source.Name, file.Path, cancellationToken) is { } text)
                    texts.Add(new MountText(display, text, text.Length));
            }
        }

        return await new TextMount(Path, About, _ => Task.FromResult<IReadOnlyList<MountText>>(texts)).GrepAsync(query, cancellationToken);
    }

    public Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Failure<FileContent>($"{Path} is read-only."));

    public Task<Result<FileWritten>> WriteAsync(Llm.Files.FileWrite write, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Failure<FileWritten>($"{Path} is read-only."));

    private sealed record Indexed(string Source, string Display, CollectionFile File);

    // Every document the agent's sources hold, as the mount names it.
    private async Task<List<Indexed>> IndexAsync(CancellationToken cancellationToken)
    {
        await knowledge.FolderAsync(agent, cancellationToken);
        var all = new List<Indexed>();
        foreach (var state in engine.ListCollections(agent))
        {
            foreach (var file in knowledge.AllFiles(agent, state.Spec.Name, null))
                all.Add(new Indexed(state.Spec.Name, $"{state.Spec.Name}/{AgentKnowledge.Relative(state.Spec.Root, file.Path)}", file));
        }

        return all;
    }

    // The documents' names with a few words beside each, for listings and globs; their text is read by path.
    private TextMount Skeleton(List<Indexed> index) => new(
        Path, About,
        _ => Task.FromResult<IReadOnlyList<MountText>>(
        [
            .. index.Select(i => new MountText(i.Display, null, i.File.Size ?? 0, Label(i.File), Describe(i.File))),
        ]));

    private static string Label(CollectionFile file)
    {
        var parts = new List<string> { file.Kind };
        if (file.Day is { } day)
            parts.Add(day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(file.Place))
            parts.Add(file.Place);
        var what = file.Description?.What ?? file.Description?.Text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
        return what is null ? string.Join(", ", parts) : $"{string.Join(", ", parts)}: {what}";
    }

    private static string Describe(CollectionFile file) => file.Kind switch
    {
        FileKinds.Picture => "a picture",
        FileKinds.Video => "a video",
        FileKinds.Document => "a document",
        FileKinds.Text => "a text",
        _ => "a file that is not text",
    };

}
