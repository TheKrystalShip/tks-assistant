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
    IVendor vendor, VendorProcess process, Door door, IOptions<OutsideOptions> options, HarnessState state, TimeProvider clock, ILogger<OutsideStanding> logger) : IOutsideStanding
{
    private readonly SemaphoreSlim _asking = new(1, 1);
    private volatile int _sessionIn;
    private volatile Trouble? _last;

    private sealed record Trouble(VendorTrouble What);

    /// <summary>A session that only the allowance is read through: it is lent nothing.</summary>
    private sealed class Nobody : IBehindTheDoor
    {
        public IReadOnlyList<LlmToolDefinition> Tools => [];

        public Task<DoorAnswer> CallAsync(string tool, System.Text.Json.JsonElement arguments, CancellationToken cancellationToken) =>
            Task.FromResult(new DoorAnswer(["There is nothing to call."], [], true));
    }

    /// <summary>The model that answers.</summary>
    public string Model => options.Value.Model is { Length: > 0 } chosen ? chosen : vendor.Model;

    /// <summary>The folder its sessions stand in, which is empty.</summary>
    public string Folder => Directory.CreateDirectory(Path.Combine(state.Directory, "outside", vendor.Id)).FullName;

    /// <summary>A session was opened in the program that runs.</summary>
    public void Opened() => _sessionIn = process.Run;

    /// <summary>A turn was answered.</summary>
    public void Answered() => _last = null;

    /// <summary>A turn was not answered.</summary>
    public void Failed(VendorTrouble why) => _last = new Trouble(why);

    public async Task<OutsideStatus> ReadAsync(CancellationToken cancellationToken)
    {
        var status = new OutsideStatus { Vendor = vendor.Id, Name = vendor.Name, Model = Model };
        await _asking.WaitAsync(cancellationToken);
        try
        {
            var signed = await process.AccountAsync(cancellationToken);
            if (signed.State == "unauthenticated")
                return status with { State = OutsideStates.SignedOut };
            var account = signed.Accounts?.FirstOrDefault(a => a.Active) ?? signed.Accounts?.FirstOrDefault();
            var choices = await TryAsync("session/options", new InFolder(Folder), VendorJson.Default.AcpCallInFolder, VendorJson.Default.AnswerOfSessionChoices, cancellationToken);
            var pools = (await QuotaAsync(cancellationToken))?.Pools ?? [];
            var now = clock.GetUtcNow();
            status = status with
            {
                Account = account?.Label,
                Email = account?.Email,
                Models = [.. (choices?.ConfigOptions?.FirstOrDefault(o => o.Category == "model")?.Options ?? []).Where(o => o.Value is { Length: > 0 })
                    .Select(o => new OutsideModel { Id = o.Value!, Name = o.Name ?? o.Value! })],
                Used = [.. (pools.FirstOrDefault()?.Meters ?? []).Where(m => m is { Window.Length: > 0, UsedPercent: not null })
                    .Select(m => new OutsideUse { Window = m.Window!, Percent = m.UsedPercent!.Value, Until = m.ResetsAt })],
            };

            switch (_last?.What)
            {
                case VendorTrouble.OutOfUsage:
                    var meters = pools.SelectMany(p => p.Meters ?? []).ToList();
                    var full = meters.Where(m => m.Status == "exceeded" && m.ResetsAt > now).ToList();
                    // It says how much is used, and that there is something again.
                    if (meters.Count > 0 && full.Count == 0)
                        break;
                    return status with { State = OutsideStates.Spent, Until = full.Max(m => m.ResetsAt) };
                case VendorTrouble.Unreachable when !await process.ReachesAsync(cancellationToken):
                    return status with { State = OutsideStates.Unreachable };
            }

            return status;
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

    // The allowance is read through a session of the program's, and it says nothing before there is one.
    private async Task<QuotaStatus?> QuotaAsync(CancellationToken cancellationToken)
    {
        if (process.Run != 0 && _sessionIn == process.Run)
            return await AskAsync();
        var address = await door.OpenAsync(new Nobody(), cancellationToken);
        try
        {
            var opened = await process.AskAsync(
                id => vendor.Open(id, new SessionWish(null, Folder, "Wait.", address, Model)), VendorJson.Default.AnswerOfSessionOpened, cancellationToken);
            var said = await AskAsync();
            if (opened.SessionId is { } session)
                await TryAsync("session/delete", new OfSession(session), VendorJson.Default.AcpCallOfSession, VendorJson.Default.AnswerOfAnyResult, cancellationToken);
            return said;
        }
        catch (VendorException refused)
        {
            logger.LogDebug("{Vendor} opened no session to read its allowance through: {Reason}", vendor.Name, refused.Message);
            return null;
        }
        finally
        {
            door.Close(address);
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
