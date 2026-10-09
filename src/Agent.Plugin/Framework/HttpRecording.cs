using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.DependencyInjection;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>One answer of an upstream service, as recorded: what was asked and what came back.</summary>
public sealed record RecordedAnswer(string Method, string Target, int Status, string Body);

/// <summary>
/// A recording of an upstream service's answers, one JSON object per line. It is the seam a plugin's
/// tests and behavioural suite replay through (<c>TheKrystalShip.Agent.Plugin.Testing</c>): the same
/// tools run over the same HTTP client, and the world is whatever was recorded or written down.
/// </summary>
public static class HttpRecording
{
    /// <summary>One recorded answer as a line of a recording file.</summary>
    public static string Line(RecordedAnswer answer) => JsonSerializer.Serialize(answer, HttpRecordingJson.Default.RecordedAnswer);

    /// <summary>The answers in a recording file.</summary>
    public static IReadOnlyList<RecordedAnswer> Read(string path) =>
    [
        .. File.ReadLines(path).Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize(l, HttpRecordingJson.Default.RecordedAnswer)!),
    ];

    /// <summary>
    /// The key a question is matched by: the method, the path, and the query with its parameters in
    /// ordinal order, unescaped and in lower case, so neither the order a tool wrote them in, how a space
    /// was spelled, nor the case a name was typed in matters.
    /// </summary>
    public static string Key(string method, Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        var sorted = query.Length == 0
            ? ""
            : "?" + string.Join('&', query.Split('&')
                .Select(p => Uri.UnescapeDataString(p.Replace('+', ' ')).ToLowerInvariant()).Order(StringComparer.Ordinal));
        return $"{method.ToUpperInvariant()} {uri.AbsolutePath}{sorted}";
    }

    /// <summary>
    /// Appends every answer the client receives to the recording at <paramref name="path"/>. A blank path
    /// records nothing. A recording holds whatever the upstream said to the person who asked, so it is
    /// not committed.
    /// </summary>
    public static IHttpClientBuilder RecordTo(this IHttpClientBuilder client, string path) =>
        path.Length == 0 ? client : client.AddHttpMessageHandler(() => new RecordingHandler(path));
}

/// <summary>Appends every answer that passes through it to a recording.</summary>
public sealed class RecordingHandler(string path) : DelegatingHandler
{
    private readonly object _gate = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var answer = new RecordedAnswer(request.Method.Method, request.RequestUri!.PathAndQuery, (int)response.StatusCode, body);
        lock (_gate)
            File.AppendAllText(path, HttpRecording.Line(answer) + "\n");

        // The content was consumed to be recorded; the caller reads an identical copy.
        response.Content = new StringContent(body, Encoding.UTF8, response.Content.Headers.ContentType?.MediaType ?? "application/json");
        return response;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RecordedAnswer))]
internal sealed partial class HttpRecordingJson : JsonSerializerContext;
