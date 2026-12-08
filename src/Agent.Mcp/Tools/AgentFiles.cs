using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// The storage behind an agent's mount (<see cref="AgentMcpOptions.AddAgentFiles{T}"/>). The harness owns the model's
/// <c>read</c>, <c>write</c>, <c>edit</c>, <c>grep</c> and <c>glob</c>: their arguments, their output, the edit's
/// uniqueness rule, the permission ask and the undo of a change. Behind them it calls these methods, through hidden
/// tools, as the person: what that person may reach, and where the files really live, is the agent's to decide.
/// </summary>
/// <remarks>
/// <para>
/// Every path is relative to the mount, without a leading slash; the empty path is the mount itself. A path that does not
/// exist, or that the person may not reach, is refused with <see cref="ToolRefusal"/>, whose text the model reads as it
/// is. Every answer may carry notes, sentences the agent knows about what was read, which the harness prints under its own
/// output.
/// </para>
/// <para>
/// The harness asks the person before it writes, with the change as a diff, so <see cref="WriteAsync"/> asks nothing of
/// its own. It writes with the version <see cref="ContentAsync"/> answered, and keeps the earlier text as the change's
/// undo, a <c>files_write</c> with no version.
/// </para>
/// </remarks>
public interface IAgentFiles
{
    /// <summary>
    /// A file's lines, <see cref="FilesReadRequest.Limit"/> of them from <see cref="FilesReadRequest.Offset"/> (a negative
    /// offset counts from the end), with the number of lines the whole file holds; or a folder's entries.
    /// </summary>
    ValueTask<FilesReadAnswer> ReadAsync(FilesReadRequest request, ToolContext context);

    /// <summary>A file's whole text and its version, which a change is made against; a file that does not exist answers <c>exists: false</c>.</summary>
    ValueTask<FilesContentAnswer> ContentAsync(FilesContentRequest request, ToolContext context);

    /// <summary>
    /// Replaces a file's whole text, unless <see cref="FilesWriteRequest.Version"/> is given and the file is no longer that
    /// version, which answers <c>conflict: true</c> and writes nothing.
    /// </summary>
    ValueTask<FilesWriteAnswer> WriteAsync(FilesWriteRequest request, ToolContext context);

    /// <summary>The files whose paths match a glob, newest first, at most <see cref="FilesGlobRequest.Limit"/>.</summary>
    ValueTask<FilesGlobAnswer> GlobAsync(FilesGlobRequest request, ToolContext context);

    /// <summary>The lines that match a regular expression, as grep finds them, at most <see cref="FilesGrepRequest.Limit"/> matching lines.</summary>
    ValueTask<FilesGrepAnswer> GrepAsync(FilesGrepRequest request, ToolContext context);

    /// <summary>
    /// A picture's or a document's bytes, for a file <see cref="ReadAsync"/> answered as <see cref="FileKinds.Picture"/>
    /// or <see cref="FileKinds.Document"/>; a picture shrunk to what the model sees (<see cref="FilesBytesAnswer"/>).
    /// Storage that holds only text never answers either kind, and keeps this refusal.
    /// </summary>
    ValueTask<FilesBytesAnswer> BytesAsync(FilesBytesRequest request, ToolContext context) =>
        throw new ToolRefusal($"{request.Path} holds no picture or document.");

    /// <summary>
    /// What changed in the mount since <see cref="FilesChangesRequest.Since"/>, for a mount declared indexed
    /// (<see cref="AgentMount.Indexed"/>). Storage that is not indexed never answers, and keeps this refusal.
    /// </summary>
    ValueTask<FilesChangesAnswer> ChangesAsync(FilesChangesRequest request, ToolContext context) =>
        throw new ToolRefusal("The mount is not indexed.");
}

/// <summary>One of the hidden storage tools: the request read through this package's context, the answer written as JSON.</summary>
internal sealed class AgentFilesTool<TRequest, TAnswer> : AgentTool
    where TRequest : class
    where TAnswer : class
{
    private readonly JsonTypeInfo<TRequest> _request;
    private readonly JsonTypeInfo<TAnswer> _answer;
    private readonly Func<IServiceProvider, IAgentFiles> _files;
    private readonly Func<IAgentFiles, TRequest, ToolContext, ValueTask<TAnswer>> _run;

    public AgentFilesTool(
        AgentJson json, AgentToolDeclaration declaration, JsonTypeInfo<TRequest> request, JsonTypeInfo<TAnswer> answer,
        Func<IServiceProvider, IAgentFiles> files, Func<IAgentFiles, TRequest, ToolContext, ValueTask<TAnswer>> run)
        : base(json, declaration, typeof(TRequest), packaged: true)
    {
        _request = request;
        _answer = answer;
        _files = files;
        _run = run;
    }

    private protected override async ValueTask<ToolOutcome> RunAsync(JsonElement arguments, ToolContext context)
    {
        TRequest request;
        try
        {
            request = JsonSerializer.Deserialize(arguments, _request) ?? throw new JsonException("The arguments are empty.");
        }
        catch (JsonException ex)
        {
            throw new ToolRefusal($"The arguments of {Declaration.Name} could not be read: {ex.Message} You sent: {Sent(arguments)}");
        }

        var answer = await _run(_files(context.Services), request, context).ConfigureAwait(false);
        var element = JsonSerializer.SerializeToElement(answer, _answer);
        return ToolOutcome.Text(element.GetRawText()).WithStructured(element);
    }
}

