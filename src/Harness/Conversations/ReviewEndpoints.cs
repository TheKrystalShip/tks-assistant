using System.Globalization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// What an agent's reviewers read across every person of the agent: who has talked to it, their
/// conversations (hidden ones too, flagged), one transcript in full and the agent's usage over a window.
/// Every route is scoped to the agent the request names, like all the rest. The harness never decides
/// who may review: the front does, from the site token's review action, in front of its relay of these routes.
/// </summary>
internal static class ReviewEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;
    private const int MaxNotes = 50;

    public static void MapReview(this IEndpointRouteBuilder routes)
    {
        const string Tag = "review";

        routes.MapGet(HarnessRoutes.ReviewPeople, PeopleAsync)
            .WithName("reviewPeople").WithTags(Tag)
            .Produces<ReviewPeople>();

        routes.MapGet(HarnessRoutes.ReviewConversations, ConversationsAsync)
            .WithName("reviewConversations").WithTags(Tag)
            .Produces<ReviewConversationList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/review/people/{subject}/conversations/{id}", ConversationAsync)
            .WithName("reviewConversation").WithTags(Tag)
            .Produces<ReviewConversation>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet(HarnessRoutes.ReviewUsage, UsageAsync)
            .WithName("reviewUsage").WithTags(Tag)
            .Produces<ReviewUsage>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    // ---- handlers -----------------------------------------------------------------------------

    private static async Task<IResult> PeopleAsync(HttpContext http, [FromServices] IConversationStore store)
    {
        var rows = await store.ListAllConversationsAsync(FrontAuthentication.AgentOf(http), true, http.RequestAborted);
        var people = rows
            .GroupBy(r => PersonOf(r.ConversationId))
            .Select(g => new ReviewPerson
            {
                Subject = g.Key,
                DisplayName = g.Where(r => r.UserDisplay is not null).MaxBy(r => r.LastActivityAt)?.UserDisplay,
                ConversationCount = g.Count(),
                HiddenCount = g.Count(r => r.Deleted),
                TurnCount = g.Sum(r => r.TurnCount),
                FirstActivityAt = g.Min(r => r.CreatedAt),
                LastActivityAt = g.Max(r => r.LastActivityAt),
            })
            .OrderByDescending(p => p.LastActivityAt)
            .ToList();
        return Results.Json(new ReviewPeople { People = people }, AgentContractsJsonContext.Default.ReviewPeople);
    }

    private static async Task<IResult> ConversationsAsync(HttpContext http, [FromServices] IConversationStore store)
    {
        var query = http.Request.Query;
        if (!TryDate(query["from"], out var from) || !TryDate(query["until"], out var until))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "from and until are ISO 8601 dates or times.");

        var deleted = query["deleted"].ToString();
        if (deleted.Length == 0)
            deleted = ReviewDeleted.Include;
        if (deleted is not (ReviewDeleted.Include or ReviewDeleted.Only or ReviewDeleted.Exclude))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"deleted is {ReviewDeleted.Include}, {ReviewDeleted.Only} or {ReviewDeleted.Exclude}.");

        if (!TryCount(query["limit"], DefaultLimit, 1, MaxLimit, out var limit)
            || !TryCount(query["offset"], 0, 0, int.MaxValue, out var offset))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"limit is 1 to {MaxLimit} and offset is 0 or more.");

        var person = query["person"].ToString();
        var rows = await store.ListAllConversationsAsync(
            FrontAuthentication.AgentOf(http), deleted != ReviewDeleted.Exclude, http.RequestAborted);
        var matching = rows
            .Where(r => person.Length == 0 || PersonOf(r.ConversationId) == person)
            .Where(r => deleted != ReviewDeleted.Only || r.Deleted)
            .Where(r => (from is null || r.LastActivityAt >= from) && (until is null || r.LastActivityAt < until))
            .OrderByDescending(r => r.LastActivityAt)
            .ThenBy(r => r.ConversationId, StringComparer.Ordinal)
            .ToList();

        return Results.Json(
            new ReviewConversationList
            {
                Total = matching.Count,
                Offset = offset,
                Conversations = [.. matching.Skip(offset).Take(limit).Select(InfoOf)],
            },
            AgentContractsJsonContext.Default.ReviewConversationList);
    }

    private static async Task<IResult> ConversationAsync(
        string subject, string id, HttpContext http,
        [FromServices] IConversationStore store, [FromServices] TimeProvider clock)
    {
        var plugin = FrontAuthentication.AgentOf(http);
        var key = ConversationKeys.Of(subject, id);
        var summary = (await store.ListAllConversationsAsync(plugin, true, http.RequestAborted))
            .FirstOrDefault(r => r.ConversationId == key);
        if (summary is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such conversation.");

        var entries = await store.GetHistoryAsync(plugin, key, http.RequestAborted);
        var now = clock.GetUtcNow();
        return Results.Json(
            new ReviewConversation
            {
                Person = subject,
                PersonDisplayName = summary.UserDisplay,
                Id = id,
                Title = summary.Title,
                Hidden = summary.Deleted,
                CreatedAt = summary.CreatedAt,
                LastActivityAt = summary.LastActivityAt,
                Entries = [.. entries.Select(e => ConversationShapes.EntryOf(e, now, subject))],
            },
            AgentContractsJsonContext.Default.ReviewConversation);
    }

    private static async Task<IResult> UsageAsync(HttpContext http, [FromServices] IConversationStore store)
    {
        var query = http.Request.Query;
        if (!TryDate(query["from"], out var from) || !TryDate(query["until"], out var until))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "from and until are ISO 8601 dates or times.");

        var turns = await store.ListTurnsAsync(FrontAuthentication.AgentOf(http), from, until, http.RequestAborted);
        return Results.Json(UsageOf(turns, from, until), AgentContractsJsonContext.Default.ReviewUsage);
    }

    // ---- shapes -------------------------------------------------------------------------------

    /// <summary>The subject a stored key belongs to: the key's scope, percent-decoded.</summary>
    internal static string PersonOf(string key)
    {
        var cut = key.IndexOf(':');
        return Uri.UnescapeDataString(cut < 0 ? key : key[..cut]);
    }

    private static string IdOf(string key)
    {
        var cut = key.IndexOf(':');
        return cut < 0 ? "" : key[(cut + 1)..];
    }

    private static ReviewConversationInfo InfoOf(ConversationSummary row) => new()
    {
        Person = PersonOf(row.ConversationId),
        PersonDisplayName = row.UserDisplay,
        Id = IdOf(row.ConversationId),
        Title = row.Title,
        CreatedAt = row.CreatedAt,
        LastActivityAt = row.LastActivityAt,
        TurnCount = row.TurnCount,
        Hidden = row.Deleted,
        ErrorTurns = row.ErrorTurns,
        CapHitTurns = row.CapHitTurns,
        EmptyTurns = row.EmptyTurns,
        RatedUp = row.PositiveTurns,
        RatedDown = row.NegativeTurns,
    };

    internal static ReviewUsage UsageOf(IReadOnlyList<ConversationEntry> entries, DateTimeOffset? from, DateTimeOffset? until)
    {
        var turns = entries.Where(e => e.Turn is not null).ToList();
        var durations = turns
            .Select(e => (long)Math.Max(0, (e.Turn!.CompletedAt - e.Turn.StartedAt).TotalMilliseconds))
            .Order()
            .ToList();

        var withUsage = turns.Where(e => e.Turn!.Usage is not null).Select(e => e.Turn!.Usage!).ToList();
        var withCache = withUsage.Where(u => u.CachedTokens is not null).ToList();
        var cachedTokens = withCache.Sum(u => (long)u.CachedTokens!.Value);
        var cachePrompt = withCache.Sum(u => (long)u.PromptTokens);

        var rated = turns.Where(e => e.Feedback is not null).ToList();
        var up = rated.Count(e => e.Feedback!.Rating == TurnFeedbackRating.Up);

        var calls = turns.SelectMany(e => e.Turn!.Tools).GroupBy(t => t.Name.Name, StringComparer.Ordinal)
            .Select(g =>
            {
                var times = g.Where(t => t.DurationMs > 0).Select(t => t.DurationMs).Order().ToList();
                return new ReviewToolUsage
                {
                    Tool = g.Key,
                    Calls = g.Count(),
                    Failed = g.Count(t => t.IsError),
                    MedianMs = times.Count > 0 ? Percentile(times, 50) : null,
                    MaxMs = times.Count > 0 ? times[^1] : null,
                };
            })
            .OrderByDescending(t => t.Calls).ThenBy(t => t.Tool, StringComparer.Ordinal)
            .ToList();

        return new ReviewUsage
        {
            From = from,
            Until = until,
            Turns = turns.Count,
            People = turns.Select(e => PersonOf(e.Turn!.ConversationId)).Distinct(StringComparer.Ordinal).Count(),
            Conversations = turns.Select(e => e.Turn!.ConversationId).Distinct(StringComparer.Ordinal).Count(),
            Outcomes = new ReviewOutcomes
            {
                Ok = turns.Count(e => e.Turn!.Outcome == TurnOutcome.Ok),
                Error = turns.Count(e => e.Turn!.Outcome == TurnOutcome.Error),
                CapHit = turns.Count(e => e.Turn!.Outcome == TurnOutcome.CapHit),
                Cancelled = turns.Count(e => e.Turn!.Outcome == TurnOutcome.Cancelled),
                Empty = turns.Count(e => e.Turn!.Outcome == TurnOutcome.Empty),
            },
            MedianTurnMs = durations.Count > 0 ? Percentile(durations, 50) : null,
            P95TurnMs = durations.Count > 0 ? Percentile(durations, 95) : null,
            Tokens = new ReviewTokens
            {
                TurnsWithUsage = withUsage.Count,
                PromptTokens = withUsage.Sum(u => (long)u.PromptTokens),
                ResponseTokens = withUsage.Sum(u => (long)u.ResponseTokens),
                CachedTokens = cachedTokens,
                PromptTokensWithCache = cachePrompt,
                PrefixReuse = cachePrompt > 0 ? (double)cachedTokens / cachePrompt : null,
            },
            Feedback = new ReviewFeedback
            {
                Rated = rated.Count,
                Up = up,
                Down = rated.Count - up,
                Satisfaction = rated.Count > 0 ? (double)up / rated.Count : null,
            },
            Tools = calls,
            Daily =
            [
                .. turns.GroupBy(e => e.Turn!.CompletedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new ReviewDay { Date = g.Key, Turns = g.Count() }),
            ],
            FeedbackNotes =
            [
                .. rated
                    .Where(e => e.Feedback!.Rating == TurnFeedbackRating.Down && !string.IsNullOrWhiteSpace(e.Feedback.Note))
                    .OrderByDescending(e => e.Feedback!.At)
                    .Take(MaxNotes)
                    .Select(e => new ReviewFeedbackNote
                    {
                        Person = PersonOf(e.Turn!.ConversationId),
                        ConversationId = IdOf(e.Turn.ConversationId),
                        RecordId = e.Id,
                        Note = e.Feedback!.Note!,
                        Prompt = e.Turn.UserPrompt,
                        At = e.Feedback.At,
                    }),
            ],
        };
    }

    // The nearest-rank percentile of a sorted list.
    private static long Percentile(List<long> sorted, int percentile) =>
        sorted[Math.Clamp((int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static bool TryDate(Microsoft.Extensions.Primitives.StringValues values, out DateTimeOffset? value)
    {
        value = null;
        var text = values.ToString();
        if (text.Length == 0)
            return true;
        if (!DateTimeOffset.TryParse(
                text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    private static bool TryCount(Microsoft.Extensions.Primitives.StringValues values, int fallback, int min, int max, out int value)
    {
        value = fallback;
        var text = values.ToString();
        return text.Length == 0 || (int.TryParse(text, CultureInfo.InvariantCulture, out value) && value >= min && value <= max);
    }
}
