# tks-assistant

The organization's assistant base: what an assistant that listens, thinks and answers is built from,
belonging to no product in particular. A product's assistant is its system prompt, its tools and who
its callers are, hosted on these packages. Several packages, one repository.

Each is consumed as a versioned `PackageReference` from the org feed
(`https://nuget.pkg.github.com/TheKrystalShip/index.json`, keyed `github`). Nothing here references a
sibling checkout, and nothing here knows what it is being used to talk about.

## Packages

| Package | What it is |
|---|---|
| `TheKrystalShip.Llm` | The tool-calling agent loop over a local language model, and the conversation it keeps. |
| `TheKrystalShip.Agent` | What an assistant needs around the loop: its text on disk, the checks a reply is held to, compaction, handles for actions waiting on a person, memory tools and the command catalog. |
| `TheKrystalShip.Agent.Service` | What every assistant offers a person around the conversation, over HTTP: memory, commands and confirmation notifications. |
| `TheKrystalShip.Discord.Voice` | Listening and speaking in a Discord voice channel. |

**`docs/wire-contract.md` is the contract every TheKrystalShip assistant serves** — the turn stream,
the confirm channel, commands, memory, notifications and the event stream. A product's own additions
are documented by that product.

## `TheKrystalShip.Llm`

A turn is the model and a set of tools taking turns until the model answers in words. The library
owns that loop and nothing about what the tools do:

- **The loop.** Call the model, gate each tool call it asks for, dispatch the ones allowed, feed the
  results back, repeat. `LlmAgentOptions.MaxIterations` stops a runaway loop rather than rationing
  work, and tool output is truncated before the model reads it.
- **Two backends behind `ILlmClient`.** `Llm:Provider` picks llama.cpp's `llama-server` or Ollama,
  and nothing above the interface can tell which. `Llm:Think` is sent on every request in both
  states, because a template left to its default reasons, and reasoning on a tool call costs three
  times the latency.
- **The conversation, kept.** `SqliteConversationStore` appends every finished turn — prompt, tool
  trajectory, reply, usage, outcome — and is both what the model replays and the record. A replayed
  turn keeps its shape (the prompt, the calls, the reply) and never a past call's output, which
  belongs to the moment it was read. `ConversationCompactor` folds the front of a long
  conversation into a summary without deleting it.
- **Several people in one conversation.** `AgentTurn.Speaker` names who asked; the model reads the
  label and the record keeps the words as they were said.

### What the host supplies, per turn

Everything in `AgentTurn` is policy, and all of it is the host's:

| Field | What it is for |
|---|---|
| `SystemPrompt` | The standing instructions. Rendered ahead of the tool catalog, so it should change only when the instructions do. |
| `Tools` | The tools offered this turn. The set is the whitelist. |
| `Context` | What is true right now, sent after the replayed history and before the prompt, and never recorded. |
| `Gate` | Evaluated before each call is dispatched: allow it, or hand the model a refusal instead. |
| `ReviewReply` | Evaluated on the finished reply: accept it, append to it, or re-prompt once. |

**Where live state goes decides what a turn costs.** A backend reuses the computed prefix of a
request up to the first token that differs from the last one. The system prompt comes before the
catalog in the rendered request, so a room's position or an instance list written into it makes
every turn prefill the catalog and the whole conversation again. `Context` is placed where the only
thing after it is the prompt.

A host also registers the `IToolDispatcher` that executes calls. It never throws: a failure is a
result string the model can read and recover from.

```csharp
services.AddLocalLlm(configuration);                       // client, store, loop, compactor
services.AddSingleton<IToolDispatcher, MyToolDispatcher>();
```

## `TheKrystalShip.Agent`

The pieces every assistant built on the loop ends up writing, and writing slightly wrong the second
time. It depends on `TheKrystalShip.Llm` and on nothing a product owns: no dispatcher, no notion of
who may do what, no surface. Those stay with the host, which is where the loop already puts them.

