using System.Globalization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;
using TheKrystalShip.Llm.Models;

using Models = TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// Fills and keeps the index of an agent's indexed mount (<see cref="AgentMount.Indexed"/>) for a person, in three steps the
/// host calls when it has the means: asking the mount what changed (<see cref="SyncAsync"/>), the quick pass that gives
/// every picture a vector and every document its text and a head vector (<see cref="EmbedAsync"/>), and, only when the
/// person turned descriptions on, the slow pass in which the image reader writes descriptions (<see cref="DescribeAsync"/>).
/// It also answers the person's calls on the index.
/// </summary>
/// <remarks>
/// <para>
/// A row follows its file: a file the mount no longer holds loses its row, and one whose version changed is read again
/// unless its description is the person's. What a row still needs is never recorded as a state of its own; it is read off
/// the row and its vectors (<see cref="Needs"/>), so a change of embedding model or of a row's text queues exactly the work
/// that is stale.
/// </para>
/// <para>
/// A picture's vector is made from its bytes by the embedding model, when it embeds pictures; a row's text vector is made from
/// its name and its text (a document's opening, a picture's description), cut to <see cref="DocumentChars"/>, so a
/// document is found by what it is called and what it begins with. The slow pass reuses the memory's reading of a picture
/// (<see cref="MemoryReading"/>): one request with the picture and no tools, no conversation, bounded in length and stopped
/// when it loops.
/// </para>
/// </remarks>
internal sealed class FileIndexer(
    IFileIndexStore store, ITextEmbedder embedder, ProfileRegistry registry, MountReach mounts, PictureReading reading,
    ILlmAgent agent, IOptions<HarnessOptions> options, IOptions<LlmBackendOptions> backend, TurnZone zones, TimeProvider clock,
    ILogger<FileIndexer> logger)
{
    /// <summary>The most characters of a file's text that are embedded with its name.</summary>
    internal const int DocumentChars = 2000;

    /// <summary>A stable hash of what is embedded: FNV-1a over its title and text.</summary>
    internal static string TextHash(EmbeddingInput input)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes($"{input.Title}\n{input.Text}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The cosine of two vectors; 0 when their lengths differ or either is all zeros.</summary>
    internal static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>The most characters of a file's own text the index keeps.</summary>
    internal const int MaxTextChars = 200_000;

    /// <summary>The longest description a person writes.</summary>
    internal const int MaxDescriptionChars = 4000;

    /// <summary>How many files in a row the host may fail to answer before a pass gives up.</summary>
    private const int MaxFailures = 3;

    private const int DefaultPage = 100;
    private const int MaxPage = 500;

    private HarnessOptions Options => options.Value;

    // ---- the mount ----------------------------------------------------------------------------

    private AgentMount? MountOf(string plugin) => registry.Current(plugin)?.Profile.Mount is { Indexed: true } mount ? mount : null;

    private static Answer<T> NoMount<T>() => Answer<T>.Refused(HarnessErrors.BadRequest, "The agent has no indexed mount.");

    private static Answer<T> NoSubject<T>() => Answer<T>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");

    // ---- sync ---------------------------------------------------------------------------------

    /// <summary>
    /// Asks the mount what changed since the harness last asked, page after page, and brings the index up to it: the files
    /// that changed wait to be read, the files gone lose their rows. A page is kept before the next is asked, so a pass that
    /// stops takes up where it did.
    /// </summary>
    public async Task<Answer<FileIndexSync>> SyncAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexSync>();
        if (MountOf(plugin) is null)
            return NoMount<FileIndexSync>();
        if (!mounts.Reaches(plugin))
            return Answer<FileIndexSync>.Refused(HarnessErrors.BackendUnavailable, "The agent's files cannot be reached from here.");

        int changed = 0, removed = 0;
        var cursor = await store.CursorAsync(subject, plugin, cancellationToken);
        // A mount that answers more every time would never end; a page that moves nothing ends the pass.
        for (var page = 0; page < 10_000; page++)
        {
            var asked = await mounts.ChangesAsync(plugin, subject, new FilesChangesRequest { Since = cursor, Limit = Math.Max(1, Options.FileChangesPage) }, cancellationToken);
            if (asked.IsFailure)
                return Answer<FileIndexSync>.Refused(HarnessErrors.BackendUnavailable, asked.Error);

            var answer = asked.Value!;
            var entries = answer.Changed
                .Where(c => c.Path.Length > 0 && c.Version.Length > 0)
                .Select(c => new FileIndexEntry(c.Path, c.Version, c.Kind, c.MimeType, DayOf(c.Day), c.Place, c.Size))
                .ToList();
            var (made, gone) = await store.ApplyAsync(subject, plugin, entries, answer.Removed, answer.Cursor, cancellationToken);
            changed += made;
            removed += gone;
            if (!answer.More || answer.Cursor is null || answer.Cursor == cursor)
                break;
            cursor = answer.Cursor;
        }

        return Answer<FileIndexSync>.Of(new FileIndexSync
        {
            Changed = changed, Removed = removed, Total = await store.CountAsync(subject, plugin, cancellationToken),
        });
    }

    private static string? DayOf(string? day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    // ---- what a row still needs ----------------------------------------------------------------

    /// <summary>What a row still needs, read off the row and the hashes its vectors were made from.</summary>
    internal readonly record struct Need(bool Read, bool PictureVector, bool TextVector)
    {
        public bool Any => Read || PictureVector || TextVector;
    }

    private sealed class Hashes(string? model, bool pictures, IReadOnlyDictionary<string, string> picture, IReadOnlyDictionary<string, string> text)
    {
        public string? Model => model;

        public bool Pictures => pictures;

        public IReadOnlyDictionary<string, string> Picture => picture;

        public IReadOnlyDictionary<string, string> Text => text;
    }

    private async Task<Hashes> HashesAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (embedder.Model is not { } model)
            return new Hashes(null, false, new Dictionary<string, string>(), new Dictionary<string, string>());
        var pictures = embedder.EmbedsPictures;
        return new Hashes(
            model, pictures,
            pictures ? await store.VectorHashesAsync(subject, plugin, FileVectorKinds.Picture, model, cancellationToken) : new Dictionary<string, string>(),
            await store.VectorHashesAsync(subject, plugin, FileVectorKinds.Text, model, cancellationToken));
    }

    /// <summary>
    /// What <paramref name="row"/> still needs: a document or text file needs its text read; a picture needs its own vector
    /// when the embedding model embeds pictures; a row with text needs its text vector. A video or any other file needs
    /// nothing: it is found by its name.
    /// </summary>
    private static Need Needs(FileIndexEntry row, Hashes held)
    {
        // A file that failed at this version waits until it changes or is asked for again.
        if (row.Failed is { } failed && failed == row.Version)
            return new Need(false, false, false);

        var reads = row.Kind is FileKinds.Document or FileKinds.File;
        var read = reads && row.TextBy is null;
        var pictureVector = row.Kind == FileKinds.Picture && held.Pictures && held.Model is not null
            && !(held.Picture.TryGetValue(row.Path, out var picture) && picture == row.Version);
        // A document or text file is embedded by its name and text once its text is read; a picture by its description.
        var embedsText = held.Model is not null && row.TextBy is not null && row.EmbedHash is not null
            && (row.Kind is FileKinds.Picture or FileKinds.Document or FileKinds.File);
        var textVector = embedsText && !(held.Text.TryGetValue(row.Path, out var text) && text == row.EmbedHash);
        return new Need(read, pictureVector, textVector);
    }

    // ---- the quick pass ------------------------------------------------------------------------

    /// <summary>
    /// The quick pass: for up to <paramref name="limit"/> files that wait, newest first, a picture's vector from its bytes, a
    /// document's or text file's text, and the vector of a row's name and text. Stops when the embedding model is not ready,
    /// or after a few files the mount would not answer; the next call takes up the rest. A picture the model does not embed
    /// now (an app's GPU held by its language model) waits, and the pass goes on with the files that need no picture vector.
    /// </summary>
    public async Task<Answer<FileIndexProgress>> EmbedAsync(string plugin, string subject, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexProgress>();
        if (MountOf(plugin) is null)
            return NoMount<FileIndexProgress>();

        var held = await HashesAsync(plugin, subject, cancellationToken);
        var waiting = (await store.ListAsync(subject, plugin, null, cancellationToken))
            .Select(row => (Row: row, Need: Needs(row, held))).Where(w => w.Need.Any).ToList();
        int done = 0, failures = 0;
        var picturesWait = false;
        foreach (var (listed, need) in waiting.Take(Math.Max(0, limit)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (picturesWait && need.PictureVector)
                continue;
            var outcome = await EmbedRowAsync(plugin, subject, listed.Path, held, cancellationToken);
            if (outcome == RowOutcome.NotReady)
                break;
            if (outcome == RowOutcome.PictureNotReady)
            {
                picturesWait = true;
                continue;
            }
            if (outcome == RowOutcome.Failed)
            {
                await store.MarkFailedAsync(subject, plugin, listed.Path, listed.Version, cancellationToken);
                if (++failures >= MaxFailures)
                    break;
            }
            if (outcome == RowOutcome.Done)
            {
                done++;
                failures = 0;
            }
        }

        return Answer<FileIndexProgress>.Of(new FileIndexProgress { Done = done, Waiting = waiting.Count - done });
    }

    private enum RowOutcome { Done, Failed, NotReady, PictureNotReady }

    private async Task<RowOutcome> EmbedRowAsync(string plugin, string subject, string path, Hashes held, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
            return RowOutcome.Failed;
        var need = Needs(row, held);

        if (need.Read)
        {
            if (await ReadTextAsync(plugin, subject, row, cancellationToken) is not { } read)
                return RowOutcome.Failed;
            row = read;
        }

        if (need.PictureVector)
        {
            var bytes = await mounts.BytesAsync(plugin, subject, path, cancellationToken);
            if (bytes.IsFailure)
            {
                logger.LogInformation("Could not read the bytes of {Path} to embed it: {Reason}", path, bytes.Error);
                return RowOutcome.Failed;
            }

            if (await embedder.PictureAsync(bytes.Value!.MimeType, bytes.Value.Data, cancellationToken) is not { } made)
                return RowOutcome.PictureNotReady;
            await store.SetVectorAsync(subject, plugin, path, FileVectorKinds.Picture, new FileVector(path, made.Model, row.Version, made.Vector), cancellationToken);
        }

        if (row.TextBy is not null && row.EmbedHash is not null && held.Model is not null
            && row.Kind is FileKinds.Picture or FileKinds.Document or FileKinds.File)
        {
            if (!(held.Text.TryGetValue(path, out var hash) && hash == row.EmbedHash)
                && await EmbedTextAsync(plugin, subject, row, cancellationToken) == false)
                return RowOutcome.NotReady;
        }

        return RowOutcome.Done;
    }

    // The text of a document or a text file, read through the mount and kept as the file's own. A PDF that cannot be read,
    // or has no text layer, keeps no text and is found by its name; it is not read again until it changes.
    private async Task<FileIndexEntry?> ReadTextAsync(string plugin, string subject, FileIndexEntry row, CancellationToken cancellationToken)
    {
        string text;
        if (row.Kind == FileKinds.Document)
        {
            var bytes = await mounts.BytesAsync(plugin, subject, row.Path, cancellationToken);
            if (bytes.IsFailure)
            {
                logger.LogInformation("Could not read the bytes of {Path}: {Reason}", row.Path, bytes.Error);
                return null;
            }

            text = DocumentText.Pages(bytes.Value!.Data) is { } pages && !DocumentText.IsScan(pages) ? DocumentText.Join(pages) : "";
        }
        else
        {
            var content = await mounts.ContentAsync(plugin, subject, row.Path, cancellationToken);
            if (content.IsFailure)
            {
                logger.LogInformation("Could not read {Path}: {Reason}", row.Path, content.Error);
                return null;
            }

            text = content.Value!.Content;
        }

        if (text.Length > MaxTextChars)
            text = text[..MaxTextChars];
        var hash = TextHash(Head(row.Path, text));
        await store.SetTextAsync(subject, plugin, row.Path, text, FileTextSources.Document, null, hash, null, cancellationToken);
        return row with { Text = text, TextBy = FileTextSources.Document, EmbedHash = hash };
    }

    /// <summary>What a row's text vector is made from: its name and the opening of its text.</summary>
    internal static EmbeddingInput Head(string path, string text) =>
        new(EmbeddingKinds.Document, text.Length > DocumentChars ? text[..DocumentChars] : text, path[(path.LastIndexOf('/') + 1)..]);

    // Embeds a row's name and text; false when the embedding model is not ready.
    private async Task<bool> EmbedTextAsync(string plugin, string subject, FileIndexEntry row, CancellationToken cancellationToken)
    {
        var input = Head(row.Path, row.Text ?? "");
        if (await embedder.EmbedAsync(input, cancellationToken) is not { } made)
            return false;
        await store.SetVectorAsync(subject, plugin, row.Path, FileVectorKinds.Text, new FileVector(row.Path, made.Model, TextHash(input), made.Vector), cancellationToken);
        return true;
    }

    // ---- the slow pass -------------------------------------------------------------------------

    /// <summary>
    /// The slow pass: the image reader writes a description of up to <paramref name="limit"/> pictures that have none,
    /// newest first, and each is embedded as text once written. Refused while descriptions are off. A reading is one request
    /// with the picture and no tools, never a conversation.
    /// </summary>
    public async Task<Answer<FileIndexProgress>> DescribeAsync(
        string plugin, string subject, int limit, string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexProgress>();
        if (MountOf(plugin) is null)
            return NoMount<FileIndexProgress>();
        // One picture the person asked for is described whatever the switch says; the pass describes only with it on.
        if (path is null && !Options.DescribePictures)
            return Answer<FileIndexProgress>.Refused(HarnessErrors.BadRequest, "Describing pictures is off.");
        if (!await reading.ReadsAsync(cancellationToken))
            return Answer<FileIndexProgress>.Refused(HarnessErrors.BadRequest, "There is no image reader, so no picture is described.");

        List<FileIndexEntry> waiting;
        if (path is not null)
        {
            if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { Kind: FileKinds.Picture } one)
                return Answer<FileIndexProgress>.Refused(HarnessErrors.NotFound, $"The index holds no picture at {path}.");
            if (one.TextBy == FileTextSources.Person)
                return Answer<FileIndexProgress>.Refused(HarnessErrors.BadRequest, "The person wrote this picture's description; no reading replaces it.");
            if (one.TextBy is not null)
                await store.ResetTextAsync(subject, plugin, path, includingPerson: false, cancellationToken);
            waiting = [one with { Text = null, TextBy = null }];
        }
        else
        {
            waiting = [.. (await store.ListAsync(subject, plugin, null, cancellationToken))
                .Where(r => r.Kind == FileKinds.Picture && r.TextBy is null)];
        }
        var family = registry.Current(plugin)?.Family;
        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var model = reading.ReaderModel ?? backend.Value.Model;
        int done = 0, failures = 0;
        foreach (var picture in waiting.Take(Math.Max(0, limit)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var described = await DescribeOneAsync(plugin, subject, picture, family, today, model, cancellationToken);
            if (described)
            {
                done++;
                failures = 0;
            }
            else if (++failures >= MaxFailures)
            {
                break;
            }
        }

        return Answer<FileIndexProgress>.Of(new FileIndexProgress { Done = done, Waiting = waiting.Count - done });
    }

    private async Task<bool> DescribeOneAsync(
        string plugin, string subject, FileIndexEntry picture, string? family, DateOnly today, string model, CancellationToken cancellationToken)
    {
        var bytes = await mounts.BytesAsync(plugin, subject, picture.Path, cancellationToken);
        if (bytes.IsFailure)
        {
            logger.LogInformation("Could not read the bytes of {Path} to describe it: {Reason}", picture.Path, bytes.Error);
            return false;
        }

        var attached = new StoredAttachment(
            new TurnAttachment
            {
                Id = "a_" + Guid.NewGuid().ToString("N"), Kind = TurnAttachment.Image, Name = picture.Path[(picture.Path.LastIndexOf('/') + 1)..],
                MimeType = bytes.Value!.MimeType, Size = bytes.Value.Data.Length,
            },
            ConversationKeys.ScopeOf(subject), null, bytes.Value.Data);
        var run = await agent.RunAsync(new AgentTurn
        {
            Plugin = plugin,
            ConversationId = $"file-reading:{Guid.NewGuid():N}",
            UserPrompt = MemoryReading.RequestOn(today),
            Attachments = [attached],
            SystemPrompt = MemoryReading.System,
            Tools = [],
            Ephemeral = true,
            Unattended = true,
            PromptFamily = family,
            MaxReplyTokens = Options.FileDescriptionTokens,
        }, cancellationToken);
        if (!run.IsSuccess || run.Value is not { } answer)
        {
            logger.LogInformation("The image reader could not describe {Path}", picture.Path);
            return false;
        }

        var (body, what, _) = MemoryReading.Split(RepetitionWatch.WithoutLoop(answer.Text));
        var text = Description(what, body);
        var hash = text.Length == 0 ? null : TextHash(Head(picture.Path, text));
        // A person who wrote a description while the reader read keeps theirs.
        if (await store.GetAsync(subject, plugin, picture.Path, cancellationToken) is not { TextBy: null })
            return true;
        await store.SetTextAsync(subject, plugin, picture.Path, text, FileTextSources.Reader, model, hash, clock.GetUtcNow(), cancellationToken);
        if (hash is not null && embedder.Model is not null)
            await EmbedTextAsync(plugin, subject, picture with { Text = text }, cancellationToken);
        return true;
    }

    /// <summary>A reading as the index keeps it: what the picture is on a line of its own, then the text it holds.</summary>
    internal static string Description(string? what, string body) =>
        string.Join('\n', new[] { what, body }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));

    // ---- the person's side ---------------------------------------------------------------------

    /// <summary>The index's counts by kind and a page of its rows, newest first, of <paramref name="kind"/> when one is given.</summary>
    public async Task<Answer<FileIndexList>> ListAsync(
        string plugin, string subject, string? kind, int offset, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexList>();
        var held = await HashesAsync(plugin, subject, cancellationToken);
        var rows = await store.ListAsync(subject, plugin, [FileKinds.Picture], cancellationToken);
        var gives = new Gives(Options.DescribePictures, embedder.Model is not null && embedder.EmbedsPictures);
        var counts = rows.GroupBy(r => r.Kind).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new FileIndexCount
        {
            Kind = g.Key,
            Total = g.Count(),
            Read = g.Count(r => HasAll(r, held, gives)),
            Waiting = g.Count(r => gives.Reads(r.Kind) && !HasAll(r, held, gives)),
            Embedded = g.Count(r => !Needs(r, held).Any),
        }).ToList();
        var chosen = (string.IsNullOrEmpty(kind) ? rows : [.. rows.Where(r => r.Kind == kind)]);
        var size = limit <= 0 ? DefaultPage : Math.Min(limit, MaxPage);
        var page = chosen.Skip(Math.Max(0, offset)).Take(size)
            .Select(r => RowOf(r, withText: true, held)).ToList();
        return Answer<FileIndexList>.Of(new FileIndexList
        {
            Mount = registry.Current(plugin)?.Profile.Mount?.Path ?? "",
            Counts = counts,
            Rows = page,
            More = Math.Max(0, offset) + page.Count < chosen.Count,
            Describing = Options.DescribePictures,
            EmbeddingModel = embedder.Model,
            EmbedsPictures = embedder.Model is not null && embedder.EmbedsPictures,
        });
    }

    private static bool ReadsAtAll(string kind) => kind is FileKinds.Picture or FileKinds.Document or FileKinds.File;

    private static bool IsRead(FileIndexEntry row) => !ReadsAtAll(row.Kind) || row.TextBy is not null;

    /// <summary>
    /// What the index gives each kind now: a document or text file its text and vectors, and a picture its description while
    /// descriptions are on and its vector while the embedding model embeds pictures; a picture is given nothing when neither is.
    /// </summary>
    private readonly record struct Gives(bool Describing, bool PictureVectors)
    {
        public bool Reads(string kind) => kind switch
        {
            FileKinds.Document or FileKinds.File => true,
            FileKinds.Picture => Describing || PictureVectors,
            _ => false,
        };
    }

    // A file holds everything the index gives its kind now; one that failed at its version holds what it can.
    private static bool HasAll(FileIndexEntry row, Hashes held, Gives gives)
    {
        if (!gives.Reads(row.Kind) || (row.Failed is { } failed && failed == row.Version))
            return true;
        var textTaken = (row.Kind == FileKinds.Picture && !gives.Describing) || row.TextBy is not null;
        return textTaken && !Needs(row, held).Any;
    }

    private static FileIndexRow RowOf(FileIndexEntry row, bool withText, Hashes held) => new()
    {
        Path = row.Path,
        Version = row.Version,
        Kind = row.Kind,
        MimeType = row.MimeType,
        Day = row.Day,
        Place = row.Place,
        Size = row.Size,
        Text = withText && !string.IsNullOrEmpty(row.Text) ? row.Text : null,
        TextBy = row.TextBy,
        TextModel = row.TextModel,
        TextAt = row.TextAt,
        Read = IsRead(row),
        Embedded = !Needs(row, held).Any,
    };

    /// <summary>One row, with its whole text.</summary>
    public async Task<Answer<FileIndexRow>> ReadRowAsync(string plugin, string subject, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>();
        if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
            return Answer<FileIndexRow>.Refused(HarnessErrors.NotFound, "The index holds no such file.");
        return Answer<FileIndexRow>.Of(RowOf(row, withText: true, await HashesAsync(plugin, subject, cancellationToken)));
    }

    /// <summary>
    /// Writes a picture's description as the person's, which a reading never replaces. A document's text is its own, and
    /// nothing is written over it.
    /// </summary>
    public async Task<Answer<FileIndexRow>> WriteDescriptionAsync(
        string plugin, string subject, string path, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>();
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxDescriptionChars)
            return Answer<FileIndexRow>.Refused(HarnessErrors.BadRequest, $"A description is 1 to {MaxDescriptionChars} characters.");
        if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
            return Answer<FileIndexRow>.Refused(HarnessErrors.NotFound, "The index holds no such file.");
        if (row.Kind is FileKinds.Document or FileKinds.File or FileKinds.Folder)
            return Answer<FileIndexRow>.Refused(HarnessErrors.BadRequest, "A document's text is its own; only a picture, a video or another file is described.");

        var trimmed = text.Trim();
        await store.SetTextAsync(subject, plugin, path, trimmed, FileTextSources.Person, null, TextHash(Head(path, trimmed)), clock.GetUtcNow(), cancellationToken);
        return await ReadRowAsync(plugin, subject, path, cancellationToken);
    }

    /// <summary>
    /// Has <paramref name="path"/> read again, or every file read by a reader or a document's text when it is null. A
    /// description the person wrote stays: they delete it first to have the file read again.
    /// </summary>
    public async Task<Answer<FileIndexSync>> RereadAsync(string plugin, string subject, string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexSync>();
        if (path is not null)
        {
            if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
                return Answer<FileIndexSync>.Refused(HarnessErrors.NotFound, "The index holds no such file.");
            if (row.TextBy == FileTextSources.Person)
                return Answer<FileIndexSync>.Refused(HarnessErrors.BadRequest, "The description is the person's; delete it first to have the file read again.");
        }

        var cleared = await store.ResetTextAsync(subject, plugin, path, includingPerson: false, cancellationToken);
        return Answer<FileIndexSync>.Of(new FileIndexSync { Changed = cleared, Total = await store.CountAsync(subject, plugin, cancellationToken) });
    }

    /// <summary>Deletes a picture's description; nothing reads the picture again until the person asks.</summary>
    public async Task<HarnessError?> ForgetDescriptionAsync(string plugin, string subject, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>().Refusal;
        if (await store.GetAsync(subject, plugin, path, cancellationToken) is not { } row)
            return LocalHarness.Error(HarnessErrors.NotFound, "The index holds no such file.");
        if (row.Kind is FileKinds.Document or FileKinds.File or FileKinds.Folder)
            return LocalHarness.Error(HarnessErrors.BadRequest, "A document's text is its own.");
        await store.SetTextAsync(subject, plugin, path, null, FileTextSources.None, null, null, null, cancellationToken);
        return null;
    }

    /// <summary>Deletes the whole index of the person's; the mount's files are untouched.</summary>
    public async Task<HarnessError?> DeleteAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>().Refusal;
        await store.DeleteAllAsync(subject, plugin, cancellationToken);
        return null;
    }
}
