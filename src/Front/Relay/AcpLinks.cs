using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>A page asks for a socket: anew, or to go on with a link after the messages it was given.</summary>
internal sealed record AcpOpenBody(string? Link, long Received);

/// <summary>What opens the socket, once and soon.</summary>
/// <param name="Link">The link, by which the page comes back.</param>
/// <param name="Ticket">Given in the socket's address, since a browser sends no header with one.</param>
/// <param name="Resumed">Whether the link goes on. Otherwise nothing of an earlier one stands, and the page begins with <c>initialize</c>.</param>
/// <param name="Received">How many of the page's messages arrived. It sends those after them again.</param>
internal sealed record AcpOpened(string Link, string Ticket, bool Resumed, long Received);

/// <summary>
/// The way of the sites' pages to the harness's agent of the Agent Client Protocol: a person signs in by a request of their own,
/// is given a ticket, and opens a websocket with it. Behind each link stands a connection to the harness that is that person's at
/// their site's agent. What passes between the two is not read here.
/// </summary>
internal sealed class AcpLinks
{
    /// <summary>How long a page that is gone may take to come back to its link, as long as the harness keeps a turn's frames.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);

    /// <summary>How long a ticket opens a socket.</summary>
    public static readonly TimeSpan TicketLife = TimeSpan.FromSeconds(30);

    /// <summary>How many links a person has at an agent. One more ends the one unused for longest.</summary>
    public const int PerPerson = 12;

    private sealed class Entry(string id, string agent, string subject, AcpLink link, AcpSocket harness, AcpOpening opening, ITimer leaving)
    {
        public string Id { get; } = id;
        public string Agent { get; } = agent;
        public string Subject { get; } = subject;
        public AcpLink Link { get; } = link;
        public AcpSocket Harness { get; } = harness;

        /// <summary>What the harness was told of the person last.</summary>
        public AcpOpening Opening { get; set; } = opening;
        public ITimer Leaving { get; } = leaving;
        public SemaphoreSlim Turning { get; } = new(1, 1);
        public DateTimeOffset UsedAt { get; set; }
        public string? Ticket { get; set; }

        /// <summary>Says to the harness whose the messages are and whether their page is there, when that is not what it was told last.</summary>
        public async Task SayAsync(AcpOpening opening)
        {
            if (opening != Opening)
                await Harness.OpenAsync(Opening = opening, Link.Ended);
        }
    }

    private sealed record Ticket(Entry Entry, long Had, string Origin, DateTimeOffset Until, DateTimeOffset? SignedInUntil);

    private readonly ConcurrentDictionary<string, Entry> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly HarnessClient _harness;
    private readonly PresenceBook _presence;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TimeProvider _clock;
    private readonly ILogger<AcpLinks> _logger;

    public AcpLinks(HarnessClient harness, PresenceBook presence, IHostApplicationLifetime lifetime, TimeProvider clock, ILogger<AcpLinks> logger)
    {
        (_harness, _presence, _lifetime, _clock, _logger) = (harness, presence, lifetime, clock, logger);
        lifetime.ApplicationStopping.Register(() =>
        {
            foreach (var entry in _links.Values)
                End(entry);
        });
    }