| Namespace | What it holds |
|---|---|
| `Prompts` | `PromptDirectory`: prompt text read from disk on every call, blank counted as absent, with an optional variant subdirectory that answers first. `PromptLabel` quotes free text for the model. |
| `Tools` | `ToolCatalogFile`: `tools.json` read and validated once, and `RequireAgreement`, which refuses a catalog whose tools and the host's implementation disagree in either direction. |
| `Replies` | The checks a reply is held to before a turn ends on it, and `ReplyGuard`, which composes them into `AgentTurn.ReviewReply`. |
| `Conversation` | `ContextCompaction`: fold a conversation once the backend reports its window nearly full. |
| `Confirmations` | `ConfirmationHandle`, the 32-character capability an action waiting on a person is redeemed by, `HeldActions<T>`, which holds such actions in memory, single-use and expiring, and `ConfirmationStager`, who one was staged by. |
| `Memory` | `MemoryTools`: `remember`, `forget` and `recall` over the loop's memory store, for a host to compose into its dispatcher, and `MemoryOwner`, the ambient owner a turn's memory belongs to. |
| `Commands` | `ChatCommandCatalog`: the commands a deployment answers to, filtered to what a caller holds, and `BaselineCommands`, the ones every assistant offers. |
| `Storage` | `StateDatabase`: the one SQLite file an assistant's stores share, beside its conversations. |

### Memory is offered, never imposed

`MemoryTools` implements the three capabilities `memory.write`, `memory.forget` and `memory.read`.
None of them takes an owner: the host opens `MemoryOwner.BeginTurn` with the owner of the
conversation the turn runs in, in the flow the dispatcher runs on, and every call outside such a scope
refuses. Whether a model is handed them at all is its `tools.json`'s to say, and what they are called
there is passed to each call, so a refusal pointing at another of them names it the way the model
knows it.

### The text lives on disk, the decisions live in code

`tools.json` carries everything the model reads about a tool — its description, each parameter's
prose, type, whether it is required, its allowed values — so routing is tuned by editing a file.
Which tools a caller is offered, and whether a call runs at once or waits for a person, are declared
by the host in code: a text file able to move a proposal among the tools that act immediately would
be an escalation nobody reviewed. An entry may name a `capability`, for a host that binds its handlers
to a stable id rather than to the name the model is shown.

### Holding a reply to what its turn did

A model narrates its own turn, and the narration can be wrong in ways nothing downstream can see.

- **`FabricatedFigureClaim`** — a run of four or more digits in the reply that appears nowhere in
  what the turn was given. `MeasuredValues` is that record: open it when the turn starts, seeded with
  the request, the instructions and the context, and note every tool's answer into it from the
  dispatcher.
- **`UnbackedActionClaim`** — a first-person claim of having acted, on a turn that acted on nothing.
  The shapes a claim takes are the library's; the verbs are the host's (`ActionClaimWords`), because a
  game server is stopped and a film is paused, and one list covering both would flag honest replies
  in each.
- **`PendingConfirmationNote`** — the opposite error: an action is waiting on a person and the reply
  never says so.

`ReplyGuard.Review` gives each check one second attempt and then a correction appended to the reply,
asking them in order so a check about whether the work was done precedes one about how it was
described.

```csharp
using var given = MeasuredValues.BeginTurn(prompt, systemPrompt, context);
var turn = new AgentTurn
{
    // ...
    ReviewReply = ReplyGuard.Review(
    [
        ReplyChecks.FabricatedFigures(),
        ReplyChecks.UnbackedAction(myClaimWords, prompt, () => dispatcher.Acted),
    ]),
};
```

## `TheKrystalShip.Agent.Service`

What a person does *around* the conversation is the same on every assistant, so it is one package:
the routes, their bodies and their refusal sentences are the contract's (`docs/wire-contract.md`
§4–§6), and an assistant differs only in its prompt and its tools.

**It never decides who a caller is or what they may do.** Every route asks the host's
`IAssistantCallers`: who this request's caller is, which conversation it addresses (and so whose
memory that is — a shared conversation owns its own), which actions they hold, and who somebody is
again from what was recorded when they staged an action, for the notification button that arrives
with no session. One host answers from a cluster session and a replica of its authority, another from
an access token's actions; this package works the same over either.

```csharp
services.AddLocalLlm(configuration);
services.AddSingleton<IAssistantCallers, MyCallers>();
services.AddSingleton<IAssistantToolOffer, MyToolOffer>();               // what /tools lists
services.AddSingleton<IAssistantConversationEvents, MyEvents>();         // optional
services.AddAssistantCommands(
    new ChatCommandCatalog([.. BaselineCommands.All("my:chat"), myOwnCommand]),
    commands => commands.AddBaseline(clearSharedAction: "my:clear-shared")
                        .Handle(myOwnCommand.Name, MyOwnCommandAsync));
services.AddAssistantPush<MyHeldAction>();
services.AddSingleton<IConfirmationPushHost<MyHeldAction>, MyPushHost>();

app.MapAssistantMemory();                    // on whatever group the host authenticates
app.MapAssistantCommands();
app.MapAssistantPush<MyHeldAction>(open: app); // the button route is anonymous
```

