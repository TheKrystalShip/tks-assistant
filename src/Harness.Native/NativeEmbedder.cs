using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native;

/// <summary>The host's embedder functions, as <c>tks_harness_set_embedder</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EmbedderFunctions
{
    /// <summary>The id of the model the host embeds with, which the host allocated; null when it has none.</summary>
    public delegate* unmanaged<byte*> Model;

    /// <summary>
    /// Embeds a <see cref="NativeEmbedRequest"/> and returns a <see cref="NativeEmbedAnswer"/> the host allocated: the vector
    /// and its model, or <c>unavailable</c> when no embedder is ready.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Embed;

    /// <summary>Frees what <see cref="Model"/> and <see cref="Embed"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's embedder behind its function pointers.</summary>
/// <param name="functions">The host's embedder functions.</param>
/// <param name="pictures">Whether the host's model embeds pictures as well as texts (<c>NativeOpen.EmbedsPictures</c>).</param>
internal sealed class NativeEmbedder(EmbedderFunctions functions, bool pictures = false) : ITextEmbedder
{
    public bool EmbedsPictures => pictures;

    public unsafe string? Model
    {
        get
        {
            var model = functions.Model();
            if (model is null)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8((nint)model) is { Length: > 0 } id ? id : null;
            }
            finally
            {
                functions.Free(model);
            }
        }
    }

    public async Task<IReadOnlyList<float[]>?> EmbedAsync(
        IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
    {
        if (Model is not { } model)
            return null;
        var kind = priority == EmbeddingPriority.Query ? NativeEmbedRequest.QueryKind : NativeEmbedRequest.DocumentKind;
        var vectors = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
            if ((vectors[i] = (await EmbedAsync(new NativeEmbedRequest(kind, texts[i]), model))!) is null)
                return null;
        return vectors;
    }

    public async Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        pictures && Model is { } model
            ? await EmbedAsync(new NativeEmbedRequest(NativeEmbedRequest.PictureKind, "", mimeType, bytes), model)
            : null;

    // A vector the host made with another model than the one it named when the request began (the person changed the
    // model meanwhile) is no vector of that model, and is dropped.
    private async Task<float[]?> EmbedAsync(NativeEmbedRequest request, string model)
    {
        var json = JsonSerializer.Serialize(request, NativeJsonContext.Default.NativeEmbedRequest);
        var answer = await Task.Run(() => EmbedOnHost(json), CancellationToken.None);
        if (answer is null)
            return null;
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeEmbedAnswer);
        return read is { Vector: { Length: > 0 } vector } && read.Model == model ? vector : null;
    }

    private unsafe string? EmbedOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Embed(request);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer);
        }
        finally
        {
            functions.Free(answer);
        }
    }
}

/// <summary>The host's image reader functions, as <c>tks_harness_set_reader</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ReaderFunctions
{
    /// <summary>The id of the reader's model, which the host allocated; null when it gives none.</summary>
    public delegate* unmanaged<byte*> Model;

    /// <summary>
    /// Reads a <see cref="NativeReadRequest"/> and returns a <see cref="NativeReadAnswer"/> the host allocated: the words and
    /// the model, or <c>unavailable</c>.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Read;

    /// <summary>Frees what <see cref="Model"/> and <see cref="Read"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's image reader of its own behind its function pointers.</summary>
internal sealed class NativeImageReader(ReaderFunctions functions) : ILlmImageReader
{
    public unsafe string? Model
    {
        get
        {
            var model = functions.Model();
            if (model is null)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8((nint)model) is { Length: > 0 } id ? id : null;
            }
            finally
            {
                functions.Free(model);
            }
        }
    }

    public async Task<string?> ReadAsync(string mimeType, byte[] bytes, string instruction, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new NativeReadRequest(mimeType, bytes, instruction), NativeJsonContext.Default.NativeReadRequest);
        var answer = await Task.Run(() => ReadOnHost(json), CancellationToken.None);
        if (answer is null)
            return null;
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeReadAnswer);
        return read is { Text: { Length: > 0 } text } ? text : null;
    }

    private unsafe string? ReadOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Read(request);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer);
        }
        finally
        {
            functions.Free(answer);
        }
    }
}

/// <summary>The host's file functions, as <c>tks_harness_set_files</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FilesFunctions
{
    /// <summary>
    /// Makes one hidden storage call of the agent's mount (a <see cref="NativeFilesRequest"/>) and returns a
    /// <see cref="NativeFilesAnswer"/> the host allocated: the storage answer's JSON as the text, or a refusal in words.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Call;

    /// <summary>Frees what <see cref="Call"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's files behind its function pointer: the mount's storage calls outside a turn, which the index's passes make.</summary>
internal sealed class NativeMountHost(FilesFunctions functions) : TheKrystalShip.Harness.Tools.IMountHost
{
    public async Task<AgentCallResult> CallAsync(
        string plugin, string subject, string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(
            new NativeFilesRequest(plugin, subject, tool, arguments.GetRawText()), NativeJsonContext.Default.NativeFilesRequest);
        var answer = await Task.Run(() => CallOnHost(json), CancellationToken.None);
        if (answer is null)
            return AgentCallResult.Failure("The host did not answer the call.");
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeFilesAnswer);
        return read is null ? AgentCallResult.Failure("The host's answer could not be read.") : new AgentCallResult { Text = read.Text, IsError = read.IsError };
    }

    private unsafe string? CallOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Call(request);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer);
        }
        finally
        {
            functions.Free(answer);
        }
    }
}