    /// <summary>Gives the caller a ticket to a new link, or to the one they come back to.</summary>
    public async Task<AcpOpened> OpenAsync(Caller caller, AcpOpenBody body, string? timeZone, string origin)
    {
        if (body.Link is { } known && _links.TryGetValue(known, out var kept) && kept.Agent == caller.Agent && kept.Subject == caller.Subject)
        {
            await kept.Turning.WaitAsync();
            try
            {
                Forget(kept);
                if (await kept.Link.LetGoAsync(body.Received) is { } received)
                {
                    await kept.SayAsync(OpeningOf(caller, timeZone));
                    return Admit(kept, body.Received, resumed: true, received);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                // The harness ended the connection meanwhile: the page begins anew.
            }
            finally
            {
                kept.Turning.Release();
            }

            End(kept);
        }

        return Admit(await BeginAsync(caller, timeZone), 0, resumed: false, 0);

        AcpOpened Admit(Entry entry, long had, bool resumed, long received)
        {
            var ticket = RandomNumberGenerator.GetHexString(48, lowercase: true);
            entry.Ticket = ticket;
            entry.UsedAt = _clock.GetUtcNow();
            entry.Leaving.Change(Kept, Timeout.InfiniteTimeSpan);
            _tickets[ticket] = new Ticket(entry, had, origin, _clock.GetUtcNow() + TicketLife, caller.Until);
            return new AcpOpened(entry.Id, ticket, resumed, received);
        }
    }

    /// <summary>Serves the socket a ticket opens. The ticket is spent, whatever comes of it.</summary>
    public async Task ServeAsync(HttpContext http)
    {
        var now = _clock.GetUtcNow();
        var given = http.Request.Query["ticket"].ToString();
        if (!http.WebSockets.IsWebSocketRequest
            || !_tickets.TryRemove(given, out var ticket)
            || ticket.Until < now || ticket.Origin != http.Request.Headers.Origin.ToString())
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var entry = ticket.Entry;
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        // The page signs in again as often as its token is renewed, and loses nothing by it.
        using var signedIn = new CancellationTokenSource(
            ticket.SignedInUntil is { } until ? TimeSpan.FromTicks(Math.Max(0, (until - now).Ticks)) : Timeout.InfiniteTimeSpan, _clock);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, signedIn.Token);
        Task serving;
        await entry.Turning.WaitAsync();
        try
        {
            // The page asked again while this socket was being opened, and has another ticket.
            if (entry.Ticket != given)
                return;
            entry.Ticket = null;
            entry.Leaving.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            await entry.SayAsync(entry.Opening with { Watches = false });
            serving = entry.Link.ServeAsync(socket, ticket.Had, ending.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The harness went meanwhile: the page is let go, and begins anew.
            return;
        }
        finally
        {
            entry.Turning.Release();
        }

        using (_presence.Enter(entry.Agent, entry.Subject))
            await serving;

        await entry.Turning.WaitAsync();
        try
        {
            entry.UsedAt = _clock.GetUtcNow();
            if (!entry.Link.Attached)
            {
                entry.Leaving.Change(Kept, Timeout.InfiniteTimeSpan);
                await entry.SayAsync(entry.Opening with { Watches = true });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The link is over, and with it the harness's connection.
        }
        finally
        {
            entry.Turning.Release();
        }
    }

    private async Task<Entry> BeginAsync(Caller caller, string? timeZone)
    {
        var opening = OpeningOf(caller, timeZone);
        var harness = await _harness.OpenAcpAsync(caller.Agent, opening, _lifetime.ApplicationStopping);
        var theirs = _links.Values.Where(e => e.Agent == caller.Agent && e.Subject == caller.Subject).OrderBy(e => e.UsedAt).ToList();
        foreach (var oldest in theirs.Take(theirs.Count - PerPerson + 1))
            End(oldest);

        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var entry = new Entry(
            id, caller.Agent, caller.Subject, new AcpLink(), harness, opening, _clock.CreateTimer(_ => End(id), null, Kept, Timeout.InfiniteTimeSpan));
        _links[id] = entry;
        _ = CarryAsync(entry);
        return entry;
    }

    // Carries a link's messages until the page or the harness is done with it.
    private async Task CarryAsync(Entry entry)
    {
        var (link, harness) = (entry.Link, entry.Harness);
        try
        {
            await await Task.WhenAny(ToHarnessAsync(), ToPageAsync());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The harness's connection for {Agent} broke; its page begins anew", entry.Agent);
        }

        End(entry);
        harness.Dispose();

        async Task ToHarnessAsync()
        {
            while (await link.ReadAsync(link.Ended) is { } message)
                await harness.SendAsync(message, link.Ended);
        }

        async Task ToPageAsync()
        {
            while (await harness.ReadAsync(link.Ended) is { } message)
                link.Write(message);
        }
    }

    private void End(string id)
    {
        if (_links.TryGetValue(id, out var entry))
            End(entry);
    }

    private void End(Entry entry)
    {
        _links.TryRemove(entry.Id, out _);
        Forget(entry);
        entry.Leaving.Dispose();
        entry.Link.End();
    }

    private void Forget(Entry entry)
    {
        if (entry.Ticket is { } ticket)
            _tickets.TryRemove(ticket, out _);
        entry.Ticket = null;
    }

    // The page is there once its socket is.
    private static AcpOpening OpeningOf(Caller caller, string? timeZone) => new()
    {
        Watches = true,
        Subject = caller.Subject,
        DisplayName = caller.DisplayName,
        Surface = true,
        TimeZone = timeZone,
        Source = string.IsNullOrWhiteSpace(caller.AgentOptions.SiteName) ? null : caller.AgentOptions.SiteName,
        MayDraw = caller.MayDraw,
        MayManageKnowledge = caller.MaySeeModels,
        MayPickModel = caller.MaySeeModels,
    };
}
