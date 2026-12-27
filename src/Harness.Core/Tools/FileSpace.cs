using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The mounts of a conversation's file space beside the tool results the loop answers: the files the person attached
/// (<see cref="FileTools.AttachmentsPath"/>), the agent's skills (<see cref="FileTools.SkillsPath"/>), and the agent's own
/// mount, read through its hidden storage tools (<see cref="AgentFilesMount"/>). Build one per turn.
/// </summary>
internal sealed class FileSpace(
    PluginProfile profile, string plugin, string conversationKey, IReadOnlyList<StoredAttachment> turnAttachments,
    IConversationStore store, IAttachmentStore? attachments, IFileMount? knowledge = null)
{
    public const string AttachmentsAbout = "the files the person attached to this conversation";

    public const string SkillsAbout = "your skills: each skill's SKILL.md and the reference files beside it";

    /// <summary>The most pages of a scan that are files.</summary>
    private const int MaxScanPages = 40;

    /// <summary>What an agent's mount holds when its definition says nothing of it.</summary>
    public const string AgentAbout = "the agent's files";

    /// <summary>
    /// Why <paramref name="path"/> cannot be an agent's mount, or null when it can: an absolute path of plain segments,
    /// with no trailing slash, outside <c>/conversation</c> and <c>/skills</c>, which the harness keeps.
    /// </summary>
    public static string? MountProblem(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.Length == 1 || path.EndsWith('/'))
            return $"'{path}' must be an absolute path of one or more segments, such as /servers, with no trailing slash";
        if (path.Contains('\\') || path[1..].Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.Any(char.IsWhiteSpace)))
            return $"'{path}' must be made of plain segments: no empty, '.', '..' or spaced segment and no backslash";
        foreach (var kept in new[] { "/conversation", FileTools.SkillsPath, AgentKnowledge.MountPath })
            if (path == kept || path.StartsWith(kept + "/", StringComparison.Ordinal) || kept.StartsWith(path + "/", StringComparison.Ordinal))
                return $"'{path}' overlaps {kept}, which the harness keeps for every conversation";
        return null;
    }

    /// <summary>The paths of every mount a conversation of <paramref name="profile"/> has, in the order the tools name them.</summary>
    public static IReadOnlyList<string> PathsOf(PluginProfile profile)
    {
        List<string> paths = [FileTools.AttachmentsPath, FileTools.ResultsPath];
        if (profile.Skills.Count > 0)
            paths.Add(FileTools.SkillsPath);
        paths.Add(AgentKnowledge.MountPath);
        if (profile.Mount is { } mount)
            paths.Add(mount.Path);
        return paths;
    }

    /// <summary>The paths of the mounts <c>write</c> and <c>edit</c> change: the agent's, when it is writable.</summary>
    public static IReadOnlyList<string> WritablePathsOf(PluginProfile profile) =>
        profile.Mount is { Writable: true } mount ? [mount.Path] : [];

    /// <summary>The harness's own mounts: the attachments, and the skills when the profile has any.</summary>
    public IReadOnlyList<IFileMount> Harness()
    {
        List<IFileMount> mounts = [new TextMount(FileTools.AttachmentsPath, AttachmentsAbout, AttachmentFilesAsync)];
        if (profile.Skills.Count > 0)
            mounts.Add(new TextMount(FileTools.SkillsPath, SkillsAbout, _ => Task.FromResult(SkillFiles(profile))));
        if (knowledge is not null)
            mounts.Add(knowledge);
        return mounts;
    }

    /// <summary>Each skill as a folder: <c>SKILL.md</c> holds its instructions, beside its reference files by their paths.</summary>
    private static IReadOnlyList<TextFile> SkillFiles(PluginProfile profile)
    {
        var files = new List<TextFile>();
        foreach (var skill in profile.Skills.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            files.Add(Text($"{skill.Name}/SKILL.md", skill.Body));
            foreach (var (path, content) in (skill.References ?? new Dictionary<string, string>()).OrderBy(r => r.Key, StringComparer.Ordinal))
                files.Add(Text($"{skill.Name}/{path}", content ?? ""));
        }

        return files;
    }

    /// <summary>
    /// The conversation's attachments, newest first: the running turn's, then those of the turns it records. A name the
    /// conversation holds twice is given to the newest, and an older file of that name is told apart by a number.
    /// </summary>
    private async Task<IReadOnlyList<TextFile>> AttachmentFilesAsync(CancellationToken cancellationToken)
    {
        var files = new List<TextFile>();
        foreach (var (name, stored, _) in await AttachedAsync(plugin, conversationKey, turnAttachments, store, attachments, cancellationToken))
        {
            var attachment = stored.Attachment;
            // A scan's pages are files of their own, each a picture that read shows.
            if (attachment.Kind == TurnAttachment.Document && DocumentText.Pages(stored.Bytes) is { } text && DocumentText.IsScan(text)
                && DocumentText.ScanPictures(stored.Bytes, MaxScanPages) is { Count: > 0 } scan)
            {
                files.Add(new TextFile(
                    name, null, attachment.Size,
                    NotText: $"a scan, whose pages are pictures: read {string.Join(", ", scan.Take(8).Select(p => AttachmentMessage.ScanPage(name, p.Page)))}{(scan.Count > 8 ? " and on" : "")}"));
                files.AddRange(scan.Select(p => new TextFile(
                    AttachmentMessage.ScanPage(name, p.Page), null, p.Bytes.LongLength,
                    Picture: new LlmImage(p.MimeType, () => p.Bytes, AttachmentMessage.ScanPage(name, p.Page), p.Bytes.LongLength))));
                continue;
            }

            files.Add(attachment.Kind switch
            {
                TurnAttachment.Text => Text(name, Encoding.UTF8.GetString(stored.Bytes)),
                TurnAttachment.Document => DocumentFile(name, attachment, stored.Bytes),
                _ => new TextFile(name, null, attachment.Size, Picture: new LlmImage(attachment.MimeType, () => stored.Bytes, name, stored.Bytes.Length)),
            });
        }

        return files;
    }

    /// <summary>
    /// The files attached to a conversation under the names its file space gives them, newest first: those of the message being
    /// answered, then those of the turns it records.
    /// </summary>
    public static async Task<IReadOnlyList<Person.ConversationFile>> AttachedAsync(
        string plugin, string conversationKey, IReadOnlyList<StoredAttachment> turnAttachments, IConversationStore store,
        IAttachmentStore? attachments, CancellationToken cancellationToken)
    {
        var found = new List<StoredAttachment>(turnAttachments.Reverse());
        if (attachments is not null)
        {
            var history = await store.GetHistoryAsync(plugin, conversationKey, cancellationToken);
            for (var i = history.Count - 1; i >= 0; i--)
                foreach (var attached in (history[i].Turn?.Attachments ?? []).Reverse())
                    if (found.All(f => f.Attachment.Id != attached.Id)
                        && await attachments.GetAsync(plugin, attached.Id, cancellationToken) is { } stored)
                        found.Add(stored);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. found.Select((stored, i) => new Person.ConversationFile(Unique(Plain(stored.Attachment.Name), names), stored, i < turnAttachments.Count))];
    }

    // A document reads as all of its text, each page under the line that names it.
    private static TextFile DocumentFile(string name, TurnAttachment attachment, byte[] bytes) =>
        DocumentText.Pages(bytes) switch
        {
            null => new TextFile(name, null, attachment.Size, NotText: "a PDF that cannot be read"),
            var pages when DocumentText.IsScan(pages) => new TextFile(name, null, attachment.Size, NotText: "a scanned PDF with no text in it"),
            var pages => Text(name, DocumentText.Join(pages)),
        };

    private static TextFile Text(string path, string text) => new(path, text, Encoding.UTF8.GetByteCount(text));

    /// <summary>A name as one path segment: what a device gave, its slashes and line breaks made plain.</summary>
    private static string Plain(string name)
    {
        var plain = new string([.. name.Trim().Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c)]);
        return plain.Length == 0 || plain is "." or ".." ? "attachment" : plain;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        if (taken.Add(name))
            return name;

        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var n = 2; ; n++)
            if (taken.Add($"{stem}-{n}{extension}"))
                return $"{stem}-{n}{extension}";
    }
}

