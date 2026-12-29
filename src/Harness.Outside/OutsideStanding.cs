using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Hosting;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside;

/// <summary>How the agent that answers in place of the language model stands: whose account it is on, what is left of it, and why it cannot answer.</summary>
public interface IOutsideStanding
{
    Task<OutsideStatus> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Asks the vendor each time, and remembers of the turns only why the last one failed: that nothing is left is an error of a turn, and that its
/// server is not reached shows in one.
/// </summary>
internal sealed class OutsideStanding(
    IVendor vendor, VendorProcess process, Door door, IOptions<OutsideOptions> options, TimeProvider clock, ILogger<OutsideStanding> logger) : IOutsideStanding
{
    private readonly SemaphoreSlim _asking = new(1, 1);
    private volatile Session? _session;
    private volatile Trouble? _last;

    private sealed record Trouble(VendorTrouble What, DateTimeOffset? Until);

    // What the last session of a run of the program was opened with. It stays so: another setting is another start of the harness.
    private sealed record Session(int Run, IReadOnlyList<SessionOption> Options);

    /// <summary>A session that only the allowance is read through: it is lent nothing.</summary>
    private sealed class Nobody : IBehindTheDoor
    {
        public IReadOnlyList<LlmToolDefinition> Tools => [];

        public Task<DoorAnswer> CallAsync(string tool, System.Text.Json.JsonElement arguments, CancellationToken cancellationToken) =>
            Task.FromResult(new DoorAnswer(["There is nothing to call."], [], true));
    }

    /// <summary>What a session is opened with: what is set, and what holds where nothing is. The model comes first, since the rest is about it.</summary>
    public IReadOnlyList<OptionSet> Options =>
    [
        .. vendor.Defaults.Where(d => !options.Value.Options.ContainsKey(d.Key)).Concat(options.Value.Options.Where(o => o.Value.Length > 0 && !vendor.Idle.Contains(o.Key)))
            .OrderBy(o => o.Key == "model" ? 0 : 1).Select(o => OptionSet.Of(o.Key, o.Value)),
    ];

    /// <summary>A session was opened in the program that runs.</summary>
    public void Opened(SessionOpened session) => _session = new Session(process.Run, session.ConfigOptions ?? []);

    /// <summary>A turn was answered.</summary>
    public void Answered() => _last = null;

    /// <summary>A turn was not answered.</summary>
    /// <param name="until">When it is worth asking again, where the vendor says so.</param>
    public void Failed(VendorTrouble why, DateTimeOffset? until = null) => _last = new Trouble(why, until);

    public async Task<OutsideStatus> ReadAsync(CancellationToken cancellationToken)
    {
        var status = new OutsideStatus { Vendor = vendor.Id, Name = vendor.Name };
        await _asking.WaitAsync(cancellationToken);
        try
        {
            var signed = await process.AccountAsync(cancellationToken);
            if (signed.State == "unauthenticated")
                return status with { State = OutsideStates.SignedOut };
            var account = signed.Accounts?.FirstOrDefault(a => a.Active) ?? signed.Accounts?.FirstOrDefault();
            var (reported, quota) = await AskSessionAsync(cancellationToken);
            var pools = quota?.Pools ?? [];
            var now = clock.GetUtcNow();
            status = status with
            {
                Account = account?.Label,
                Email = account?.Email,
                Options = [.. reported.Where(o => o is { Key.Length: > 0, Type: "select" or "boolean", CurrentValue: not null } && !vendor.Idle.Contains(o.Key))
                    .OrderBy(o => o.Category == "model" ? 0 : 1)
                    .Select(o => new OutsideOption
                    {
                        Id = o.Key, Category = o.Category, Name = o.Name ?? o.Key, Value = o.CurrentValue!,
                        Choices = [.. (o.Options ?? []).Where(c => c.Value is { Length: > 0 }).Select(c => new OutsideChoice { Id = c.Value!, Name = c.Name ?? c.Value! })],
                    })],
                Used = [.. (pools.FirstOrDefault()?.Meters ?? []).Where(m => m is { Window.Length: > 0, UsedPercent: not null })
                    .Select(m => new OutsideUse { Window = m.Window!, Percent = m.UsedPercent!.Value, Until = m.ResetsAt })],
            };

            switch (_last?.What)
            {
                case VendorTrouble.OutOfUsage:
                    var meters = pools.SelectMany(p => p.Meters ?? []).ToList();
                    var full = meters.Where(m => m.Status == "exceeded" && m.ResetsAt > now).ToList();
                    // It says how much is used, and that there is something again.
                    if (meters.Count > 0 && full.Count == 0 || meters.Count == 0 && _last.Until <= now)
                        break;
                    return status with { State = OutsideStates.Spent, Until = full.Max(m => m.ResetsAt) ?? _last.Until };
                case VendorTrouble.OutOfFree when _last.Until is null || _last.Until > now:
                    return status with { State = OutsideStates.Spent, Lacks = OutsideLacks.FreeRequests, Until = _last.Until };
                case VendorTrouble.Unreachable when !await process.ReachesAsync(cancellationToken):
                    return status with { State = OutsideStates.Unreachable };
            }

            return status;
        }
        catch (VendorException refused) when (vendor.Read(refused.Error) == VendorTrouble.SignedOut)
        {
            // One that does not say it when it is asked says it when a session is wanted.
            return status with { State = OutsideStates.SignedOut };
        }
        catch (VendorException refused) when (vendor.Read(refused.Error) == VendorTrouble.NoModels)
        {
            return status with { State = OutsideStates.NoModels };
        }
        catch (VendorException refused)
        {
            logger.LogWarning("{Vendor} opens no session: {Reason}", vendor.Name, refused.Message);
            return status with { State = OutsideStates.Refused };
        }
        catch (VendorGoneException)
        {
            return status with { State = OutsideStates.Down };
        }
        finally
        {
            _asking.Release();
        }
    }

    // Both are a session's to say, and there may be none yet: then one is opened for it, and deleted.
    private async Task<(IReadOnlyList<SessionOption> Options, QuotaStatus? Quota)> AskSessionAsync(CancellationToken cancellationToken)
    {
        if (_session is { } there && process.Run != 0 && there.Run == process.Run)
            return (there.Options, await AskAsync());
        var address = await door.OpenAsync(new Nobody(), cancellationToken);
        try
        {
            var opened = await process.OpenAsync(new SessionWish(null, process.Folder, "Wait.", address, Options, Aside: true), cancellationToken);
            var said = await AskAsync();
            if (opened.SessionId is { } session)
                await DeleteAsync(session);
            return (opened.ConfigOptions ?? [], said);
        }
        finally
        {
            door.Close(address);
        }

        async Task DeleteAsync(string session)
        {
            try
            {
                await process.DeleteAsync(session, cancellationToken);
            }
            catch (VendorException refused)
            {
                logger.LogDebug("{Vendor} did not delete the session it was asked through: {Reason}", vendor.Name, refused.Message);
            }
        }

        Task<QuotaStatus?> AskAsync() => TryAsync("quota/status", new AcpNothing(), VendorJson.Default.AcpCallAcpNothing, VendorJson.Default.AnswerOfQuotaStatus, cancellationToken);
    }

    // What a vendor does not know of is left out.
    private async Task<TResult?> TryAsync<TParams, TResult>(
        string method, TParams parameters, JsonTypeInfo<AcpCall<TParams>> call, JsonTypeInfo<AnswerOf<TResult>> answer, CancellationToken cancellationToken) where TResult : class
    {
        try
        {
            return await process.AskAsync(method, parameters, call, answer, cancellationToken);
        }
        catch (VendorException refused)
        {
            logger.LogDebug("{Vendor} did not answer {Method}: {Reason}", vendor.Name, method, refused.Message);
            return null;
        }
    }
}
