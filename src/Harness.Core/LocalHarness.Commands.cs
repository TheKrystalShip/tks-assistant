using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Models;

using CommandOption = TheKrystalShip.Agent.Contracts.CommandOption;

namespace TheKrystalShip.Harness;

/// <summary>
/// The commands every assistant answers to: <c>help</c>, <c>new</c>, <c>compact</c>, <c>memory</c> and
/// <c>think</c>. A plugin lists them beside its own; the commands that are the plugin's own are the plugin's to run.
/// </summary>
/// <remarks>
/// The harness decides nothing about who may run a command: the caller has verified the person and
/// offers the commands it lets them type. An unknown name is refused rather than put to the model as a question.
/// </remarks>
public sealed partial class LocalHarness
{
    // The action the baseline catalog wants names who may run a command; the harness has no such
    // authority, so every command carries the same placeholder that nothing reads.
    private static readonly ChatCommandCatalog CommandCatalog = new(
        BaselineCommands.All("chat").Where(c => c.Name != BaselineCommands.Tools));

    /// <summary>The commands the harness answers to.</summary>
    public static IReadOnlyList<CommandInfo> Commands { get; } = [.. CommandCatalog.All.Select(InfoOf)];

    /// <summary>Runs one of <see cref="Commands"/> as the person the request names.</summary>
    public async Task<Answer<CommandResult>> RunCommandAsync(
        string plugin, string name, CommandRequest request, CancellationToken cancellationToken)
    {
        static Answer<CommandResult> Bad(string message) => Answer<CommandResult>.Refused(HarnessErrors.BadRequest, message);

        if (CommandCatalog.Find(name) is not { } command)
            return Answer<CommandResult>.Refused(HarnessErrors.NotFound, $"There is no /{name} command.");
        if (string.IsNullOrWhiteSpace(request.Subject))
            return Bad("The body needs the person's subject.");

        var requested = (bool?)null;
        if (command.Options.Count > 0 && !ChatCommandCatalog.TryReadState(request.Argument, out requested))
            return Bad($"/{command.Name} takes {ChatCommandCatalog.On} or {ChatCommandCatalog.Off}, or nothing at all to toggle it.");

        var subject = request.Subject;
        var conversationId = request.ConversationId?.Trim();

        switch (command.Name)
        {
            case BaselineCommands.Help:
                return Answer<CommandResult>.Of(new CommandResult { Command = command.Name, Message = "Here is what you can type here.", Commands = Commands });

            case BaselineCommands.Memory:
            {
                var (today, mayHold) = (DateOnly.FromDateTime(DateTime.UtcNow), PastMayHold(plugin, subject));
                var standing = (await _memories.ListAsync(subject, plugin, cancellationToken))
                    .Select(m => MemoryEntryOf(subject, m, today, mayHold)).ToList();
                var known = (await ReadPersonAsync(plugin, subject, cancellationToken)).Value!;
                return Answer<CommandResult>.Of(new CommandResult
                {
                    Command = command.Name,
                    Message = KnownMessage(known, standing),
                    Memories = standing,
                    Profile = known,
                });
            }

            case BaselineCommands.New:
            {
                // The id offered is taken up only while it holds nothing: a surface that minted one and asks
                // for it to be brought into being. Typed into a conversation already spoken in, "start a
                // fresh conversation" has to mean a different one, and the answer names it.
                var offered = !string.IsNullOrEmpty(conversationId)
                    && (await _conversations.GetHistoryAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken)).Count == 0;
                var id = offered ? conversationId! : Guid.NewGuid().ToString("N");

                var key = ConversationKeys.Of(subject, id);
                if (await _conversations.CreateConversationAsync(plugin, key, cancellationToken))
                    _events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = id });

                var row = (await _conversations.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: cancellationToken))
                    .FirstOrDefault(r => r.ConversationId == key);
                return Answer<CommandResult>.Of(new CommandResult
                {
                    Command = command.Name,
                    Message = "Started a fresh conversation.",
                    ConversationId = id,
                    Conversation = row is null ? null : ConversationShapes.InfoOf(row, subject, _thinkDefault),
                });
            }

            case BaselineCommands.Compact:
            {
                if (string.IsNullOrEmpty(conversationId))
                    return Bad("/compact needs the id of the conversation.");
                if ((string.IsNullOrWhiteSpace(request.ProfileHash) ? _registry.Current(plugin) : _registry.Find(plugin, request.ProfileHash))
                    is not { } profile)
                    return Answer<CommandResult>.Refused(HarnessErrors.ProfileUnknown);

                var result = await _compactor.CompactAsync(
                    plugin, ConversationKeys.Of(subject, conversationId), profile.Family, cancellationToken);
                if (result.IsFailure)
                    return Answer<CommandResult>.Refused(HarnessErrors.BackendUnavailable, result.Error);

                var outcome = result.Value!;
                if (outcome.Compacted)
                    _events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = conversationId, Change = ConversationChanges.Compacted });
                var folded = outcome.MessagesCompacted;
                return Answer<CommandResult>.Of(new CommandResult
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
                var standing = (await _conversations.GetPreferencesAsync(plugin, key, cancellationToken)).Think ?? _thinkDefault;
                var next = requested ?? !standing;
                await _conversations.SetPreferencesAsync(plugin, key, new ConversationPreferences(next), cancellationToken);
                _events.Publish(plugin, subject, new ConversationSwitchesEvent
                {
                    ConversationId = conversationId,
                    Think = next,
                    Mode = (await _turns.ModeAsync(plugin, subject, conversationId, cancellationToken))?.Id,
                });
                return Answer<CommandResult>.Of(new CommandResult
                {
                    Command = command.Name,
                    Message = next
                        ? "Thinking on: I'll reason it through before answering."
                        : "Thinking off: I'll answer directly.",
                    State = next,
                });
            }

            default:
                return Answer<CommandResult>.Refused(HarnessErrors.NotFound, $"There is no /{name} command.");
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

    // What is known of the person as lines a surface shows as they are: what they set, and what was saved.
    private static string KnownMessage(PersonProfile known, IReadOnlyList<MemoryEntry> notes)
    {
        if (known.Facts.Count == 0 && notes.Count == 0)
            return "I don't know anything about you yet.";

        var types = known.Fields.ToDictionary(f => f.Key, f => f, StringComparer.Ordinal);
        var lines = new List<string> { "Here is what I know about you." };
        lines.AddRange(known.Facts.Select(f => $"- {(types.TryGetValue(f.Key, out var field) ? field.Label : f.Key)}: {Person.PersonValues.Render(
            new Llm.Models.PersonFactRecord(f.Key, f.Value, f.Entries?.Select(e => new Llm.Models.PersonEntryRecord(e.Name, e.Relation, e.Kind, e.Address, e.Birthday)).ToList(),
                f.WrittenAt, null, f.Plugin), types.GetValueOrDefault(f.Key)?.Type)}"));
        if (notes.Count > 0)
        {
            lines.Add($"Saved from conversations ({notes.Count}):");
            lines.AddRange(notes.Select(n => $"- {n.Summary}"));
        }

        return string.Join('\n', lines);
    }
}
