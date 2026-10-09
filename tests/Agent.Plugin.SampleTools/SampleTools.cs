using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;



namespace TheKrystalShip.Agent.Plugin.SampleTools;

public sealed record SamplePrincipal;

public sealed record SampleCard(int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SampleCard))]
public sealed partial class SampleJson : JsonSerializerContext;

public enum SortOrder
{
    Popular,
    Rating,
    NewestFirst,
}

/// <summary>A tool that takes one argument of every kind the generator reads, and answers with what it read.</summary>
[AssistantTool("search_things", ToolClass.Search, ToolLoading.OnDemand, ResultLimit = 8000, TimeoutSeconds = 30, Order = 10)]
[Description("""
    Finds things by name.
    - Use when the person names one, even partly.
    - Not for "things like X".
    """)]
public sealed partial class SearchThings : AssistantTool<SearchThings.Args, SamplePrincipal>
{
    public sealed record Args(
        [property: Description("The name.")] string Query,
        [property: Description("How to order.")] SortOrder? Sort = null,
        [property: Range(1, 20)] int Limit = 10,
        double? MinRating = null,
        bool GoodOnly = true,
        IReadOnlyList<string>? Genres = null,
        int[]? Years = null,
        [property: Verbatim] string? Raw = null);

    protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<SamplePrincipal> call) =>
        ValueTask.FromResult(ToolResult.Ok(
            $"query={args.Query};sort={args.Sort?.ToString() ?? "-"};limit={args.Limit};min={args.MinRating?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"};"
            + $"good={args.GoodOnly};genres={(args.Genres is null ? "-" : string.Join("|", args.Genres))};"
            + $"years={(args.Years is null ? "-" : string.Join("|", args.Years))};raw={(args.Raw is null ? "-" : "[" + args.Raw + "]")}"));
}

/// <summary>A tool whose arguments are a class with settable members, one of them required.</summary>
[AssistantTool("tag_thing", ToolClass.Write, Parallel = false, Replay = false)]
[Description("Tags a thing.")]
public sealed partial class TagThing : AssistantTool<TagThing.Args, SamplePrincipal>
{
    public sealed class Args
    {
        [Description("The tag.")]
        public required string Tag { get; init; }

        [JsonPropertyName("note_to_self")]
        public string? Note { get; init; }

        public long Weight { get; init; }
    }

    protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<SamplePrincipal> call) =>
        ValueTask.FromResult(ToolResult.Ok($"tag={args.Tag};note={args.Note ?? "-"};weight={args.Weight}"));
}

/// <summary>A tool nested in a type, to show the generator wraps the containing declarations.</summary>
public static partial class Wrapper
{
    [AssistantTool("inner_thing", ToolClass.Read)]
    [Description("Reads an inner thing.")]
    public sealed partial class InnerThing : AssistantTool<NoArguments, SamplePrincipal>
    {
        protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<SamplePrincipal> call) =>
            ValueTask.FromResult(ToolResult.Ok("inner"));
    }
}

/// <summary>Tools that answer in each way a tool can.</summary>
[AssistantTool("fail_in_ways", ToolClass.Read)]
[Description("Fails as asked.")]
public sealed partial class FailInWays(ILogger<FailInWays> logger) : AssistantTool<FailInWays.Args, SamplePrincipal>
{
    public enum Way
    {
        Refuse,
        Throw,
        Card,
        Progress,
        Facts,
    }

    public sealed record Args(Way How);

    protected override async ValueTask<ToolResult> RunAsync(Args args, ToolCall<SamplePrincipal> call)
    {
        logger.LogDebug("asked to {How}", args.How);
        switch (args.How)
        {
            case Way.Refuse:
                throw new ToolRefusal("That note does not exist.");
            case Way.Throw:
                throw new InvalidOperationException("secret detail");
            case Way.Card:
                return ToolResult.Ok("card", new SampleCard(3));
            case Way.Progress:
                await call.ReportProgressAsync("halfway");
                return ToolResult.Ok("done");
            default:
                return ToolResult.Ok(new Facts().Line("CPU", (double?)null, "%").Line("Players", 4L).Line("Running", (bool?)null).Line("Ports", (IEnumerable<string>?)null));
        }
    }
}

/// <summary>A tool with a bound on one side only and an object of text values.</summary>
[AssistantTool("bound_thing", ToolClass.Read)]
[Description("Reads from an offset.")]
public sealed partial class BoundThing : AssistantTool<BoundThing.Args, SamplePrincipal>
{
    public sealed record Args(
        [property: Range(1, int.MaxValue)] int? Offset = null,
        [property: Range(0, int.MaxValue)] int? Run = null,
        [property: Range(int.MinValue, 10)] int? Below = null,
        [property: Range(0.5, double.MaxValue)] double? Rate = null,
        [property: Description("Where each value was found.")] IReadOnlyDictionary<string, string>? Sources = null);

    protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<SamplePrincipal> call) =>
        ValueTask.FromResult(ToolResult.Ok(
            $"offset={args.Offset?.ToString() ?? "-"};run={args.Run?.ToString() ?? "-"};below={args.Below?.ToString() ?? "-"};"
            + $"rate={args.Rate?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"};"
            + $"sources={(args.Sources is null ? "-" : string.Join("|", args.Sources.OrderBy(s => s.Key).Select(s => $"{s.Key}={s.Value}")))}"));
}