/// <summary>
/// An agent's mount, read and written through its hidden storage tools (<see cref="AgentFileTools"/>) as the person,
/// within one call of the turn: on its server when the harness reaches the agent itself, an ask the change puts going
/// through the permission engine on that call; otherwise on the in-process host that serves the agent, each storage call
/// a call of its own (<see cref="HostCall"/>) that the host answers as it answers its tools. A host's mount is read: a change
/// is made only on a server the harness reaches, which its undo goes back to.
/// </summary>
/// <param name="mount">The mount the agent's definition declared.</param>
/// <param name="agents">What reaches the agent's server; null, or not serving the agent, for an agent its host serves.</param>
/// <param name="host">Makes one storage call on the agent's in-process host; null where no host serves it.</param>
/// <param name="call">The call the storage calls are made as: its agent, person, provenance and id.</param>
/// <param name="session">The running call's progress and permission engine.</param>
internal sealed class AgentFilesMount(
    AgentMount mount, IAgentTools? agents, Func<string, JsonElement, CancellationToken, Task<AgentCallResult>>? host,
    AgentCall call, IAgentCallSession session) : IFileMount
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private bool Served => agents is not null && agents.Serves(call.Agent);

    public string Path => mount.Path;

    public string About => string.IsNullOrWhiteSpace(mount.Description) ? FileSpace.AgentAbout : mount.Description;

    public bool Writable => mount.Writable;

    /// <summary>Whether a storage call found that nothing can be done as the person until their access is back.</summary>
    public bool Suspended { get; private set; }

    public async Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken)
    {
        var read = await CallAsync(
            AgentFileTools.Read, new FilesReadRequest { Path = inside, Offset = offset == 1 ? null : offset, Limit = limit },
            Json.FilesReadRequest, Json.FilesReadAnswer, cancellationToken);
        if (read.IsFailure)
            return Result.Failure<FileView>(read.Error!);

        var answer = read.Value!;
        var notes = answer.Notes ?? [];
        var what = $"{answer.MimeType ?? "unknown type"}{(answer.Size is { } size ? $", {FileShape.Bytes(size)}" : "")}";
        switch (answer.Kind)
        {
            case FileKinds.Picture:
            case FileKinds.Document:
                var bytes = await CallAsync(
                    AgentFileTools.Bytes, new FilesBytesRequest { Path = inside }, Json.FilesBytesRequest, Json.FilesBytesAnswer, cancellationToken);
                if (bytes.IsFailure)
                    return Result.Failure<FileView>(bytes.Error!);
                var got = bytes.Value!;
                notes = [.. notes, .. got.Notes ?? []];
                if (answer.Kind == FileKinds.Picture)
                    return Result.Success(new FileView { Picture = new LlmImage(got.MimeType, got.Data), Notes = notes });
                // A document reads as all of its text, each page under the line that names it, as an attached one does.
                return Result.Success(DocumentText.Pages(got.Data) switch
                {
                    null => new FileView { Unread = $"a PDF that cannot be read ({what})", Notes = notes },
                    var pages when DocumentText.IsScan(pages) => new FileView { Unread = $"a scanned PDF with no text in it ({what})", Notes = notes },
                    var pages => FileView.Window(DocumentText.Join(pages), offset, limit, notes) with { Document = true },
                });
            case FileKinds.Video:
                return Result.Success(new FileView { Unread = $"a video ({what}), which you cannot watch", Notes = notes });
            case FileKinds.Other:
                return Result.Success(new FileView { Unread = $"a file that is not text ({what}), which you cannot read", Notes = notes });
        }

        return Result.Success(answer.Kind == FileKinds.Folder
            ? new FileView
            {
                Folder = true,
                Entries = [.. (answer.Entries ?? []).Select(e => new FolderItem(e.Name, e.Folder, e.Size))],
                Notes = answer.Notes ?? [],
            }
            : new FileView
            {
                TotalLines = answer.TotalLines,
                Lines = [.. (answer.Lines ?? []).Select(l => new NumberedLine(l.Number, l.Text))],
                Notes = answer.Notes ?? [],
            });
    }

    public async Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken)
    {
        var found = await CallAsync(
            AgentFileTools.Glob, new FilesGlobRequest { Pattern = pattern, Path = inside.Length == 0 ? null : inside, Limit = limit },
            Json.FilesGlobRequest, Json.FilesGlobAnswer, cancellationToken);
        return found.IsFailure
            ? Result.Failure<GlobFound>(found.Error!)
            : Result.Success(new GlobFound(
                [.. found.Value!.Paths.Select(p => new FoundPath(p.Path, p.Label))], found.Value.Truncated, found.Value.Notes));
    }

    public async Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken)
    {
        var found = await CallAsync(
            AgentFileTools.Grep,
            new FilesGrepRequest
            {
                Pattern = query.Pattern,
                Path = query.Inside.Length == 0 ? null : query.Inside,
                Include = query.Include,
                IgnoreCase = query.IgnoreCase,
                Before = query.Before,
                After = query.After,
                Count = query.Count,
                FilesOnly = query.FilesOnly,
                Limit = query.Limit,
            },
            Json.FilesGrepRequest, Json.FilesGrepAnswer, cancellationToken);
        if (found.IsFailure)
            return Result.Failure<GrepFound>(found.Error!);

        var answer = found.Value!;
        return Result.Success(new GrepFound(
            [.. answer.Matches.Select(m => new GrepHit(m.Path, m.Line, m.Text, m.Context))],
            answer.Counts?.Select(c => new GrepTally(c.Path, c.Count)).ToList(),
            answer.Truncated, answer.Incomplete, answer.Notes));
    }

    public async Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken)
    {
        var read = await CallAsync(
            AgentFileTools.Content, new FilesContentRequest { Path = inside }, Json.FilesContentRequest, Json.FilesContentAnswer,
            cancellationToken);
        return read.IsFailure
            ? Result.Failure<FileContent>(read.Error!)
            : Result.Success(new FileContent(read.Value!.Content, read.Value.Version, read.Value.Exists, read.Value.Notes));
    }

    public async Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken)
    {
        if (!Served)
            return Result.Failure<FileWritten>($"Files under {Path} are changed only on the agent's own server, which is not reached from here, so nothing was written.");

        var ask = write.Ask;
        var reply = await session.AskAsync(new PermissionAskPost
        {
            Permission = ask.Permission,
            Patterns = [ask.Pattern],
            Title = ask.Title,
            Summary = ask.Summary,
            Edits =
            [
                new Agent.Contracts.ChangeEdit { Path = ask.Edit.Path, Before = ask.Edit.Before, After = ask.Edit.After, StartLine = ask.Edit.StartLine },
            ],
        }, cancellationToken);
        if (reply == PermissionReplies.Reject)
            return Result.Failure<FileWritten>($"The person did not allow the change to {ask.Pattern}, so nothing was written.");

        var written = await CallAsync(
            AgentFileTools.Write, new FilesWriteRequest { Path = write.Inside, Content = write.Content, Version = write.Version },
            Json.FilesWriteRequest, Json.FilesWriteAnswer, cancellationToken);
        if (written.IsFailure)
            return Result.Failure<FileWritten>(written.Error!);
        if (written.Value!.Conflict)
            return Result.Success(new FileWritten(null, Conflict: true, written.Value.Notes));

        // The undo writes back what the file held, whatever it holds by then: the person decides on what they see.
        var undo = new FilesUndo { Arguments = new FilesWriteRequest { Path = write.Inside, Content = write.Before } };
        return Result.Success(new FileWritten(JsonSerializer.SerializeToElement(undo, Json.FilesUndo), Notes: written.Value.Notes));
    }

    private async Task<Result<TAnswer>> CallAsync<TRequest, TAnswer>(
        string tool, TRequest request, JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TAnswer> answerType,
        CancellationToken cancellationToken)
        where TAnswer : class
    {
        var arguments = JsonSerializer.SerializeToElement(request, requestType);
        AgentCallResult result;
        if (Served)
            result = await agents!.CallAsync(call with { Tool = tool, Arguments = arguments }, session, cancellationToken);
        else if (host is not null)
            result = await host(tool, arguments, cancellationToken);
        else
            return Result.Failure<TAnswer>($"{Path} cannot be reached from here, so nothing was read or written.");
        if (result.Suspended)
            Suspended = true;
        return AgentStorage.Decode(result, tool, answerType);
    }
}

/// <summary>What an agent's storage answered, read as the answer's type.</summary>
internal static class AgentStorage
{
    /// <summary>The answer of a hidden storage call; a failure carries the words the model, or the person, reads.</summary>
    public static Result<TAnswer> Decode<TAnswer>(AgentCallResult result, string tool, JsonTypeInfo<TAnswer> answerType)
        where TAnswer : class
    {
        if (result.IsError || result.Suspended)
            return Result.Failure<TAnswer>(result.Text);
        if (result.Question is not null)
            return Result.Failure<TAnswer>($"The agent asked a question while answering {tool}, which its storage does not do.");

        try
        {
            return JsonSerializer.Deserialize(result.Text, answerType) is { } answer
                ? Result.Success(answer)
                : Result.Failure<TAnswer>($"The agent answered {tool} with nothing.");
        }
        catch (JsonException)
        {
            return Result.Failure<TAnswer>($"The agent's answer to {tool} could not be read.");
        }
    }
}
