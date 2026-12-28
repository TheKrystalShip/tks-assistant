using System.Globalization;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Outside.Router;

/// <summary>How OpenRouter stands: the models of the account, what is used and left of it, and why it cannot answer.</summary>
internal sealed class RouterStanding(RouterHttp http, RouterCatalogue catalogue, TimeProvider clock, ILogger<RouterStanding> logger) : IOutsideStanding
{
    // A model that was turned away may answer again at any moment, and nothing says when.
    private static readonly TimeSpan BusyFor = TimeSpan.FromMinutes(5);

    private volatile Trouble? _last;

    private sealed record Trouble(RouterTrouble What, DateTimeOffset At);

    /// <summary>A request was answered.</summary>
    public void Answered() => _last = null;

    /// <summary>A request was not answered.</summary>
    public void Failed(RouterTrouble why) => _last = new Trouble(why, clock.GetUtcNow());

    public async Task<OutsideStatus> ReadAsync(CancellationToken cancellationToken)
    {
        var status = new OutsideStatus { Vendor = RouterServices.Id, Name = RouterServices.Name };
        try
        {
            var (asked, keyed, counted) = (catalogue.AllAsync(cancellationToken), http.ReadAsync("key", RouterJson.Default.Key, cancellationToken), http.ReadAsync("credits", RouterJson.Default.Credits, cancellationToken));
            var (models, key, credits) = (await asked, await keyed, await counted);
            var chosen = await catalogue.ChosenAsync(cancellationToken);
            var now = clock.GetUtcNow();
            // The day of the free requests is the one of UTC.
            var tomorrow = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
            var left = Math.Max(0, Math.Min(credits.TotalCredits - credits.TotalUsage, key.LimitRemaining ?? decimal.MaxValue));
            status = status with
            {
                Options = OptionsOf(models, chosen),
                Credits = (double)decimal.Round(left, 2, MidpointRounding.ToZero),
                Used = key.FreeModelDailyRequests is { Limit: > 0 } free
                    ? [new OutsideUse { Window = "P1D", What = OutsideLacks.FreeRequests, Percent = Math.Min(100, 100.0 * free.Used / free.Limit), Count = free.Used, Most = free.Limit, Until = tomorrow }] : [],
            };
            return _last switch
            {
                { What: RouterTrouble.NoFreeRequests } when key.FreeModelDailyRequests is not { Remaining: > 0 } => status with { State = OutsideStates.Spent, Lacks = OutsideLacks.FreeRequests, Until = tomorrow },
                { What: RouterTrouble.NoCredits } when !chosen.Free => status with { State = OutsideStates.Spent, Lacks = OutsideLacks.Credits },
                { What: RouterTrouble.Busy } busy when now - busy.At < BusyFor => status with { State = OutsideStates.Busy },
                _ => status,
            };
        }
        catch (RouterException refused)
        {
            logger.LogWarning("How OpenRouter stands is not known: {Reason}", refused.Message);
            return status with { State = refused.Trouble switch { RouterTrouble.SignedOut => OutsideStates.SignedOut, RouterTrouble.Unreachable => OutsideStates.Unreachable, _ => OutsideStates.Refused } };
        }
    }

    private IReadOnlyList<OutsideOption> OptionsOf(IReadOnlyList<RouterModel> models, RouterModel chosen)
    {
        var model = new OutsideOption
        {
            Id = "model", Category = "model", Name = "Model", Value = chosen.Id,
            Choices = [.. models.Select(m => new OutsideChoice { Id = m.Id, Name = RouterCatalogue.NameOf(m), PriceIn = Million(m.Pricing?.Prompt), PriceOut = Million(m.Pricing?.Completion), Unfit = RouterCatalogue.Unfit(m) })],
        };
        return catalogue.EffortOf(chosen) is not { } effort ? [model]
            :
            [
                model,
                new OutsideOption
                {
                    Id = "effort", Category = "thought_level", Name = "Effort", Value = effort,
                    // From the least to the most, which is the other way round than it lists them.
                    Choices = [.. chosen.Reasoning!.SupportedEfforts!.Reverse().Select(e => new OutsideChoice { Id = e, Name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(e) })],
                },
            ];
    }

    private static double? Million(string? price) => RouterPrice.Of(price) is { } token ? (double)(token * 1_000_000) : null;
}
