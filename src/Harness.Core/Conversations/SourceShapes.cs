using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// What started an input or a turn, between its wire shape and the two places it is stored: the inbox's rows and the
/// conversation's records. Both may hold a single report in the source's own fields, which is read as a list of one.
/// </summary>
internal static partial class SourceShapes
{
    /// <summary>The source of an input that holds one report.</summary>
    public static InputSource Of(string kind, SourceReport report, bool attended) =>
        new() { Kind = kind, Title = report.Title, Attended = attended, Reports = [report] };

    /// <summary>The source as a turn's record keeps it.</summary>
    public static TurnSource Stored(InputSource source) => new(
        source.Kind, source.Id, source.Title, Text: source.Text,
        Reports: source.Reports is { } reports
            ? [.. reports.Select(r => new TurnReport(r.Id, r.Title, r.State, r.Limit, r.Text, r.Reason, r.Told, r.Steps))]
            : null,
        Times: source.Times, Unread: source.Unread);

    /// <summary>The source a turn's record keeps; <paramref name="message"/> is the text the model read.</summary>
    public static InputSource Of(TurnSource stored, string message) => Read(
        new InputSource
        {
            Kind = stored.Kind,
            Id = stored.Id,
            Title = stored.Title,
            Text = stored.Text,
            Times = stored.Times,
            Unread = stored.Unread,
            Reports = stored.Reports is { } reports
                ? [.. reports.Select(r => new SourceReport
                {
                    Id = r.Id, Title = r.Title, State = r.State, Limit = r.Limit, Text = r.Text, Reason = r.Reason, Told = r.Told, Steps = r.Steps,
                })]
                : null,
        },
        stored.Told, message);

    /// <summary>The source an inbox row keeps; <paramref name="message"/> is the text the model reads of it.</summary>
    public static InputSource Of(string json, string message)
    {
        var source = JsonSerializer.Deserialize(json, AgentContractsJsonContext.Default.InputSource)!;
        return source.Reports is null && source.Kind == InputSources.SubagentReport
            ? Read(source, JsonSerializer.Deserialize(json, SourceJson.Default.ToldField)!.Told, message)
            : Read(source, null, message);
    }

    private static InputSource Read(InputSource source, IReadOnlyList<string>? told, string message)
    {
        if (source.Reports is not null || source.Kind is not (InputSources.SubagentReport or InputSources.Shell))
            return source;

        // How the run ended stands in the block the model reads, and nowhere else in such a source.
        var state = source.Kind == InputSources.SubagentReport && ReportState().Match(message) is { Success: true } named
            ? named.Groups[1].Value switch
            {
                "completed" => SubagentStates.Reported,
                "cancelled" => SubagentStates.Stopped,
                "error" => SubagentStates.Failed,
                _ => null,
            }
            : null;
        var failed = state == SubagentStates.Failed;
        // What such a source says of a stopped run is the model's word for it, and nothing the sub-agent wrote.
        var wrote = !failed && state != SubagentStates.Stopped;
        return source with
        {
            Id = "",
            Text = null,
            Reports =
            [
                new SourceReport
                {
                    Id = source.Id, Title = source.Title, State = state, Told = told,
                    Text = wrote && source.Text is { } text ? ShellTool.ForPerson(source.Id, text) : null, Reason = failed ? source.Text : null,
                },
            ],
        };
    }

    [GeneratedRegex("^<background-result kind=\"subagent\" sessionID=\"[^\"]*\" state=\"([^\"]*)\"")]
    private static partial Regex ReportState();
}

/// <summary>What the person wrote to a sub-agent, on a source that holds its one report in its own fields.</summary>
internal sealed record ToldField
{
    public IReadOnlyList<string>? Told { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ToldField))]
internal sealed partial class SourceJson : JsonSerializerContext;