/// <summary>The host's directory functions, as <c>tks_harness_set_directories</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct DirectoryFunctions
{
    /// <summary>
    /// Makes one call on a directory the host reads (a <see cref="NativeDirectoryRequest"/>) and returns a
    /// <see cref="NativeDirectoryAnswer"/> the host allocated.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Call;

    /// <summary>Frees what <see cref="Call"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>One call of the host on its directories, as the engine's source and the pages' browsing make it.</summary>
internal interface INativeDirectories
{
    NativeDirectoryAnswer? Call(NativeDirectoryRequest request);
}

/// <summary>The host's directories behind its function pointer.</summary>
internal sealed class NativeDirectoryHost(DirectoryFunctions functions) : INativeDirectories
{
    public unsafe NativeDirectoryAnswer? Call(NativeDirectoryRequest request)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, NativeJsonContext.Default.NativeDirectoryRequest) + "\0");
        byte* answer;
        fixed (byte* pointer = bytes)
            answer = functions.Call(pointer);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer) is { } text
                ? JsonSerializer.Deserialize(text, NativeJsonContext.Default.NativeDirectoryAnswer)
                : null;
        }
        finally
        {
            functions.Free(answer);
        }
    }
}

/// <summary>
/// The directories added to an agent's knowledge, read by the host: a collection's source lists the files the host
/// states, and reads their bytes through it. The agent's own folder is the filesystem's.
/// </summary>
internal sealed class NativeDirectories(INativeDirectories host) : TheKrystalShip.Harness.Knowledge.IKnowledgeSources
{
    public ISource? SourceOf(CollectionSpec spec) =>
        spec.Name == TheKrystalShip.Agent.Contracts.KnowledgeSourceKinds.FolderId ? null : new NativeDirectorySource(spec, host);

    public bool IsDirectory(string path) => host.Call(new NativeDirectoryRequest("directories", path)) is { Exists: true };

    public IReadOnlyList<KnowledgeBrowseEntry>? Browse(string path) =>
        host.Call(new NativeDirectoryRequest("directories", path)) is { Exists: true } answer
            ? [.. (answer.Directories ?? []).Select(d => new KnowledgeBrowseEntry { Name = d.Name, Path = d.Path, Files = d.Files })]
            : null;
}

/// <summary>
/// A change feed over a directory the host reads, as the filesystem's is over a folder: each call asks the host for every
/// file under the root, applies the collection's rules and reports what differs from the previous answer.
/// </summary>
internal sealed class NativeDirectorySource(CollectionSpec spec, INativeDirectories host) : ISource
{
    private readonly GlobMatcher _include = new(spec.Include);
    private readonly GlobMatcher _exclude = new(spec.Exclude);
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly Lock _gate = new();
    private long _generation;
    private string? _cursor;
    private Dictionary<string, string> _reported = new(StringComparer.Ordinal);

    public async Task<SourceChanges> ChangesAsync(string? cursor, int limit, CancellationToken cancellationToken)
    {
        var listed = await Task.Run(() => host.Call(new NativeDirectoryRequest("files", spec.Root)), cancellationToken)
            ?? throw new IOException("The host did not list the directory.");
        if (!listed.Exists)
            throw new DirectoryNotFoundException($"The collection's folder does not exist: {spec.Root}");

        var prefix = spec.Root.TrimEnd('/') + "/";
        var scan = new Dictionary<string, NativeDirectoryFile>(StringComparer.Ordinal);
        foreach (var file in listed.Files ?? [])
        {
            if (!file.Path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var relative = file.Path[prefix.Length..];
            if (HiddenOrPruned(relative) || (!_include.IsEmpty && !_include.IsMatch(relative)))
                continue;
            scan[file.Path] = file;
        }

        lock (_gate)
        {
            var basis = cursor is not null && cursor == _cursor ? _reported : new Dictionary<string, string>(StringComparer.Ordinal);
            var changed = scan.Where(f => !basis.TryGetValue(f.Key, out var version) || version != f.Value.Version)
                .OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
            var removed = basis.Keys.Where(p => !scan.ContainsKey(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var takenChanged = changed.Take(limit).ToList();
            var takenRemoved = removed.Take(Math.Max(0, limit - takenChanged.Count)).ToList();

            var next = new Dictionary<string, string>(basis, StringComparer.Ordinal);
            foreach (var file in takenChanged)
                next[file.Key] = file.Value.Version;
            foreach (var path in takenRemoved)
                next.Remove(path);

            _generation++;
            _cursor = $"{_instance}:{_generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            _reported = next;
            var changes = takenChanged.Select(f => new SourceChange(
                f.Key, f.Value.Version, f.Value.Kind, f.Value.Size,
                DateOnly.TryParseExact(f.Value.Day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null,
                f.Value.Place, f.Value.MimeType)).ToList();
            return new SourceChanges(changes, takenRemoved, _cursor, takenChanged.Count < changed.Count || takenRemoved.Count < removed.Count);
        }
    }

    public async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken) =>
        (await Task.Run(() => host.Call(new NativeDirectoryRequest("read", path)), cancellationToken)) is { Exists: true } answer ? answer.Bytes : null;

    // A hidden file or folder, or one the exclude rules name, is not read; an excluded folder prunes what is under it.
    private bool HiddenOrPruned(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(p => p.StartsWith('.')))
            return true;
        for (var i = 1; i <= parts.Length; i++)
        {
            if (_exclude.IsMatch(string.Join('/', parts.Take(i))))
                return true;
        }

        return false;
    }
}
