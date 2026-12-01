using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Picks up the plugin's work at the harness whenever the plugin registers there (its first registration, and each one
/// after the harness lost the profile, which is a harness that restarted) and whenever a turn of its own ends
/// (<c>GET /work</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>A running turn the plugin holds no reader of</b> started before this process did, so nothing runs its tools: it is
/// read again (<see cref="PluginTurns.Adopt"/>) as its person, whose token comes from the session the assistant holds for
/// them. A turn under a profile a client registered is the client's to read, and is left to it.
/// </para>
/// <para>
/// <b>A queued message whose turn is due</b> is the oldest its conversation's inbox holds once nothing there takes input:
/// its turn is started as its person, through the assistant's session, with the context built then, naming the input.
/// </para>
/// <para>
/// <b>An unfinished conversation</b> is one the harness stopped mid-turn: the turn is resumed as its person, from the
/// steps it wrote, with the plugin's rules and context, as a person's own resume would be. A person the assistant holds
/// no session for is left until they write again. A plugin that relays client profiles resumes nothing: an unfinished
/// turn does not say whose profile it ran under.
/// </para>
/// </remarks>
internal sealed class WorkPickup : IHostedService
{
    private readonly PluginRegistration _registration;
    private readonly HarnessClient _harness;
    private readonly PluginTurns _turns;
    private readonly IPersonCredentials _credentials;
    private readonly IPluginTurnContext _context;
    private readonly AssistantPluginOptions _options;
    private readonly ILogger<WorkPickup> _logger;
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private int _pending;

    public WorkPickup(
        PluginRegistration registration, HarnessClient harness, PluginTurns turns, IPersonCredentials credentials,
        IPluginTurnContext context, IOptions<AssistantPluginOptions> options, ILogger<WorkPickup> logger)
    {
        _registration = registration;
        _harness = harness;
        _turns = turns;
        _credentials = credentials;
        _context = context;
        _options = options.Value;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _registration.Registered += Request;
        _turns.TurnEnded += Request;
        if (_registration.Hash is not null)
            Request();
        _ = PollAsync();
        return Task.CompletedTask;
    }

    // A wake waits in a conversation nothing runs on until the plugin asks for its work.
    private async Task PollAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_options.WorkPollInterval);
            while (await timer.WaitForNextTickAsync(_stopping.Token))
                if (_registration.Hash is not null)
                    Request();
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _registration.Registered -= Request;
        _turns.TurnEnded -= Request;
        await _stopping.CancelAsync();
    }

    // Registrations that come together are one pickup: a pass already waiting covers them.
    private void Request()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1)
            return;
        _ = Task.Run(PassAsync, CancellationToken.None);
    }

    private async Task PassAsync()
    {
        await _running.WaitAsync(_stopping.Token).ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _pending, 0);
            await PickUpAsync(_stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is HarnessException or HttpRequestException)
        {
            _logger.LogWarning("Could not read the work the harness holds for {Plugin}: {Reason}", _registration.Profile.Id, ex.Message);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>One pass over what the harness holds. Internal so a test drives it.</summary>
    internal async Task PickUpAsync(CancellationToken cancellationToken)
    {
        var work = await _harness.WorkAsync(cancellationToken);
        var own = _registration.Hash;
        foreach (var running in work.Running)
        {
            if (_turns.Holds(running.TurnId) || running.ProfileHash != own)
                continue;
            _turns.Adopt(running, await _credentials.HeldAsync(running.Subject, running.DisplayName, cancellationToken));
        }

        // A queued message's turn is due: started as its person, with context built now, as a resume is. One sent under a
        // profile a client registered is the client's to start.
        foreach (var queued in work.Queued)
        {
            // A schedule's wake is the plugin's own whichever of its profiles stood when it fired.
            if (queued.ProfileHash != own && queued.Source is null)
                continue;
            if (await _credentials.HeldAsync(queued.Subject, queued.DisplayName, cancellationToken) is not { } sender)
            {
                _logger.LogInformation(
                    "Conversation {Conversation} of {Subject} has a queued message and the assistant holds no session for them; it waits for them",
                    queued.ConversationId, queued.Subject);
                continue;
            }

            try
            {
                // A wake's check runs before its turn, without the model; one that says no leaves the wake to the harness.
                if (queued.Check is { } check)
                {
                    var (text, failed) = await _turns.CheckAsync(sender, queued.ConversationId, check, cancellationToken);
                    var answer = await _harness.CheckWorkAsync(queued.InputId, new WorkCheckPost { Text = text, IsError = failed }, cancellationToken);
                    if (!answer.Wake)
                        continue;
                }

                var context = await _context.BuildAsync(sender, queued.ConversationId, cancellationToken);
                await _turns.StartAsync(
                    new StartTurn(sender, queued.ConversationId, queued.MessageId, "", VoiceStyle: false, context, InputId: queued.InputId),
                    cancellationToken);
                _logger.LogInformation("Started the queued message of conversation {Conversation} of {Subject}", queued.ConversationId, queued.Subject);
            }
            catch (HarnessException ex)
            {
                _logger.LogWarning("Starting the queued message of conversation {Conversation} of {Subject} failed: {Error}",
                    queued.ConversationId, queued.Subject, ex.Error);
            }
        }

        if (_options.ClientProfiles)
            return;

        foreach (var left in work.Unfinished)
        {
            if (await _credentials.HeldAsync(left.Subject, left.DisplayName ?? left.Subject, cancellationToken) is not { } person)
            {
                _logger.LogInformation(
                    "Conversation {Conversation} of {Subject} has an unfinished turn and the assistant holds no session for them; it waits for them",
                    left.ConversationId, left.Subject);
                continue;
            }

            try
            {
                var context = await _context.BuildAsync(person, left.ConversationId, cancellationToken);
                await _turns.StartAsync(
                    new StartTurn(
                        person, left.ConversationId, $"resume:{left.ConversationId}:{left.StartedAt.ToUnixTimeMilliseconds()}", "",
                        VoiceStyle: false, context, Resume: true),
                    cancellationToken);
                _logger.LogInformation("Resumed the unfinished turn of conversation {Conversation} of {Subject}", left.ConversationId, left.Subject);
            }
            catch (HarnessException ex)
            {
                _logger.LogWarning("Resuming conversation {Conversation} of {Subject} failed: {Error}", left.ConversationId, left.Subject, ex.Error);
            }
        }
    }
}
