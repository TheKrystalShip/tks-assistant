using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// The commands every assistant answers to: <c>help</c>, <c>new</c>, <c>compact</c>, <c>memory</c>,
/// <c>profile</c> and <c>think</c>. A plugin lists them beside its own and relays a typed command here; the commands that
/// are the plugin's own are the plugin's to run.
/// </summary>
/// <remarks>
/// The harness decides nothing about who may run a command: the plugin has verified the person and
/// offers the commands it lets them type. An unknown name is <c>404</c> rather than a question put to the
/// model.
/// </remarks>
internal static class CommandEndpoints
{
    // The action the baseline catalog wants names who may run a command; the harness has no such
    // authority, so every command carries the same placeholder that nothing reads.
    private static readonly ChatCommandCatalog Catalog = new(
        BaselineCommands.All("chat").Where(c => c.Name != BaselineCommands.Tools));

    private static readonly IReadOnlyList<CommandInfo> Infos = [.. Catalog.All.Select(InfoOf)];

    public static void MapCommands(this IEndpointRouteBuilder routes)
    {
        const string Tag = "commands";

        routes.MapGet(HarnessRoutes.Commands, () =>
                Results.Json(new CommandList { Commands = Infos }, AgentContractsJsonContext.Default.CommandList))
            .WithName("listCommands").PersonReachable().WithTags(Tag)
            .Produces<CommandList>();

        routes.MapPost("/commands/{name}", RunAsync)
            .WithName("runCommand").WithTags(Tag)
            .Accepts<CommandRequest>("application/json")
            .Produces<CommandResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> RunAsync(
        string name,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] IConversationCompactor compactor,
        [FromServices] IMemoryStore memories,
        [FromServices] LocalHarness harness,
        [FromServices] ProfileRegistry registry,
        [FromServices] PersonEvents events,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Catalog.Find(name) is not { } command)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, $"There is no /{name} command.");

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.CommandRequest);
        if (request is null || string.IsNullOrWhiteSpace(request.Subject))
            return Bad("The body needs the person's subject.");

        var requested = (bool?)null;
        if (command.Options.Count > 0 && !ChatCommandCatalog.TryReadState(request.Argument, out requested))
            return Bad($"/{command.Name} takes {ChatCommandCatalog.On} or {ChatCommandCatalog.Off}, or nothing at all to toggle it.");

        var plugin = PluginAuthentication.PluginOf(http);
        var subject = request.Subject;
        var conversationId = request.ConversationId?.Trim();

        switch (command.Name)
        {
            case BaselineCommands.Help:
                return Ok(new CommandResult { Command = command.Name, Message = "Here is what you can type here.", Commands = Infos });

            case BaselineCommands.Memory:
            {
                var standing = (await memories.ListAsync(subject, http.RequestAborted)).Select(MemoryEndpoints.EntryOf).ToList();
                return Ok(new CommandResult
                {
                    Command = command.Name,
                    Message = standing.Count == 0 ? "I haven't written anything down yet." : $"Here is what I remember ({standing.Count}).",
                    Memories = standing,
                });
            }

            case BaselineCommands.Profile:
            {
                var known = (await harness.ReadPersonAsync(plugin, subject, http.RequestAborted)).Value!;
                return Ok(new CommandResult
                {
                    Command = command.Name,
                    Message = ProfileMessage(known),
                    Profile = known,
                });
            }

            case BaselineCommands.New:
            {
                // The id offered is taken up only while it holds nothing: a surface that minted one and asks
                // for it to be brought into being. Typed into a conversation already spoken in, "start a
                // fresh conversation" has to mean a different one, and the answer names it.
                var offered = !string.IsNullOrEmpty(conversationId)
                    && (await store.GetHistoryAsync(plugin, ConversationKeys.Of(subject, conversationId), http.RequestAborted)).Count == 0;
                var id = offered ? conversationId! : Guid.NewGuid().ToString("N");

                var key = ConversationKeys.Of(subject, id);
                if (await store.CreateConversationAsync(plugin, key, http.RequestAborted))
                    events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = id });
                var row = (await store.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: http.RequestAborted))
                    .FirstOrDefault(r => r.ConversationId == key);
                return Ok(new CommandResult
                {
                    Command = command.Name,
                    Message = "Started a fresh conversation.",
                    ConversationId = id,
                    Conversation = row is null ? null : ConversationShapes.InfoOf(row, subject, backend.Value.Think),
                });
            }

            case BaselineCommands.Compact:
            {
                if (string.IsNullOrEmpty(conversationId))
                    return Bad("/compact needs the id of the conversation.");
                if (string.IsNullOrWhiteSpace(request.ProfileHash))
                    return Bad("/compact needs the profile hash the conversation runs under.");
                if (registry.Find(plugin, request.ProfileHash) is not { } profile)
                    return HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.ProfileUnknown);

                var result = await compactor.CompactAsync(
                    plugin, ConversationKeys.Of(subject, conversationId), profile.Family, http.RequestAborted);
                if (result.IsFailure)
                    return HarnessEndpoints.Refusal(
                        StatusCodes.Status503ServiceUnavailable, HarnessErrors.BackendUnavailable, result.Error);

                var outcome = result.Value!;
                if (outcome.Compacted)
                    events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = conversationId, Change = ConversationChanges.Compacted });
                var folded = outcome.MessagesCompacted;
                return Ok(new CommandResult
                {
                    Command = command.Name,
                    Message = outcome.Compacted
                        ? $"Compacted {folded} message{(folded == 1 ? "" : "s")} into a summary."
                        : "Nothing to compact yet.",
                    Compaction = ConversationShapes.ResultOf(outcome),
                });
            }

            case BaselineCommands.Think:
            {
                if (string.IsNullOrEmpty(conversationId))
                    return Bad("/think needs the id of the conversation.");

                var key = ConversationKeys.Of(subject, conversationId);
                var standing = (await store.GetPreferencesAsync(plugin, key, http.RequestAborted)).Think ?? backend.Value.Think;
                var next = requested ?? !standing;
                await store.SetPreferencesAsync(plugin, key, new ConversationPreferences(next), http.RequestAborted);
                events.Publish(plugin, subject, new ConversationSwitchesEvent { ConversationId = conversationId, Think = next });
                return Ok(new CommandResult
                {
                    Command = command.Name,
                    Message = next
                        ? "Thinking on: I'll reason it through before answering."
                        : "Thinking off: I'll answer directly.",
                    State = next,
                });
            }

            default:
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status404NotFound, HarnessErrors.NotFound, $"There is no /{name} command.");
        }
    }

    private static CommandInfo InfoOf(ChatCommand command) => new()
    {
        Name = command.Name,
        Description = command.Description,
        Mutates = command.Mutates,
        Options =
        [
            .. command.Options.Select(o => new CommandOption
            {
                Name = o.Name,
                Description = o.Description,
                Type = o.Type,
                Required = o.Required,
                Autocomplete = o.Autocomplete,
                Values = o.Values,
            }),
        ],
    };

    private static IResult Ok(CommandResult result) => Results.Json(result, AgentContractsJsonContext.Default.CommandResult);

    private static IResult Bad(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, message);

    // The profile as lines a surface shows as they are, for a surface that renders no profile of its own.
    private static string ProfileMessage(PersonProfile known)
    {
        if (known.Facts.Count == 0 && known.Situations.Count == 0)
            return "I don't know anything about you yet.";

        var labels = known.Fields.ToDictionary(f => f.Key, f => f.Label, StringComparer.Ordinal);
        var lines = new List<string> { "Here is what I know about you." };
        lines.AddRange(known.Facts.Select(f => $"- {labels.GetValueOrDefault(f.Key, f.Key)}: {Person.PersonValues.Render(
            new Llm.Models.PersonFactRecord(f.Key, f.Value, f.Entries?.Select(e => new Llm.Models.PersonEntryRecord(e.Name, e.Relation, e.Kind, e.Address, e.Birthday)).ToList(),
                f.WrittenAt, null, f.Plugin), known.Fields.FirstOrDefault(d => d.Key == f.Key)?.Type)}"));
        if (known.Situations.Count > 0)
        {
            lines.Add("For now:");
            lines.AddRange(known.Situations.Select(s => $"- {s.Text}" + (s.Ends is { } ends ? $" (until {ends})" : "")));
        }

        return string.Join('\n', lines);
    }
}
