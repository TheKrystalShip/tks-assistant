using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using FileKinds = TheKrystalShip.Agent.Contracts.FileKinds;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// The index of an agent's indexed mount (<see cref="AgentMount.Indexed"/>), kept by tks-embedding's engine
/// (<see cref="MountIndex"/>) under the owner its scope names (<see cref="OwnerOf"/>): the steps the host calls when it
/// has the means, asking the mount what changed (<see cref="SyncAsync"/>), the quick pass that gives every picture a
/// vector and every document its text and a head vector (<see cref="EmbedAsync"/>), and, only when the person turned
/// descriptions on, the slow pass in which the image reader writes descriptions (<see cref="DescribeAsync"/>); and the
/// person's calls on the index.
/// </summary>
/// <remarks>
/// The slow pass is the harness's: it reuses the memory's reading of a picture (<see cref="MemoryReading"/>), one request
/// with the picture and no tools, no conversation, bounded in length and stopped when it loops, and splits its answer into
/// what the picture is and the text it holds before the index keeps it.
/// </remarks>
internal sealed class FileIndexer(
    EmbeddingEngine engine, TheKrystalShip.Embedding.ITextEmbedder embedder, ProfileRegistry registry, MountReach mounts,
    PictureReading reading, ILlmAgent agent, IOptions<HarnessOptions> options, IOptions<LlmBackendOptions> backend, TurnZone zones,
    TimeProvider clock, ILogger<FileIndexer> logger)
{
    /// <summary>How many files in a row the host may fail to answer before the slow pass gives up.</summary>
    private const int MaxFailures = 3;

    /// <summary>The first part of the owner of a mount's index kept for everyone the agent serves.</summary>
    internal const string Everyone = "@everyone";

    private HarnessOptions Options => options.Value;

    private MountIndex Index => engine.Mounts;

    // ---- the mount ----------------------------------------------------------------------------

    private AgentMount? MountOf(string plugin) => registry.Current(plugin)?.Profile.Mount is { Indexed: true } mount ? mount : null;

    /// <summary>
    /// Whose index of <paramref name="plugin"/>'s mount <paramref name="subject"/> reads: their own under the agent, or the
    /// agent's one for everyone when the mount's scope is shared.
    /// </summary>
    internal static ItemOwner OwnerOf(AgentMount mount, string plugin, string subject) =>
        mount.IndexScope == MountIndexScopes.Shared ? new ItemOwner(Everyone, plugin) : new ItemOwner(subject, plugin);

    // The index the person's own calls read: the mount's, or their own when the agent declares no indexed mount now, so
    // what they wrote stays theirs to see and forget.
    private ItemOwner PersonsOwner(string plugin, string subject) =>
        MountOf(plugin) is { } mount ? OwnerOf(mount, plugin, subject) : new ItemOwner(subject, plugin);

    private static Answer<T> NoMount<T>() => Answer<T>.Refused(HarnessErrors.BadRequest, "The agent has no indexed mount.");

    private static Answer<T> NoSubject<T>() => Answer<T>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");

    private static string Code(MountRefusal refusal) => refusal.Code switch
    {
        MountRefusals.NotFound => HarnessErrors.NotFound,
        MountRefusals.Unavailable => HarnessErrors.BackendUnavailable,
        _ => HarnessErrors.BadRequest,
    };

    private static Answer<TOut> From<TIn, TOut>(MountResult<TIn> result, Func<TIn, TOut> map) =>
        result.Refusal is { } refusal ? Answer<TOut>.Refused(Code(refusal), refusal.Message) : Answer<TOut>.Of(map(result.Value!));

    // ---- the passes ---------------------------------------------------------------------------

    /// <summary>
    /// Asks the mount what changed since the harness last asked, page after page, and brings the index up to it: the files
    /// that changed wait to be read, the files gone lose their rows.
    /// </summary>
    public async Task<Answer<FileIndexSync>> SyncAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexSync>();
        if (MountOf(plugin) is not { } mount)
            return NoMount<FileIndexSync>();
        if (!mounts.Reaches(plugin))
            return Answer<FileIndexSync>.Refused(HarnessErrors.BackendUnavailable, "The agent's files cannot be reached from here.");
        return From(
            await Index.SyncAsync(OwnerOf(mount, plugin, subject), new MountSource(mounts, plugin, subject), Math.Max(1, Options.FileChangesPage), cancellationToken),
            Sync);
    }

    /// <summary>
    /// The quick pass: for up to <paramref name="limit"/> files that wait, newest first, a picture's vector from its bytes,
    /// a document's or text file's text, and the vector of a file's name and text; the next call takes up the rest.
    /// </summary>
    public async Task<Answer<FileIndexProgress>> EmbedAsync(string plugin, string subject, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexProgress>();
        if (MountOf(plugin) is not { } mount)
            return NoMount<FileIndexProgress>();
        return From(
            await Index.EmbedAsync(OwnerOf(mount, plugin, subject), new MountSource(mounts, plugin, subject), limit, cancellationToken),
            Progress);
    }

    /// <summary>
    /// The slow pass: the image reader writes a description of up to <paramref name="limit"/> pictures that have none,
    /// newest first, or of the one picture <paramref name="path"/> names; each is embedded as text once written. Refused
    /// while descriptions are off, unless one picture is asked for. A reading is one request with the picture and no
    /// tools, never a conversation.
    /// </summary>
    public async Task<Answer<FileIndexProgress>> DescribeAsync(
        string plugin, string subject, int limit, string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexProgress>();
        if (MountOf(plugin) is not { } mount)
            return NoMount<FileIndexProgress>();
        // One picture the person asked for is described whatever the switch says; the pass describes only with it on.
        if (path is null && !Options.DescribePictures)
            return Answer<FileIndexProgress>.Refused(HarnessErrors.BadRequest, "Describing pictures is off.");
        if (!await reading.ReadsAsync(cancellationToken))
            return Answer<FileIndexProgress>.Refused(HarnessErrors.BadRequest, "There is no image reader, so no picture is described.");

        var owner = OwnerOf(mount, plugin, subject);
        var asked = await Index.PicturesToDescribeAsync(owner, path, cancellationToken);
        if (asked.Refusal is { } refusal)
            return Answer<FileIndexProgress>.Refused(Code(refusal), refusal.Message);

        var waiting = asked.Value!;
        var family = registry.Current(plugin)?.Family;
        var zone = await zones.ResolveAsync(subject, null, cancellationToken);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var model = reading.ReaderModel ?? backend.Value.Model;
        int done = 0, failures = 0;
        foreach (var picture in waiting.Take(Math.Max(0, limit)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await DescribeOneAsync(plugin, subject, owner, picture, family, today, model, cancellationToken))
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
        string plugin, string subject, ItemOwner owner, string path, string? family, DateOnly today, string model, CancellationToken cancellationToken)
    {
        var bytes = await mounts.BytesAsync(plugin, subject, path, cancellationToken);
        if (bytes.IsFailure)
        {
            logger.LogInformation("Could not read the bytes of {Path} to describe it: {Reason}", path, bytes.Error);
            return false;
        }

        var attached = new StoredAttachment(
            new TurnAttachment
            {
                Id = "a_" + Guid.NewGuid().ToString("N"), Kind = TurnAttachment.Image, Name = path[(path.LastIndexOf('/') + 1)..],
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
            logger.LogInformation("The image reader could not describe {Path}", path);
            return false;
        }

        // A person who wrote a description while the reader read keeps theirs, and the picture counts as described.
        var (body, what, _) = MemoryReading.Split(RepetitionWatch.WithoutLoop(answer.Text));
        await Index.WriteReadingAsync(owner, path, what, body, model, cancellationToken);
        return true;
    }

    // ---- the person's side ---------------------------------------------------------------------

    /// <summary>The index's counts by kind and a page of its rows, newest first, of <paramref name="kind"/> when one is given.</summary>
    public Task<Answer<FileIndexList>> ListAsync(
        string plugin, string subject, string? kind, int offset, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Task.FromResult(NoSubject<FileIndexList>());
        var mount = MountOf(plugin);
        var listed = Index.List(
            PersonsOwner(plugin, subject), string.IsNullOrEmpty(kind) ? null : MountSource.ToIndex(kind), offset, limit, Options.DescribePictures);
        return Task.FromResult(Answer<FileIndexList>.Of(new FileIndexList
        {
            Mount = mount?.Path ?? "",
            Counts = [.. listed.Counts.Select(c => new FileIndexCount
            {
                Kind = MountSource.ToWire(c.Kind), Total = c.Total, Read = c.Read, Waiting = c.Waiting, Embedded = c.Embedded,
            })],
            Rows = [.. listed.Rows.Select(RowOf)],
            More = listed.More,
            Describing = Options.DescribePictures,
            EmbeddingModel = embedder.Model,
            EmbedsPictures = Index.EmbedsPictures,
        }));
    }

    /// <summary>One row, with its whole text.</summary>
    public Task<Answer<FileIndexRow>> ReadRowAsync(string plugin, string subject, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Task.FromResult(NoSubject<FileIndexRow>());
        return Task.FromResult(From(Index.Row(PersonsOwner(plugin, subject), path), RowOf));
    }

    /// <summary>
    /// Writes a picture's, a video's or another file's description as the person's, which a reading never replaces. A
    /// document's text is its own, and nothing is written over it.
    /// </summary>
    public async Task<Answer<FileIndexRow>> WriteDescriptionAsync(
        string plugin, string subject, string path, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>();
        return From(await Index.WriteDescriptionAsync(PersonsOwner(plugin, subject), path, text, cancellationToken), RowOf);
    }

    /// <summary>
    /// Has <paramref name="path"/> read again, or every file read by a reader or for its text when it is null. A
    /// description the person wrote stays: they delete it first to have the file read again.
    /// </summary>
    public async Task<Answer<FileIndexSync>> RereadAsync(string plugin, string subject, string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexSync>();
        return From(await Index.RereadAsync(PersonsOwner(plugin, subject), path, cancellationToken), Sync);
    }

    /// <summary>Deletes a file's description; nothing reads the file again until the person asks.</summary>
    public async Task<HarnessError?> ForgetDescriptionAsync(string plugin, string subject, string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>().Refusal;
        return await Index.ForgetDescriptionAsync(PersonsOwner(plugin, subject), path, cancellationToken) is { } refusal
            ? LocalHarness.Error(Code(refusal), refusal.Message)
            : null;
    }

    /// <summary>
    /// Deletes the whole index the person reads; the mount's files are untouched. An index the agent keeps for everyone is
    /// not one person's to delete.
    /// </summary>
    public async Task<HarnessError?> DeleteAsync(string plugin, string subject, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject<FileIndexRow>().Refusal;
        if (MountOf(plugin) is { IndexScope: MountIndexScopes.Shared })
            return LocalHarness.Error(HarnessErrors.BadRequest, "The index is the agent's, kept for everyone it serves; one person does not delete it.");
        await Index.DeleteAsync(PersonsOwner(plugin, subject), cancellationToken);
        return null;
    }

    private static FileIndexSync Sync(MountSync sync) => new() { Changed = sync.Changed, Removed = sync.Removed, Total = sync.Total };

    private static FileIndexProgress Progress(MountProgress progress) => new() { Done = progress.Done, Waiting = progress.Waiting };

    private static FileIndexRow RowOf(MountRow row) => new()
    {
        Path = row.Path,
        Version = row.Version,
        Kind = MountSource.ToWire(row.Kind),
        MimeType = row.MimeType,
        Day = row.Day,
        Place = row.Place,
        Size = row.Size,
        Text = row.Text,
        TextBy = row.TextBy,
        TextModel = row.TextModel,
        TextAt = row.TextAt,
        Read = row.Read,
        Embedded = row.Embedded,
    };
}