/// <summary>The hidden storage tools of a mount, as <see cref="AgentMcpOptions.AddAgentFiles{T}"/> registers them.</summary>
internal static class AgentFilesTools
{
    /// <summary>The paths of the file space the harness keeps for itself, under which no agent mounts its files.</summary>
    private static readonly string[] HarnessMounts = ["/conversation", "/skills"];

    /// <summary>The hidden tools, each calling the storage <paramref name="files"/> resolves from the request's services.</summary>
    public static IEnumerable<Func<AgentJson, AgentTool>> For(Func<IServiceProvider, IAgentFiles> files)
    {
        var json = AgentMcpJsonContext.Default;
        yield return options => new AgentFilesTool<FilesReadRequest, FilesReadAnswer>(
            options, Declare(AgentFileTools.Read, ToolClass.Read, "Answers a file's lines or a folder's entries for the harness's read."),
            json.FilesReadRequest, json.FilesReadAnswer, files, (f, r, c) => f.ReadAsync(r, c));
        yield return options => new AgentFilesTool<FilesContentRequest, FilesContentAnswer>(
            options, Declare(AgentFileTools.Content, ToolClass.Read, "Answers a file's whole text and version for the harness's write and edit."),
            json.FilesContentRequest, json.FilesContentAnswer, files, (f, r, c) => f.ContentAsync(r, c));
        yield return options => new AgentFilesTool<FilesWriteRequest, FilesWriteAnswer>(
            options, Declare(AgentFileTools.Write, ToolClass.Write, "Replaces a file's whole text for the harness's write and edit, and for their undo."),
            json.FilesWriteRequest, json.FilesWriteAnswer, files, (f, r, c) => f.WriteAsync(r, c));
        yield return options => new AgentFilesTool<FilesGlobRequest, FilesGlobAnswer>(
            options, Declare(AgentFileTools.Glob, ToolClass.Read, "Answers the files whose paths match a glob for the harness's glob."),
            json.FilesGlobRequest, json.FilesGlobAnswer, files, (f, r, c) => f.GlobAsync(r, c));
        yield return options => new AgentFilesTool<FilesGrepRequest, FilesGrepAnswer>(
            options, Declare(AgentFileTools.Grep, ToolClass.Read, "Answers the lines that match a regular expression for the harness's grep."),
            json.FilesGrepRequest, json.FilesGrepAnswer, files, (f, r, c) => f.GrepAsync(r, c));
        yield return options => new AgentFilesTool<FilesBytesRequest, FilesBytesAnswer>(
            options, Declare(AgentFileTools.Bytes, ToolClass.Read, "Answers a picture's or a document's bytes for the harness's read."),
            json.FilesBytesRequest, json.FilesBytesAnswer, files, (f, r, c) => f.BytesAsync(r, c));
        yield return options => new AgentFilesTool<FilesChangesRequest, FilesChangesAnswer>(
            options, Declare(AgentFileTools.Changes, ToolClass.Read, "Answers the files added, changed or removed since the harness last asked, for the index of the mount."),
            json.FilesChangesRequest, json.FilesChangesAnswer, files, (f, r, c) => f.ChangesAsync(r, c));
    }

    /// <summary>Why <paramref name="path"/> cannot be a mount; null when it can.</summary>
    public static string? Problem(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.Length == 1 || path.EndsWith('/'))
            return $"The mount '{path}' must be an absolute path of one or more segments, such as /servers, with no trailing slash.";
        if (path.Contains('\\') || path[1..].Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.Any(char.IsWhiteSpace)))
            return $"The mount '{path}' must be made of plain segments: no empty, '.', '..' or spaced segment and no backslash.";
        foreach (var kept in HarnessMounts)
            if (path == kept || path.StartsWith(kept + "/", StringComparison.Ordinal) || kept.StartsWith(path + "/", StringComparison.Ordinal))
                return $"The mount '{path}' overlaps {kept}, which the harness keeps for every conversation.";
        return null;
    }

    private static AgentToolDeclaration Declare(string name, ToolClass toolClass, string description) => new()
    {
        Name = name,
        Description = description,
        Class = toolClass,
        Hidden = true,
        Replay = toolClass != ToolClass.Write,
        // After every tool the product declares, so its own order is unchanged.
        Order = int.MaxValue,
    };
}
