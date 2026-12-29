using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// An agent's knowledge as the engine holds it: one collection owned by the agent for its own folder (<see cref="KnowledgeSourceKinds.FolderId"/>,
/// the one place anything is written, through <see cref="AgentFolder"/>) and one for each directory an operator added,
/// which is only read. Removing a file or folder adds its exact path to the collection's exclude rules and never deletes
/// it; labels, descriptions and attributions are the engine's. Paths in and out of this class are relative to a source's
/// root with <c>/</c> as separator; the engine names them absolutely.
/// </summary>
public sealed class AgentKnowledge(
    EmbeddingEngine engine, HarnessState state, KnowledgeMarks marks, TimeProvider clock, ILogger<AgentKnowledge> logger,
    IKnowledgeSources? hosted = null, bool personFiles = false)
{
    private const string FolderId = KnowledgeSourceKinds.FolderId;
    private const int Page = 5000;

    /// <summary>Whether the directories added are the person's own (<see cref="HarnessOptions.PersonFiles"/>).</summary>
    public bool PersonFiles => personFiles;

    /// <summary>
    /// Held while the model's drafts are written, so the calls of one turn that run at once join one write-up rather than
    /// each beginning its own.
    /// </summary>
    internal SemaphoreSlim DraftWrites { get; } = new(1, 1);

    private readonly ConcurrentDictionary<string, AgentFolder> _folders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Agent, string Source), int> _reading = new();
    private readonly Lock _wake = new();
    private TaskCompletionSource _woken = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The agents this process has opened the knowledge of.</summary>
    public IReadOnlyCollection<string> Agents => [.. _agents.Keys];

    /// <summary>Asks the runner for a pass soon.</summary>
    public void Wake()
    {
        lock (_wake)
            _woken.TrySetResult();
    }

    /// <summary>Waits until <see cref="Wake"/> is called or the time passes; whether it was woken.</summary>
    public async Task<bool> WaitAsync(TimeSpan time, CancellationToken cancellationToken)
    {
        Task woken;
        lock (_wake)
            woken = _woken.Task;
        await Task.WhenAny(woken, Task.Delay(time, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_wake)
        {
            if (!_woken.Task.IsCompleted)
                return false;
            _woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    /// <summary>Marks a source as being read until the returned scope is disposed.</summary>
    internal IDisposable Reading(string agent, string source)
    {
        _reading.AddOrUpdate((agent, source), 1, (_, n) => n + 1);
        return new Scope(() =>
        {
            if (_reading.AddOrUpdate((agent, source), 0, (_, n) => n - 1) <= 0)
                _reading.TryRemove((agent, source), out _);
        });
    }

    private sealed class Scope(Action done) : IDisposable
    {
        public void Dispose() => done();
    }

    // ---- the agent's folder ------------------------------------------------------------------

    /// <summary>
    /// The agent's folder, created and registered as the agent's collection <see cref="KnowledgeSourceKinds.FolderId"/> the
    /// first time it is asked for.
    /// </summary>
    public async Task<AgentFolder> FolderAsync(string agent, CancellationToken cancellationToken = default)
    {
        if (_folders.TryGetValue(agent, out var known))
            return known;
        var folder = AgentFolder.Open(state.Directory, agent);
        var root = PathForm.Held(folder.Root);
        var current = engine.GetCollection(FolderId, agent);
        if (current is null || !string.Equals(current.Spec.Root, root, StringComparison.Ordinal))
            await engine.PutCollectionAsync(
                new CollectionSpec(FolderId, root, [], current?.Spec.Exclude ?? []) { Owner = agent }, cancellationToken);
        _agents[agent] = true;
        return _folders.GetOrAdd(agent, folder);
    }

    // ---- the sources -------------------------------------------------------------------------

    /// <summary>The agent's sources, its folder first, then the directories in the order they were added.</summary>
    public async Task<IReadOnlyList<KnowledgeSource>> SourcesAsync(string agent, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        var added = marks.Of(agent, "", KnowledgeMarkKinds.Added);
        var sources = new List<KnowledgeSource>();
        foreach (var state in engine.ListCollections(agent))
            sources.Add(SourceOf(agent, state, added));
        return
        [
            .. sources.OrderBy(s => s.Kind == KnowledgeSourceKinds.Folder ? 0 : 1)
                .ThenBy(s => s.AddedAt ?? DateTimeOffset.MinValue).ThenBy(s => s.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>How many documents the agent's sources hold, and how many sources there are.</summary>
    public async Task<(int Sources, int Documents)> CountsAsync(string agent, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        var states = engine.ListCollections(agent);
        return (states.Count, states.Sum(s => s.Files));
    }

    private KnowledgeSource SourceOf(string agent, CollectionState collection, IReadOnlyDictionary<string, KnowledgeMark> added)
    {
        var spec = collection.Spec;
        var isFolder = spec.Name == FolderId;
        added.TryGetValue(spec.Name, out var mark);
        return new KnowledgeSource
        {
            Id = spec.Name,
            Kind = isFolder ? KnowledgeSourceKinds.Folder : KnowledgeSourceKinds.Directory,
            Root = isFolder ? null : spec.Root,
            Subject = Blank(spec.Subject),
            KindLabel = Blank(spec.Kind),
            Folders = FolderCount(spec),
            Documents = collection.Files,
            Read = collection.Read,
            Waiting = collection.Waiting,
            Failed = collection.Failed,
            AddedBy = mark?.By,
            AddedAt = mark?.At,
            ReadAt = collection.LastReconciled,
            Reading = _reading.ContainsKey((agent, spec.Name)),
        };
    }

    private int FolderCount(CollectionSpec spec)
    {
        if (hosted?.SourceOf(spec) is not null || !Directory.Exists(spec.Root))
            return 0;
        var skipped = new FileSystemSourceOptions().SkippedFolders.ToHashSet(StringComparer.Ordinal);
        var exclude = new GlobMatcher(spec.Exclude);
        var count = 0;
        var pending = new Stack<string>([spec.Root]);
        while (pending.Count > 0)
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(pending.Pop()))
                {
                    var name = Path.GetFileName(directory);
                    if (name.StartsWith('.') || skipped.Contains(name) || new DirectoryInfo(directory).LinkTarget is not null
                        || exclude.IsMatch(Relative(spec.Root, directory)))
                        continue;
                    count++;
                    pending.Push(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A directory that cannot be listed counts for itself only.
            }
        }

        return count;
    }

    /// <summary>The collection a source id names, or null.</summary>
    public CollectionState? Source(string agent, string source) => engine.GetCollection(source, agent);

    /// <summary>
    /// Adds <paramref name="path"/> as a directory of the agent's knowledge, read only, with the labels its documents carry.
    /// Refused when the path is not an existing absolute directory, or overlaps a source the agent has.
    /// </summary>
    public async Task<Answer<KnowledgeSource>> AddDirectoryAsync(
        string agent, string by, KnowledgeDirectoryAdd add, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        var path = add.Path?.Trim() ?? "";
        if (path.Length == 0 || !Path.IsPathRooted(path))
            return Answer<KnowledgeSource>.Refused(HarnessErrors.BadRequest, "A directory is added by its absolute path.");
        path = PathForm.Held(path);
        if (hosted is not null ? !hosted.IsDirectory(path) : !Directory.Exists(path))
            return Answer<KnowledgeSource>.Refused(HarnessErrors.BadRequest, $"\"{path}\" is not a directory.");
        if (hosted is null)
            path = PathForm.Held(Path.GetFullPath(path));

        if (engine.ListCollections(agent).FirstOrDefault(c => string.Equals(c.Spec.Root, path, StringComparison.Ordinal)) is { } same)
            return Answer<KnowledgeSource>.Refused(HarnessErrors.Conflict, $"\"{path}\" is a source already ({SourceName(same.Spec)}).");

        string name;
        if (!string.IsNullOrWhiteSpace(add.Name))
        {
            name = add.Name.Trim();
            if (KnowledgeSourceNames.Problem(name) is { } problem)
                return Answer<KnowledgeSource>.Refused(HarnessErrors.BadRequest, problem);
            // Putting a collection under a name the agent holds would replace it, so a taken name is refused first.
            if (engine.GetCollection(name, agent) is not null)
                return Answer<KnowledgeSource>.Refused(HarnessErrors.Conflict, $"The agent has a source named '{name}' already.");
        }
        else
            name = KnowledgeSourceNames.GeneratedPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..8];

        var spec = new CollectionSpec(name, path, [], [])
        {
            Owner = agent, Subject = Blank(add.Subject) ?? "", Kind = KnowledgeBook.KindOf(add.Kind) ?? "",
        };
        try
        {
            await engine.PutCollectionAsync(spec, cancellationToken);
        }
        catch (CollectionOverlapException ex)
        {
            return Answer<KnowledgeSource>.Refused(HarnessErrors.Conflict, ex.Message);
        }

        marks.Set(agent, "", name, KnowledgeMarkKinds.Added, by, clock.GetUtcNow());
        Wake();
        var sources = await SourcesAsync(agent, cancellationToken);
        return Answer<KnowledgeSource>.Of(sources.First(s => s.Id == name));
    }

    private string SourceName(CollectionSpec spec) =>
        spec.Name == FolderId ? "the agent's folder" : $"the directory {spec.Root}";

    /// <summary>Removes an added directory from the knowledge: its collection and index are erased and the directory is untouched.</summary>
    public async Task<HarnessError?> RemoveDirectoryAsync(string agent, string source, CancellationToken cancellationToken)
    {
        if (source == FolderId)
            return LocalHarness.Error(HarnessErrors.BadRequest, "The agent's folder is never removed.");
        if (!await engine.RemoveCollectionAsync(source, agent, cancellationToken))
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        marks.ClearSource(agent, source);
        marks.Clear(agent, "", source, KnowledgeMarkKinds.Added);
        return null;
    }

    /// <summary>
    /// Reads the source again from nothing it has not kept (descriptions and labels stay): the whole source, or one file by
    /// its path, a failed one included. The pass that follows is the runner's.
    /// </summary>
    public async Task<HarnessError?> ReadAgainAsync(string agent, string source, string? path, CancellationToken cancellationToken)
    {
        if (engine.GetCollection(source, agent) is not { } found)
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        string? absolute = null;
        if (!string.IsNullOrEmpty(path))
        {
            if (!PlainRelative(path))
                return LocalHarness.Error(HarnessErrors.BadRequest, "That is not a path in the source.");
            absolute = Join(found.Spec.Root, path);
        }

        await engine.RereadAsync(agent, source, absolute, cancellationToken);
        Wake();
        return null;
    }

    /// <summary>Reconciles one source (or every one the agent has) now; the runner embeds what it finds.</summary>
    public async Task ReconcileAsync(string agent, string? source, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        using var reading = source is null ? null : Reading(agent, source);
        var results = await engine.ReconcileAsync(source, rebuild: false, agent, cancellationToken);
        foreach (var result in results.Where(r => r.Error is not null))
            logger.LogInformation("Reading {Source} of {Agent} failed: {Error}", result.Collection, agent, result.Error);
    }

    // ---- what a source holds -----------------------------------------------------------------

    /// <summary>One folder of a source: its folders, a page of its documents, and what was removed there.</summary>
    public async Task<Answer<KnowledgeEntryList>> EntriesAsync(
        string agent, string source, string? path, int offset, int limit, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return Answer<KnowledgeEntryList>.Refused(HarnessErrors.NotFound, "No such source.");
        var relative = (path ?? "").Trim('/');
        if (relative.Length > 0 && !PlainRelative(relative))
            return Answer<KnowledgeEntryList>.Refused(HarnessErrors.BadRequest, "That is not a path in the source.");

        var spec = found.Spec;
        var here = relative.Length == 0 ? spec.Root : Join(spec.Root, relative);
        var files = AllFiles(agent, source, relative.Length == 0 ? null : here);
        var prefix = here.TrimEnd('/') + "/";
        var subfolders = new Dictionary<string, int>(StringComparer.Ordinal);
        var direct = new List<CollectionFile>();
        foreach (var file in files)
        {
            if (!file.Path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var rest = file.Path[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
                direct.Add(file);
            else
                subfolders[rest[..slash]] = subfolders.GetValueOrDefault(rest[..slash]) + 1;
        }

        // A folder of the filesystem with nothing read in it yet is listed too, unless it is taken out.
        if (hosted?.SourceOf(spec) is null)
        {
            var exclude = new GlobMatcher(spec.Exclude);
            foreach (var name in DiskFolders(spec, here))
            {
                if (!subfolders.ContainsKey(name) && !exclude.IsMatch(relative.Length == 0 ? name : relative + "/" + name))
                    subfolders[name] = 0;
            }
        }

        var labels = engine.FolderLabels(agent, source).ToDictionary(l => l.Folder.TrimEnd('/'), StringComparer.Ordinal);
        var folders = subfolders.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f =>
        {
            labels.TryGetValue(prefix + f.Key, out var label);
            return new KnowledgeFolder
            {
                Path = relative.Length == 0 ? f.Key : relative + "/" + f.Key,
                Name = f.Key,
                Documents = f.Value,
                Subject = Blank(label?.Subject),
                Kind = Blank(label?.Kind),
            };
        }).ToList();

        var edited = marks.Of(agent, source, KnowledgeMarkKinds.Edited);
        var ordered = direct.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var documents = ordered.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit <= 0 ? 100 : limit, 1, 1000))
            .Select(f => RowOf(spec.Root, f, edited)).ToList();

        var removed = marks.Of(agent, source, KnowledgeMarkKinds.Removed);
        var gone = spec.Exclude.Select(ExactPathOf).OfType<string>()
            .Where(p => ParentOf(p) == relative)
            .Select(p =>
            {
                removed.TryGetValue(p, out var mark);
                return new KnowledgeRemoved { Path = p, RemovedBy = mark?.By, RemovedAt = mark?.At };
            }).OrderBy(r => r.Path, StringComparer.Ordinal).ToList();

        return Answer<KnowledgeEntryList>.Of(new KnowledgeEntryList
        {
            Source = source,
            Path = relative,
            Folders = folders,
            Documents = documents,
            Removed = gone,
            More = Math.Max(0, offset) + documents.Count < ordered.Count,
        });
    }

    /// <summary>One document of a source: its row, its passages, and where its labels come from.</summary>
    public async Task<Answer<KnowledgeDocument>> DocumentAsync(string agent, string source, string? path, CancellationToken cancellationToken)
    {
        var folder = await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return Answer<KnowledgeDocument>.Refused(HarnessErrors.NotFound, "No such source.");
        if (string.IsNullOrEmpty(path) || !PlainRelative(path))
            return Answer<KnowledgeDocument>.Refused(HarnessErrors.BadRequest, "That is not a path in the source.");
        if (engine.GetFile(agent, source, Join(found.Spec.Root, path)) is not { } detail)
            return Answer<KnowledgeDocument>.Refused(HarnessErrors.NotFound, "No such document.");

        var file = detail.File;
        var edited = marks.Of(agent, source, KnowledgeMarkKinds.Edited);
        var row = RowOf(found.Spec.Root, file, edited);
        var editable = source == FolderId && AgentFolder.IsMarkdown(row.Name);
        return Answer<KnowledgeDocument>.Of(new KnowledgeDocument
        {
            Path = row.Path,
            Name = row.Name,
            FileKind = row.FileKind,
            Passages = [.. detail.Passages.OrderBy(p => p.Seq).Select(p => new KnowledgePassage { Title = p.Title, Text = p.Text })],
            Subject = row.Subject,
            SubjectFrom = OriginOf(file.Subject.From),
            Kind = row.Kind,
            KindFrom = OriginOf(file.KindLabel.From),
            State = row.State,
            Size = row.Size,
            Day = row.Day,
            Place = row.Place,
            ReadAt = row.ReadAt,
            EditedBy = row.EditedBy,
            EditedAt = row.EditedAt,
            Attribution = file.Attribution is { } a
                ? new KnowledgeAttribution { Title = a.Title ?? "", Address = a.Address, Licence = a.Licence, Credit = a.Credit }
                : null,
            Description = file.Description?.Text,
            DescriptionBy = file.Description?.By,
            DescriptionModel = file.Description?.Model,
            DescriptionAt = file.Description?.At,
            Markdown = editable ? folder.ReadMarkdown(row.Path) : null,
            Editable = editable,
        });
    }

    private static KnowledgeDocumentRow RowOf(string root, CollectionFile file, IReadOnlyDictionary<string, KnowledgeMark> edited)
    {
        var path = Relative(root, file.Path);
        edited.TryGetValue(path, out var mark);
        return new KnowledgeDocumentRow
        {
            Path = path,
            Name = Path.GetFileName(file.Path),
            FileKind = file.Kind,
            Passages = file.Passages,
            Subject = Blank(file.Subject.Value),
            Kind = Blank(file.KindLabel.Value),
            State = file.State,
            Size = file.Size,
            Day = file.Day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Place = file.Place,
            Description = FirstLine(file.Description),
            DescribedBy = file.Description?.By,
            ReadAt = file.ReadAt,
            EditedBy = mark?.By,
            EditedAt = mark?.At,
        };
    }

    private static string? FirstLine(FileDescription? description)
    {
        if (description is null)
            return null;
        if (!string.IsNullOrWhiteSpace(description.What))
            return description.What.Trim();
        return description.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
    }

    private static string OriginOf(LabelOrigin from) => from switch
    {
        LabelOrigin.Document => KnowledgeLabelOrigins.Document,
        LabelOrigin.Folder => KnowledgeLabelOrigins.Folder,
        _ => KnowledgeLabelOrigins.Source,
    };

    // ---- taking out and putting back, labels, descriptions ---------------------------------

    /// <summary>
    /// Takes a file or folder out of the source: its exact path joins the exclude rules and the index forgets it. The file
    /// stays on disk.
    /// </summary>
    public async Task<HarnessError?> RemoveAsync(string agent, string by, string source, string? path, CancellationToken cancellationToken)
    {
        if (await RulesAsync(agent, source, path, remove: true, cancellationToken) is { } refused)
            return refused;
        marks.Set(agent, source, path!.Trim('/'), KnowledgeMarkKinds.Removed, by, clock.GetUtcNow());
        await ReconcileAsync(agent, source, cancellationToken);
        Wake();
        return null;
    }

    /// <summary>Puts a removed file or folder back: its rule goes and the source reads it again.</summary>
    public async Task<HarnessError?> PutBackAsync(string agent, string source, string? path, CancellationToken cancellationToken)
    {
        if (await RulesAsync(agent, source, path, remove: false, cancellationToken) is { } refused)
            return refused;
        marks.Clear(agent, source, path!.Trim('/'), KnowledgeMarkKinds.Removed);
        await ReconcileAsync(agent, source, cancellationToken);
        Wake();
        return null;
    }

    private async Task<HarnessError?> RulesAsync(string agent, string source, string? path, bool remove, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        if (string.IsNullOrEmpty(path) || !PlainRelative(path))
            return LocalHarness.Error(HarnessErrors.BadRequest, "That is not a path in the source.");
        var rule = GlobMatcher.Exact(path.Trim('/'));
        var exclude = found.Spec.Exclude.ToList();
        if (remove == exclude.Contains(rule))
            return remove ? null : LocalHarness.Error(HarnessErrors.NotFound, "That was not removed.");
        if (remove)
            exclude.Add(rule);
        else
            exclude.Remove(rule);
        await engine.PutCollectionAsync(found.Spec with { Exclude = exclude }, cancellationToken);
        return null;
    }

    /// <summary>
    /// Sets the labels of the source (<paramref name="path"/> empty), of a folder or of a document: a null label keeps what
    /// that level has, an empty one clears it.
    /// </summary>
    public async Task<HarnessError?> SetLabelsAsync(string agent, string source, KnowledgeLabels labels, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        var spec = found.Spec;
        var path = (labels.Path ?? "").Trim('/');
        var kind = labels.Kind is null ? null : KnowledgeBook.KindOf(labels.Kind) ?? "";
        var subject = labels.Subject is null ? null : labels.Subject.Trim();
        if (path.Length == 0)
        {
            await engine.PutCollectionAsync(spec with { Subject = subject ?? spec.Subject, Kind = kind ?? spec.Kind }, cancellationToken);
            return null;
        }

        if (!PlainRelative(path))
            return LocalHarness.Error(HarnessErrors.BadRequest, "That is not a path in the source.");
        var absolute = Join(spec.Root, path);
        if (engine.GetFile(agent, source, absolute) is { } detail)
        {
            // What the document sets itself: an inherited label is not its own to keep.
            var own = detail.File;
            var ownSubject = own.Subject.From == LabelOrigin.Document ? own.Subject.Value : "";
            var ownKind = own.KindLabel.From == LabelOrigin.Document ? own.KindLabel.Value : "";
            await engine.SetFileLabelsAsync(agent, source, absolute, subject ?? ownSubject, kind ?? ownKind, cancellationToken);
            return null;
        }

        var rule = engine.FolderLabels(agent, source).FirstOrDefault(l => l.Folder.TrimEnd('/') == absolute);
        await engine.SetFolderLabelsAsync(agent, source, absolute, subject ?? rule?.Subject ?? "", kind ?? rule?.Kind ?? "", cancellationToken);
        return null;
    }

    /// <summary>An operator's description of a picture or other file: no reading replaces it.</summary>
    public async Task<HarnessError?> DescribeAsync(string agent, string source, KnowledgeDescription description, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        var text = description.Text?.Trim() ?? "";
        if (text.Length == 0 || text.Length > KnowledgeDescriptions.MaxCharacters)
            return LocalHarness.Error(HarnessErrors.BadRequest, $"A description is 1 to {KnowledgeDescriptions.MaxCharacters} characters.");
        if (string.IsNullOrEmpty(description.Path) || !PlainRelative(description.Path))
            return LocalHarness.Error(HarnessErrors.BadRequest, "That is not a path in the source.");
        var written = await engine.WriteDescriptionAsync(agent, source, Join(found.Spec.Root, description.Path), text, cancellationToken);
        Wake();
        return WriteError(written);
    }

    /// <summary>Deletes a file's description; a picture waits for a reading again.</summary>
    public async Task<HarnessError?> ForgetDescriptionAsync(string agent, string source, string? path, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        if (engine.GetCollection(source, agent) is not { } found)
            return LocalHarness.Error(HarnessErrors.NotFound, "No such source.");
        if (string.IsNullOrEmpty(path) || !PlainRelative(path))
            return LocalHarness.Error(HarnessErrors.BadRequest, "That is not a path in the source.");
        var forgotten = await engine.ForgetDescriptionAsync(agent, source, Join(found.Spec.Root, path), cancellationToken);
        Wake();
        return WriteError(forgotten);
    }

    private static HarnessError? WriteError(FileWrite write) => write switch
    {
        FileWrite.Written => null,
        FileWrite.NotFound => LocalHarness.Error(HarnessErrors.NotFound, "No such document."),
        _ => LocalHarness.Error(HarnessErrors.BadRequest, "A document with text of its own is described by its text."),
    };

    // ---- writes into the agent's folder --------------------------------------------------------

    /// <summary>A new folder in the agent's folder.</summary>
    public async Task<HarnessError?> NewFolderAsync(string agent, string? path, CancellationToken cancellationToken)
    {
        var folder = await FolderAsync(agent, cancellationToken);
        return Refusal(folder.CreateFolder(path ?? ""));
    }

    /// <summary>
    /// A new Markdown document in the agent's folder: a path with no extension gets <c>.md</c>. The folder is read at once, so
    /// the row is the index's.
    /// </summary>
    public async Task<Answer<KnowledgeDocumentRow>> NewDocumentAsync(string agent, string by, KnowledgeDocumentWrite write, CancellationToken cancellationToken)
    {
        var path = MarkdownPath(write.Path);
        if (path is null)
            return Answer<KnowledgeDocumentRow>.Refused(HarnessErrors.BadRequest, "A document's name ends in .md.");
        if (Encoding.UTF8.GetByteCount(write.Text ?? "") > KnowledgeUploads.MaxBytes)
            return Answer<KnowledgeDocumentRow>.Refused(HarnessErrors.BadRequest, "That document is too large.");
        var folder = await FolderAsync(agent, cancellationToken);
        var written = folder.CreateFile(path, Encoding.UTF8.GetBytes(write.Text ?? ""));
        return await AfterWriteAsync(agent, by, written, edited: true, cancellationToken);
    }

    /// <summary>Replaces a Markdown document of the agent's folder, in place.</summary>
    public async Task<Answer<KnowledgeDocumentRow>> EditDocumentAsync(string agent, string by, KnowledgeDocumentWrite write, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(write.Text ?? "") > KnowledgeUploads.MaxBytes)
            return Answer<KnowledgeDocumentRow>.Refused(HarnessErrors.BadRequest, "That document is too large.");
        var folder = await FolderAsync(agent, cancellationToken);
        var written = folder.Replace(write.Path ?? "", Encoding.UTF8.GetBytes(write.Text ?? ""));
        return await AfterWriteAsync(agent, by, written, edited: true, cancellationToken);
    }

    /// <summary>A file's bytes as a new file of the agent's folder; a taken name is refused.</summary>
    public async Task<Answer<KnowledgeDocumentRow>> UploadAsync(
        string agent, string by, string? folderPath, string? name, byte[] bytes, CancellationToken cancellationToken)
    {
        if (bytes.Length > KnowledgeUploads.MaxBytes)
            return Answer<KnowledgeDocumentRow>.Refused(HarnessErrors.BadRequest, "That file is too large.");
        var path = string.IsNullOrEmpty(folderPath?.Trim('/')) ? name : folderPath.Trim('/') + "/" + name;
        var folder = await FolderAsync(agent, cancellationToken);
        var written = folder.CreateFile(path ?? "", bytes);
        return await AfterWriteAsync(agent, by, written, edited: false, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="document"/> into its folder of the agent's folder under a name made of its title (with <c>-2</c>,
    /// <c>-3</c> while the name is taken), reads the folder at once and sets its labels and attribution. The folder is
    /// created when <paramref name="createFolder"/> says so, and refused as missing when not. Answers the document's path.
    /// </summary>
    public async Task<Answer<string>> PutDocumentAsync(
        string agent, KnowledgeDocumentFile document, bool createFolder, CancellationToken cancellationToken)
    {
        var folder = await FolderAsync(agent, cancellationToken);
        var home = document.Folder.Trim('/');
        if (home.Length > 0 && createFolder)
            folder.CreateFolder(home);
        var slug = KnowledgeDocuments.FileName(document.Name);
        var bytes = Encoding.UTF8.GetBytes(document.Text);
        for (var n = 1; n < 100; n++)
        {
            var name = n == 1 ? $"{slug}.md" : $"{slug}-{n}.md";
            var written = folder.CreateFile(home.Length == 0 ? name : $"{home}/{name}", bytes);
            if (written.Outcome == FolderOutcome.Taken)
                continue;
            if (Refusal(written) is { } refusal)
                return Answer<string>.Refused(refusal);
            await ReconcileAsync(agent, FolderId, cancellationToken);
            await LabelAsync(agent, written.Path, document.Subject, document.Kind, document.Attribution, cancellationToken);
            return Answer<string>.Of(written.Path);
        }

        return Answer<string>.Refused(HarnessErrors.Conflict, $"Every name made of \"{document.Name}\" is taken.");
    }

    private async Task<Answer<KnowledgeDocumentRow>> AfterWriteAsync(
        string agent, string by, FolderWrite written, bool edited, CancellationToken cancellationToken)
    {
        if (Refusal(written) is { } refused)
            return Answer<KnowledgeDocumentRow>.Refused(refused);
        if (edited)
            marks.Set(agent, FolderId, written.Path, KnowledgeMarkKinds.Edited, by, clock.GetUtcNow());
        return Answer<KnowledgeDocumentRow>.Of(await ReadNowAsync(agent, written.Path, cancellationToken));
    }

    /// <summary>Reads the agent's folder at once and answers the row of one of its files.</summary>
    internal async Task<KnowledgeDocumentRow> ReadNowAsync(string agent, string path, CancellationToken cancellationToken)
    {
        await ReconcileAsync(agent, FolderId, cancellationToken);
        Wake();
        var root = engine.GetCollection(FolderId, agent)!.Spec.Root;
        var edited = marks.Of(agent, FolderId, KnowledgeMarkKinds.Edited);
        return engine.GetFile(agent, FolderId, Join(root, path))?.File is { } file
            ? RowOf(root, file, edited)
            : new KnowledgeDocumentRow { Path = path, Name = Path.GetFileName(path) };
    }

    /// <summary>Sets a document's labels and attribution through the engine once the folder has been read.</summary>
    internal async Task LabelAsync(
        string agent, string path, string subject, string kind, FileAttribution? attribution, CancellationToken cancellationToken)
    {
        var root = engine.GetCollection(FolderId, agent)!.Spec.Root;
        var absolute = Join(root, path);
        if (subject.Length > 0 || kind.Length > 0)
            await engine.SetFileLabelsAsync(agent, FolderId, absolute, subject, kind, cancellationToken);
        if (attribution is not null)
            await engine.SetAttributionAsync(agent, FolderId, absolute, attribution, cancellationToken);
    }

    private static HarnessError? Refusal(FolderWrite written) => written.Outcome switch
    {
        FolderOutcome.Done => null,
        FolderOutcome.Taken => LocalHarness.Error(HarnessErrors.Conflict, written.Sentence),
        FolderOutcome.Missing => LocalHarness.Error(HarnessErrors.NotFound, written.Sentence),
        _ => LocalHarness.Error(HarnessErrors.BadRequest, written.Sentence),
    };

    // A path that names a Markdown document: with no extension it gets .md.
    private static string? MarkdownPath(string? path)
    {
        if (AgentFolder.Segments(path) is not { } parts)
            return path;
        var name = parts[^1];
        if (!name.Contains('.'))
            name += ".md";
        else if (!AgentFolder.IsMarkdown(name))
            return null;
        parts[^1] = name;
        return string.Join('/', parts);
    }

    /// <summary>
    /// Where the knowledge already holds a section of that heading, in words ("the document x.md"); null when it does not.
    /// Looked for by the heading's words among the passages of every source of the agent.
    /// </summary>
    public async Task<string?> HeldAsync(string agent, string heading, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        var wanted = KnowledgeSubjects.Words(heading);
        if (wanted.Count == 0)
            return null;
        var found = await engine.SearchAsync(new SearchRequest(heading, SearchCallers.Model, [], 8) { Owner = agent }, cancellationToken);
        foreach (var hit in found.Hits)
        {
            var title = KnowledgeSubjects.Words(hit.Title);
            if (title.Count >= wanted.Count && title.Skip(title.Count - wanted.Count).SequenceEqual(wanted))
                return $"{hit.Path}";
        }

        return null;
    }

    // ---- the machine's directories -------------------------------------------------------------

    /// <summary>The directories under <paramref name="path"/>; each says whether it is a source of the agent, or inside or above one.</summary>
    public async Task<Answer<KnowledgeBrowse>> BrowseAsync(string agent, string? path, CancellationToken cancellationToken)
    {
        await FolderAsync(agent, cancellationToken);
        var at = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!Path.IsPathRooted(at))
            return Answer<KnowledgeBrowse>.Refused(HarnessErrors.BadRequest, "A directory is named by its absolute path.");
        at = at == "/" ? at : at.TrimEnd('/');
        var roots = engine.ListCollections(agent).Select(c => c.Spec.Root.TrimEnd('/')).ToList();
        bool Marked(string directory) => roots.Any(r =>
            r == directory || r.StartsWith(directory + "/", StringComparison.Ordinal) || directory.StartsWith(r + "/", StringComparison.Ordinal));

        if (hosted is not null)
        {
            if (hosted.Browse(at) is not { } listed)
                return Answer<KnowledgeBrowse>.Refused(HarnessErrors.NotFound, $"\"{at}\" is not a directory.");
            return Answer<KnowledgeBrowse>.Of(new KnowledgeBrowse
            {
                Path = at,
                Parent = at == "/" ? null : ParentDirectory(at),
                Entries = [.. listed.Select(e => { e.Added = Marked(e.Path.TrimEnd('/')); return e; })],
            });
        }

        if (!Directory.Exists(at))
            return Answer<KnowledgeBrowse>.Refused(HarnessErrors.NotFound, $"\"{at}\" is not a directory.");
        var entries = new List<KnowledgeBrowseEntry>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(at).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(directory);
                if (name.StartsWith('.'))
                    continue;
                entries.Add(new KnowledgeBrowseEntry
                {
                    Name = name,
                    Path = directory,
                    Files = CountFiles(directory),
                    Added = Marked(directory),
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Answer<KnowledgeBrowse>.Refused(HarnessErrors.BadRequest, $"\"{at}\" cannot be listed.");
        }

        return Answer<KnowledgeBrowse>.Of(new KnowledgeBrowse { Path = at, Parent = at == "/" ? null : ParentDirectory(at), Entries = entries });
    }

    private static string ParentDirectory(string path) => Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : "/";

    private static int? CountFiles(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- bytes, for the picture reader -----------------------------------------------------------

    /// <summary>The bytes of a file of a source, read through its source; null when it cannot be read.</summary>
    internal async Task<byte[]?> BytesAsync(string agent, string source, string path, CancellationToken cancellationToken)
    {
        if (engine.GetCollection(source, agent) is not { } found)
            return null;
        if (hosted?.SourceOf(found.Spec) is { } own)
            return await own.ReadAsync(path, cancellationToken);
        var root = found.Spec.Root.TrimEnd('/') + "/";
        // The engine names a file under the root; a path that leaves it is no file of the source.
        if (!PathForm.Held(Path.GetFullPath(path)).StartsWith(root, StringComparison.Ordinal))
            return null;
        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The path of a file of one of the agent's sources in the file space the model reads: <c>/knowledge/&lt;source&gt;/&lt;path&gt;</c>, and
    /// for a file of the person's own the path the system knows it by, which the file space takes as well.
    /// </summary>
    public string DisplayPath(string agent, string source, string absolute) =>
        engine.GetCollection(source, agent) is { } found
            ? personFiles && source != FolderId ? PathForm.Shown(absolute) : $"{MountPath}/{source}/{Relative(found.Spec.Root, absolute)}"
            : absolute;

    /// <summary>
    /// Where a person's file stands in the mount, by the path the system knows it by (<c>/C:/Users/…</c>, as a path begins in the file
    /// space); null when it is in none of the folders added.
    /// </summary>
    public string? InsideOf(string agent, string path)
    {
        if (!personFiles)
            return null;
        var windows = OperatingSystem.IsWindows();
        path = windows ? path.TrimStart('/') : path;
        var same = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var spec in engine.ListCollections(agent).Select(c => c.Spec).Where(s => s.Name != FolderId))
        {
            if (path.Equals(spec.Root.TrimEnd('/'), same))
                return spec.Name;
            if (path.StartsWith(spec.Root.TrimEnd('/') + "/", same))
                return $"{spec.Name}/{path[(spec.Root.TrimEnd('/').Length + 1)..]}";
        }

        return null;
    }

    /// <summary>The path of the agent's knowledge in the file space of a turn.</summary>
    public const string MountPath = "/knowledge";

    // ---- helpers -----------------------------------------------------------------------------

    internal IReadOnlyList<CollectionFile> AllFiles(string agent, string source, string? prefix)
    {
        var files = new List<CollectionFile>();
        for (var offset = 0; ; offset += Page)
        {
            var page = engine.ListFiles(agent, source, prefix, null, offset, Page);
            if (page is null)
                break;
            files.AddRange(page.Files);
            if (page.Files.Count < Page || files.Count >= page.Total)
                break;
        }

        return files;
    }

    private static IEnumerable<string> DiskFolders(CollectionSpec spec, string directory)
    {
        var skipped = new FileSystemSourceOptions().SkippedFolders.ToHashSet(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
            return [];
        try
        {
            return Directory.EnumerateDirectories(directory)
                .Where(d => new DirectoryInfo(d).LinkTarget is null)
                .Select(d => Path.GetFileName(d))
                .Where(n => !n.StartsWith('.') && !skipped.Contains(n))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A path inside a source: plain names, none hidden and none of <c>.</c> or <c>..</c>, so it cannot leave the root.</summary>
    internal static bool PlainRelative(string path) =>
        path.Trim('/').Split('/').All(p => p.Length > 0 && p is not "." and not ".." && !p.Contains('\\') && !p.Any(char.IsControl));

    internal static string Join(string root, string relative) => root.TrimEnd('/') + "/" + relative.Trim('/');

    internal static string Relative(string root, string absolute)
    {
        var prefix = root.TrimEnd('/') + "/";
        return absolute.StartsWith(prefix, StringComparison.Ordinal) ? absolute[prefix.Length..] : absolute;
    }

    private static string ParentOf(string relative) => relative.Contains('/') ? relative[..relative.LastIndexOf('/')] : "";

    // The path an exact rule names (anchored, with its special characters escaped); null for any other rule.
    private static string? ExactPathOf(string rule)
    {
        if (!rule.StartsWith('/'))
            return null;
        var path = new StringBuilder();
        for (var i = 1; i < rule.Length; i++)
        {
            if (rule[i] == '\\' && i + 1 < rule.Length)
                path.Append(rule[++i]);
            else if (rule[i] is '*' or '?')
                return null;
            else
                path.Append(rule[i]);
        }

        return path.ToString();
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
