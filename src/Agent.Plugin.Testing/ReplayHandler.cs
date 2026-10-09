using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Agent.Plugin.Testing;

/// <summary>
/// Answers a plugin's upstream HTTP from a recording (<see cref="HttpRecording"/>) or from answers written
/// down, and refuses every question it was not given: a tool that asks for something the world does not
/// hold gets a 404, as the upstream would. Put it under the plugin's own <c>HttpClient</c> and the tools
/// run unchanged over a world a test controls.
/// </summary>
public sealed class ReplayHandler : HttpMessageHandler
{
    private readonly Dictionary<string, RecordedAnswer> _answers = new(StringComparer.Ordinal);
    private readonly List<string> _asked = [];

    public ReplayHandler(IEnumerable<RecordedAnswer>? answers = null)
    {
        foreach (var answer in answers ?? [])
            Add(answer);
    }

    /// <summary>A handler that replays the recording at <paramref name="path"/>.</summary>
    public static ReplayHandler FromFile(string path) => new(HttpRecording.Read(path));

    /// <summary>Every question asked, in order, as <c>METHOD /path?sorted=query</c>.</summary>
    public IReadOnlyList<string> Asked
    {
        get
        {
            lock (_asked)
                return [.. _asked];
        }
    }

    /// <summary>The bearer tokens the questions carried, in step with <see cref="Asked"/>.</summary>
    public List<string?> Tokens { get; } = [];

    /// <summary>Answers the question the answer's method and target name.</summary>
    public ReplayHandler Add(RecordedAnswer answer)
    {
        _answers[HttpRecording.Key(answer.Method, new Uri(new Uri("http://replay"), answer.Target))] = answer;
        return this;
    }

    /// <summary>Answers <c>GET</c> <paramref name="target"/> (path and query) with <paramref name="json"/>.</summary>
    public ReplayHandler Answer(string target, string json, int status = 200) =>
        Add(new RecordedAnswer("GET", target, status, json));

    /// <summary>Answers <c>GET</c> <paramref name="target"/> with <paramref name="body"/> written as JSON through <paramref name="type"/>.</summary>
    public ReplayHandler Answer<T>(string target, T body, JsonTypeInfo<T> type, int status = 200) =>
        Answer(target, JsonSerializer.Serialize(body, type), status);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = HttpRecording.Key(request.Method.Method, new Uri(new Uri("http://replay"), request.RequestUri!));
        lock (_asked)
        {
            _asked.Add(key);
            Tokens.Add(request.Headers.Authorization?.Parameter);
        }

        if (!_answers.TryGetValue(key, out var answer))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(
                    $$"""{"error":"{{JsonEncodedText.Encode($"Nothing is recorded for {key}.")}}"}""", Encoding.UTF8, "application/json"),
            });

        return Task.FromResult(new HttpResponseMessage((HttpStatusCode)answer.Status)
        {
            Content = new StringContent(answer.Body, Encoding.UTF8, "application/json"),
        });
    }
}
