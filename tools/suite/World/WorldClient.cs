using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Assistant.Suite.World;

// The world server's control routes, as the suite's contract states them (tools/suite/README.md).

public sealed record WorldHealth(bool Ready);

public sealed record WorldCaseRequest(string CaseFile);

/// <summary>Who the case's person is, and the agent's application and audience.</summary>
public sealed record WorldCase(string Subject, string Application, string Audience);

public sealed record WorldBeforeRequest(string CaseFile, int Turn);

public sealed record WorldEmpty;

public sealed record WorldPersonRequest(string Subject);

public sealed record WorldToken(string Token);

public sealed record WorldChange(string Kind, string Text);

public sealed record WorldChanges(IReadOnlyList<WorldChange> Changes);

/// <summary>A call as the world server's checks read it; the arguments are their JSON text.</summary>
public sealed record TranscriptCall(string Tool, string Arguments, string Result, bool Failed, string? Card);

public sealed record TranscriptTurn(
    string Say, string Reply, IReadOnlyList<TranscriptCall> Calls, IReadOnlyList<string> Asked, IReadOnlyList<string> Questions);

public sealed record Transcript(IReadOnlyList<TranscriptTurn> Turns);

public sealed record WorldCheckRequest(string CaseFile, Transcript Transcript);

public sealed record WorldCheck(IReadOnlyList<string> Failures);

/// <summary>A product's world server, reached at its address.</summary>
public sealed class WorldClient(HttpClient http)
{
    private static SuiteJsonContext Context => SuiteJsonContext.Default;

    /// <summary>Whether the world server answers that it serves.</summary>
    public async Task<bool> ReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await http.GetFromJsonAsync("suite/health", Context.WorldHealth, cancellationToken))?.Ready == true;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public Task<WorldCase> LoadCaseAsync(string caseFile, CancellationToken cancellationToken) =>
        PostAsync("suite/case", new WorldCaseRequest(caseFile), Context.WorldCaseRequest, Context.WorldCase, cancellationToken);

    public Task<WorldEmpty> BeforeAsync(string caseFile, int turn, CancellationToken cancellationToken) =>
        PostAsync("suite/before", new WorldBeforeRequest(caseFile, turn), Context.WorldBeforeRequest, Context.WorldEmpty, cancellationToken);

    public async Task<string> PersonTokenAsync(string subject, CancellationToken cancellationToken) =>
        (await PostAsync("suite/tokens/person", new WorldPersonRequest(subject), Context.WorldPersonRequest, Context.WorldToken, cancellationToken)).Token;

    public async Task<string> AssistantTokenAsync(CancellationToken cancellationToken) =>
        (await PostAsync("suite/tokens/assistant", new WorldEmpty(), Context.WorldEmpty, Context.WorldToken, cancellationToken)).Token;

    public async Task<IReadOnlyList<WorldChange>> ChangesAsync(CancellationToken cancellationToken) =>
        (await http.GetFromJsonAsync("suite/changes", Context.WorldChanges, cancellationToken))?.Changes
        ?? throw new InvalidOperationException("The world server answered no changes.");

    public async Task<IReadOnlyList<string>> CheckAsync(string caseFile, Transcript transcript, CancellationToken cancellationToken) =>
        (await PostAsync("suite/check", new WorldCheckRequest(caseFile, transcript), Context.WorldCheckRequest, Context.WorldCheck, cancellationToken)).Failures;

    private async Task<TAnswer> PostAsync<TBody, TAnswer>(
        string route, TBody body, JsonTypeInfo<TBody> bodyType, JsonTypeInfo<TAnswer> answerType, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync(route, JsonContent.Create(body, bodyType), cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"The world server answered {(int)response.StatusCode} to {route}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        return await response.Content.ReadFromJsonAsync(answerType, cancellationToken)
            ?? throw new InvalidOperationException($"The world server answered nothing to {route}.");
    }
}
