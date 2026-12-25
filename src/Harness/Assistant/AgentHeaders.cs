using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>A call the harness cannot make as the person, for the reason the agent's header source gave.</summary>
/// <param name="refusal">What the source answered, or what stands for its answer when it gave none.</param>
/// <param name="unanswered">Whether the source gave no answer at all: it could not be reached, or did not answer in time.</param>
internal sealed class AgentRefusedException(AgentRefusal refusal, bool unanswered = false) : Exception(refusal.Text)
{
    public AgentRefusal Refusal { get; } = refusal;

    /// <summary>Whether the source gave no answer at all, as one that has not started yet gives none.</summary>
    public bool Unanswered { get; } = unanswered;
}

/// <summary>
/// The clients the harness asks header sources with, one for each address. A test gives its own.
/// </summary>
internal sealed class HeaderSourceHttp(Func<string, HttpClient>? clientFor = null)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);

    /// <summary>Asks the source at <paramref name="address"/>: <c>POST</c> to an <c>http://</c> address, or to <c>/</c> on a socket.</summary>
    public Task<HttpResponseMessage> PostAsync(string address, HttpContent content, CancellationToken cancellationToken)
    {
        var client = _clients.GetOrAdd(address, a => clientFor?.Invoke(a) ?? LocalAddress.Client(a, Timeout));
        return LocalAddress.IsSocket(address)
            ? client.PostAsync("/", content, cancellationToken)
            : client.PostAsync(new Uri(address), content, cancellationToken);
    }
}

/// <summary>
/// The headers each call to an agent's server carries, and whether the harness may act for a person at an agent. An agent
/// is called with the headers its configuration gives; one with a header source is also called with what the source
/// answers for the call, which may refuse it.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the source answers is kept</b> per agent and person: headers until shortly before they stop holding, a lasting
/// refusal for <see cref="AssistantOptions.RefusalTtl"/>, until the source says the person's access is back
/// (<see cref="Resume"/>). One question per agent and person is open at a time.
/// </para>
/// <para><b>Headers are never logged</b>, and no message of this class carries one.</para>
/// </remarks>
internal sealed class AgentHeaders(
    IOptions<AssistantOptions> options, HeaderSourceHttp http, TimeProvider clock, ILogger<AgentHeaders> logger) : IAgentAccess
{
    private readonly ConcurrentDictionary<(string Agent, string Subject), Kept> _kept = new();
    private readonly ConcurrentDictionary<(string Agent, string Subject), SemaphoreSlim> _gates = new();

    /// <summary>Raised, with the person's subject, when a source says the person's access is back: what was held goes on.</summary>
    public event Action<string>? Resumed;

    /// <summary>The headers of a call that acts for nobody, as reading the agent's definition is.</summary>
    /// <exception cref="AgentRefusedException">The source refused, or could not be asked.</exception>
    public Task<IReadOnlyDictionary<string, string>> ForAgentAsync(string agent, CancellationToken cancellationToken) =>
        ResolveAsync(agent, subject: null, attended: false, cancellationToken);

    /// <summary>The headers of a call as the person.</summary>
    /// <exception cref="AgentRefusedException">The source refused, or could not be asked.</exception>
    public Task<IReadOnlyDictionary<string, string>> ForPersonAsync(
        string agent, string subject, bool attended, CancellationToken cancellationToken) =>
        ResolveAsync(agent, subject, attended, cancellationToken);

    public async Task<AgentAccess> AccessAsync(string agent, string subject, CancellationToken cancellationToken)
    {
        if (!options.Value.Agents.TryGetValue(agent, out var configured) || string.IsNullOrWhiteSpace(configured.HeaderSource))
            return AgentAccess.Active;

        try
        {
            await ResolveAsync(agent, subject, attended: false, cancellationToken);
            return AgentAccess.Active;
        }
        catch (AgentRefusedException ex)
        {
            return AgentAccess.Of(ex.Refusal);
        }
    }

    /// <summary>
    /// The agent's source says the harness may act for the person again: what was kept of them at the agent is forgotten,
    /// and held work goes on.
    /// </summary>
    public void Resume(string agent, string subject)
    {
        _kept.TryRemove((agent, subject), out _);
        logger.LogInformation("The access of {Subject} is back", subject);
        Resumed?.Invoke(subject);
    }

    private async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        string agent, string? subject, bool attended, CancellationToken cancellationToken)
    {
        var configured = options.Value.Agents[agent];
        if (string.IsNullOrWhiteSpace(configured.HeaderSource))
            return configured.Headers;

        var key = (agent, subject ?? "");
        if (Recall(key) is { } held)
            return held.Headers ?? throw new AgentRefusedException(held.Refusal!);

        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Recall(key) is { } raced)
                return raced.Headers ?? throw new AgentRefusedException(raced.Refusal!);

            var answer = await AskAsync(configured, new AgentHeadersRequest { Agent = agent, Subject = subject, Attended = attended }, cancellationToken);
            var now = clock.GetUtcNow();
            if (answer.Refusal is { } refusal)
            {
                if (refusal.Lasting)
                    _kept[key] = new Kept(null, refusal, now + options.Value.RefusalTtl);
                throw new AgentRefusedException(refusal);
            }

            var headers = new Dictionary<string, string>(configured.Headers, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in answer.Headers)
                headers[name] = value;
            if (answer.Until is { } until && until - options.Value.HeadersSkew > now)
                _kept[key] = new Kept(headers, null, until - options.Value.HeadersSkew);
            return headers;
        }
        finally
        {
            gate.Release();
        }
    }

    private Kept? Recall((string, string) key) =>
        _kept.TryGetValue(key, out var kept) && kept.Until > clock.GetUtcNow() ? kept : null;

    private async Task<AgentHeadersAnswer> AskAsync(AgentOptions configured, AgentHeadersRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.PostAsync(
                configured.HeaderSource, JsonContent.Create(request, AgentContractsJsonContext.Default.AgentHeadersRequest), cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw Passing(configured, $"it answered {(int)response.StatusCode}");
            return await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AgentHeadersAnswer, cancellationToken)
                ?? throw Passing(configured, "it answered nothing");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Could not ask the header source of {Agent}: {Reason}", request.Agent, ex.Message);
            throw Passing(configured, "it could not be reached", unanswered: true);
        }
        catch (JsonException)
        {
            throw Passing(configured, "its answer was not readable");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Passing(configured, "it did not answer in time", unanswered: true);
        }
    }

    private static AgentRefusedException Passing(AgentOptions configured, string why, bool unanswered = false) => new(
        new AgentRefusal
        {
            Text = $"{configured.Name} could not be reached as the person ({why}), so nothing was done. Try again shortly.",
            Notice = $"{configured.Name} cannot be reached now",
            Lasting = false,
        },
        unanswered);

    private sealed record Kept(IReadOnlyDictionary<string, string>? Headers, AgentRefusal? Refusal, DateTimeOffset Until);
}
