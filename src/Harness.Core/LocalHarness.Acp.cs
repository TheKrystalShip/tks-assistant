using System.Reflection;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Acp;

namespace TheKrystalShip.Harness;

public sealed partial class LocalHarness
{
    /// <summary>What a hands-free session does with what is said in it.</summary>
    internal Voice.VoiceDesk? Voice => _voice?.Invoke();

    private readonly Func<Voice.VoiceDesk>? _voice;

    /// <summary>
    /// The harness as an agent of the Agent Client Protocol, for one client of one person (<c>docs/harness-protocol.md</c>).
    /// The caller carries the messages: the client's in, the agent's out.
    /// </summary>
    public Answer<AcpConnection> OpenAcp(string plugin, AcpOpening opening) => string.IsNullOrWhiteSpace(opening.Subject)
        ? Answer<AcpConnection>.Refused(HarnessErrors.BadRequest, "The person's subject is required.")
        : Answer<AcpConnection>.Of(new AcpConnection(this, plugin, opening, _logger));
}

/// <summary>What a client was told since the last read, each a message of the protocol, and whether nothing more will come.</summary>
public sealed record AcpMessages(IReadOnlyList<byte[]> Messages, bool Ended);

/// <summary>One client's connection to the harness by the Agent Client Protocol. Ending it stops no turn.</summary>
public sealed class AcpConnection : IDisposable
{
    private static readonly AssemblyName Host = (Assembly.GetEntryAssembly() ?? typeof(AcpConnection).Assembly).GetName();

    private readonly Connection _client;
    private readonly PersonHarness _harness;
    private readonly Acp.Agent _agent;
    private readonly Lock _taking = new();

    internal AcpConnection(LocalHarness harness, string plugin, AcpOpening opening, ILogger logger)
    {
        _client = new Connection(logger);
        _harness = new PersonHarness(harness, plugin, opening, logger);
        _agent = opening.Surface
            ? new SurfaceAgent(_harness, _client, plugin, Host)
            : new AcpAgent(_harness, _client, plugin, opening.Folder ?? "/", Host);
        _ = Task.Run(FollowAsync);
    }

    /// <summary>Takes the client's next message. Messages are given in the order they were sent.</summary>
    public void Send(byte[] message)
    {
        lock (_taking)
            _client.Take(_agent, message);
    }

    /// <summary>
    /// What goes with the person's next message, and whether they are there, in place of what stood. Whose connection it is, and
    /// what kind of client, was said when it opened.
    /// </summary>
    public void Open(AcpOpening opening) => _harness.Opening = opening;

    /// <summary>What the client was told since the last read; when there is nothing yet, waits up to <paramref name="wait"/>.</summary>
    public async Task<AcpMessages> NextAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var (messages, over) = await _client.NextAsync(wait, cancellationToken);
        return new AcpMessages(messages, over);
    }

    public void Dispose()
    {
        _harness.Leave();
        _client.End();
    }

    private async Task FollowAsync()
    {
        try
        {
            await _agent.FollowAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // A client that hears nothing of its turns is better told that the connection ended.
            _client.Logger.LogError(ex, "A person's events could not be followed; the client's connection ends");
            _client.End();
        }
    }
}
