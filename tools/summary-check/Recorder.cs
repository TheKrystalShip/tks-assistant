using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>
/// Keeps every chat request the harness sends and the whole answer to it, with what the server says each cost. The server's own
/// figures are read, never the harness's account of them.
/// </summary>
internal sealed class Recorder(string? folder) : DelegatingHandler(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromSeconds(3) })
{
    private readonly Lock _gate = new();
    private readonly List<Served> _served = [];
    private int _count;

    /// <summary>What the next requests are kept under.</summary>
    public string Label { get; set; } = "";

    /// <summary>The requests answered since this was last asked, oldest first.</summary>
    public IReadOnlyList<Served> Take()
    {
        lock (_gate)
        {
            var taken = _served.ToList();
            _served.Clear();
            return taken;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsolutePath != "/v1/chat/completions")
            return await base.SendAsync(request, cancellationToken);

        var name = $"{Interlocked.Increment(ref _count):0000}-{Label}";
        var sent = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        Keep(name + ".request.json", sent);
        var type = request.Content.Headers.ContentType;
        request.Content = new ByteArrayContent(sent);
        request.Content.Headers.ContentType = type;

        var watch = Stopwatch.StartNew();
        var answer = await base.SendAsync(request, cancellationToken);
        var body = answer.Content;
        answer.Content = new Tee(body, read => Done(name, read, watch.Elapsed));
        foreach (var header in body.Headers)
            answer.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return answer;
    }

    private void Done(string name, byte[] read, TimeSpan took)
    {
        Keep(name + ".answer.txt", read);
        var text = Encoding.UTF8.GetString(read);
        var line = text.StartsWith("data: ", StringComparison.Ordinal)
            ? text.Split('\n').LastOrDefault(l => l.Contains("\"timings\"", StringComparison.Ordinal))?["data: ".Length..]
            : text;
        if (line is null || !line.Contains("\"timings\"", StringComparison.Ordinal)
            || JsonSerializer.Deserialize(line, ServerJson.Default.ServerAnswer)?.Timings is not { } cost)
            return;
        lock (_gate)
            _served.Add(new Served(
                cost.CacheN, cost.PromptN, Math.Round(cost.PromptMs), cost.PredictedN, Math.Round(cost.PredictedMs), Math.Round(took.TotalSeconds, 3)));
    }

    private void Keep(string name, byte[] what)
    {
        if (folder is null)
            return;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name), what);
    }

    /// <summary>An answer's body, handed on as it arrives and whole at its end.</summary>
    private sealed class Tee(HttpContent inner, Action<byte[]> done) : HttpContent
    {
        protected override async Task<Stream> CreateContentReadStreamAsync() => new TeeStream(await inner.ReadAsStreamAsync(), done);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var from = await CreateContentReadStreamAsync();
            await from.CopyToAsync(stream);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TeeStream(Stream inner, Action<byte[]> done) : Stream
    {
        private readonly MemoryStream _read = new();
        private bool _told;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Took(inner.Read(buffer, offset, count), buffer.AsSpan(offset));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Took(await inner.ReadAsync(buffer, cancellationToken), buffer.Span);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Took(int count, ReadOnlySpan<byte> buffer)
        {
            if (count > 0)
                _read.Write(buffer[..count]);
            else
                Tell();
            return count;
        }

        // The harness stops reading a stream at its last frame, before its end.
        private void Tell()
        {
            if (_told)
                return;
            _told = true;
            done(_read.ToArray());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Tell();
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