- **Commands.** The catalog is the deployment's: the baseline commands' words are the library's and
  the action they need is the host's, and a host adds its own and may leave any baseline one out. The
  route checks the caller holds the command's action, reads a switch's `on`/`off`, resolves the
  conversation, and runs the body; a listed command with no body is a `501`.
- **Memory.** Read, written by hand and deleted under the owner the seam resolves, with the same
  sanitising and the same refusals as the tools. A conversation the seam gives an empty owner keeps
  no memory: `/memory` says so and the routes refuse.
- **Notifications.** The device store and the per-device button handles live on the shared state
  file; the VAPID pair is generated once and never again. `IConfirmationPushHost<T>` is everything
  about the held action: where they wait, how one reads on a lock screen, whether the person may still
  run it, and running it. The worker announces an action once its owner has been away from every
  surface for `PresenceGraceSeconds`; the button route re-resolves the stager through the seam and asks
  the host at the tap and again when the action runs, detached from the request, with the verdict
  pushed back to the device that approved it. A host whose actions need a credential the button does
  not carry sets `AssistantPushOptions.ConfirmUnavailable`: Confirm answers that sentence and leaves
  the action waiting, and Cancel still works.

## `TheKrystalShip.Discord.Voice`

Everything between a voice connection and a finished request, and between an answer and the sound of
it:

- **Scanning for the trigger while people keep talking.** Discord delivers one audio stream per
  speaker, and in a channel of open microphones nobody pauses before addressing the bot. So each
  speaker's last `ScanWindowMs` is read for the trigger every `ScanStrideMs` of new speech, one read
  at a time per channel, fairly, and never waiting for the recogniser. Finding it plays the listening
  tone, stops the bot mid-answer, and starts capturing the command from the word before the trigger.
- **Command capture.** A command ends when its speaker's audio has been quiet for `CommandQuietMs`,
  at `MaxCommandSeconds`, or as soon as a host's `IVoiceCommandCompleteness` calls the request whole
  and a second reading agrees — so "pause" is acted on while the room keeps talking.
- **Wake words, matched against a transcript.** A list rather than one phrase, because whichever way
  the recogniser renders it is what has to match, and a new rendering is a configuration change with
  no model to retrain.
- **An attention window**, so answering a question the bot just asked does not require addressing it
  again. It covers one speaker and one command spends it.
- **48 kHz stereo to 16 kHz mono decimation**, which is what a recogniser wants and a quarter of the
  bytes.
- **A fifty-frame pad on short output.** Discord.Net buffers, and a sound shorter than the output
  buffer otherwise wedges the stream until something else is written to it.
- **Recitals** — one answer spoken piece by piece as it is written, so the first words play while the
  third sentence is still being generated. Cutting the bot off drops the whole answer rather than the
  sentence in the air.
- **A three-valued spoken yes/no reader** — yes, no, or unclear — with no model in it. Something that
  moves a room on somebody's word is worth being able to read, test, and get the same answer from
  every time.

### What it does not do

It does not recognise speech, synthesise it, or decide what any of it means. Those are three seams it
takes as interfaces: `ISpeechToText`, `ISpeechEngine` and `IVoiceCommandHandler`. A host supplies them
and keeps its own vocabulary — which is what lets one product's orchestrator be a language model and
another's be a lookup table.

Configuration is `DiscordVoiceOptions`: plain properties, no attributes. A host that renders settings
for an operator declares that on its own settings class and maps it onto this one, so the description
lives with the product and this library carries no opinion about anybody's configuration page.

### Discord.Net's types, from inside the org's namespaces

The package's namespace is `TheKrystalShip.Discord.Voice`, so it puts `TheKrystalShip.Discord` at the
org's root. C# resolves a qualified name by walking up the enclosing namespaces, so inside any
`TheKrystalShip.*` namespace a bare `Discord.ButtonStyle` finds `TheKrystalShip.Discord` first and
fails to compile. Write Discord.Net's types as `global::Discord.ButtonStyle`, or import the namespace
and use the bare type. A consumer under any other root is unaffected.

### libdave

`packaging/libdave` builds Discord's implementation of the DAVE protocol, the MLS-based end-to-end
encryption every non-stage voice call requires. A client that cannot negotiate it is refused with
voice close code 4017, so this is what lets a bot hold a voice connection at all.

```bash
cd packaging/libdave && makepkg -si
```

Discord.Net resolves it by name at runtime and P/Invokes the flat C ABI upstream exports. Installing
it as `/usr/lib/libdave.so` puts it on the default dlopen search path, so nothing is copied beside a
binary.

## Building

```bash
dotnet build          # the solution
dotnet test           # the suites
```
