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
| `TheKrystalShip.Agent.Contracts` | The wire contract between the assistant harness and its plugins: the profile a plugin registers, with its source-generated JSON context and content hash. |
| `TheKrystalShip.Agent` | What an assistant needs around the loop: its text on disk, the checks a reply is held to, the gate, review and skills a plugin's profile drives, handles for actions waiting on a person, memory tools and the command catalog. |
| `TheKrystalShip.Agent.Service` | An assistant as an HTTP service: the turn engine and its stream, the conversations, the confirm channel, and what a person does around the conversation — memory, commands, notifications. |
| `TheKrystalShip.Agent.Service.Speech` | The voice plugin: replies read aloud as they are written, and recordings transcribed, through a speech daemon. |
| `TheKrystalShip.Discord.Voice` | Listening and speaking in a Discord voice channel. |

**`docs/wire-contract.md` is the contract every TheKrystalShip assistant serves** — the turn stream,
the confirm channel, commands, memory, notifications, the event stream with the conversations, and the
speech surface. A product's own additions are documented by that product.

**A product's assistant is its own small service on these packages**: its system prompt and tools, who
its callers are, what its turns say and what its confirmations do. Everything else is here.

## The model server

The repository also deploys the organization's model server, **`tks-model-server`**: llama.cpp holding
the chat model every assistant on the network talks to, loaded at boot and never unloaded, one slot per
assistant's prompt family. `deploy/setup.sh` once and `deploy/deploy.sh` after, or the
`tks-model-server` package from `packaging/model-server/`. `deploy/README.md` holds its flags, the
slot and context rules an assistant is configured by, and what it costs on the card.

## `TheKrystalShip.Llm`

A turn is the model and a set of tools taking turns until the model answers in words. The library
owns that loop and nothing about what the tools do:

- **The loop.** Call the model, repair each tool call it asks for, gate it, dispatch the ones allowed,
  feed the results back, repeat. `LlmAgentOptions.MaxIterations` stops a runaway loop rather than
  rationing work: at the cap the model is told so and takes one last step with no tools, and that
  step's text is the reply.
- **A bad call is a result, not a failure.** A tool name differing from an offered tool's only in case
  is mapped to it, and the arguments are coerced against the tool's schema (`"42"` to 42, `"true"` to
  true, a JSON-encoded string to its array or object, a scalar into a one-element array), keeping what
  was sent when unsure. A call to a tool that is not offered, input the schema still rejects, and the
  third identical call in a row are not dispatched: the model is handed a result saying what was wrong
  and to rewrite the call. Those results, and a dispatcher's failures (`ToolOutput.Failure`), carry
  `IsError` on the tool-result event and the recorded call.
- **Results fit the context.** A tool result is cut after the last whole line within
  `LlmToolDefinition.ResultLimit` (`LlmAgentOptions.MaxToolOutputChars` when unset), with a footer
  saying how many characters were left out and that the tool can be called again for the rest. The
  stream and the record carry the result whole.
- **Two backends behind `ILlmClient`.** `Llm:Provider` picks llama.cpp's `llama-server` or Ollama,
  and nothing above the interface can tell which. `Llm:Think` is sent on every request in both
  states, because a template left to its default reasons, and reasoning on a tool call costs three
  times the latency.
- **The context window is the server's.** Usage is reported, and every request fitted ("The context
  budget" below), against the window one request has (`ILlmContextWindow`). llama-server divides its context between its slots and
  states the per-slot figure in `GET /props`, read at most once a minute; `Llm:ContextWindow` stands
  until the server has answered once, and is the window outright for Ollama, which takes it per
  request.
- **A scheduler in front of the client.** The loop and the compactor reach the model through
  `IBackendScheduler`, never `ILlmClient` directly; see "Slots, families and warm-up" below.
- **Per-call options.** `LlmRequestOptions` carries what one request chooses (think, temperature,
  top-p, top-k, tool choice, a token cap, a llama.cpp slot). An unset field leaves the default
  standing: the request's own value wins over the model's rule in `Llm:Sampling`, which wins over
  `Llm:Temperature` and the server's own.
- **Timeouts.** `Llm:ConnectTimeout` bounds opening a connection; `Llm:IdleTimeout` bounds a stream
  that receives no byte, from sending the request and again from every line, so a long stream that
  keeps producing never times out. A buffered call has no idle signal and is capped as a whole by
  `Llm:TimeoutSeconds`.
- **One loop.** `LlmAgent.RunStreamAsync` is the loop; `RunAsync` reads its answer off the same
  stream, so a buffered caller and a streaming one get the same turn and leave the same record.
- **Tools are JSON.** A tool's parameters are a JSON Schema (`LlmToolDefinition.ParametersSchema`)
  both backends send verbatim; a flat list of `LlmToolParameter` builds one (`ToolSchema`). A call's
  `Arguments` are the JSON object the model sent, read through `GetString`, `GetInt` and `GetBool`,
  and carry the backend's call id when it gives one, which pairs a result with its call. A tool's card
  (`ToolOutput.Data`) is raw JSON, passed to the surface and into the record untouched.
- **The conversation, kept.** `SqliteConversationStore` appends every finished turn — prompt, tool
  trajectory, reply, usage, outcome — and is both what the model replays and the record. A replayed
  turn keeps its shape (the prompt, the calls, the reply) and never a past call's output, which
  belongs to the moment it was read. `ConversationCompactor` folds the front of a long
  conversation into a checkpoint summary, keeping a verbatim tail, without deleting anything.
- **Conversations belong to a plugin.** A conversation is the pair (plugin, conversation id):
  every store call names the plugin it acts for, and the same id under two plugins is two
  conversations. `AgentTurn.Plugin` says whose a turn is.
- **Memory belongs to a person.** `SqliteMemoryStore` keys a note by an opaque subject string and
  records the plugin that wrote it. A person's notes are one set across plugins: reading returns
  all of them, each tagged with its source, and the cap counts all of them.
- **The stores' file carries a schema version** (`PRAGMA user_version`). A file written by another
  schema is refused with an error that names it and is left unmodified; nothing is migrated.
- **Ahead-of-time ready.** The package builds with the trim and AOT analyzers at zero: stored and
  wire JSON go through source-generated contexts, and options bind through the configuration binding
  generator.
- **Several people in one conversation.** `AgentTurn.Speaker` names who asked; the model reads the
  label and the record keeps the words as they were said.

### Slots, families and warm-up

llama-server keeps one KV cache per slot, and a request can name its slot (`id_slot`). A slot that
alternates between two prompts reads a whole prompt again at every change, so each prompt family
should own a slot. A **family** is an opaque key naming one prompt (`AgentTurn.PromptFamily`; a harness
passes the profile hash), and `BackendScheduler` does the bookkeeping:

- **Affinity.** The slot count is read from `GET /props` (`total_slots`) by the same poll that reads
  the window. A family keeps the slot it first took and every request for it carries that `id_slot`
  with `cache_prompt: true`. A family that finds every slot assigned takes the slot of the least
  recently used family, preferring one with nothing running or waiting; the eviction is counted and
  logged, and `State.Oversubscribed` says the families outnumber the slots.
- **Admission.** One request per slot at a time, the rest in a FIFO queue of `Llm:Scheduler:MaxQueuePerSlot`.
  A full queue fails the request at once with a busy message, which the loop turns into an error
  event. Cancelling a queued request removes it. Ollama has no slots: it admits
  `Llm:Scheduler:Concurrency` requests and ignores families.
- **Warm-up.** `WarmAsync(family, systemPrompt, tools)` has the family's slot compute its prefix with a
  one-token generation. The payload is remembered, and when the topology reports a restart (the server
  answers again after a failed look, or answers with another window or slot count) every remembered
  family is warmed again, least recently used first. A harness that wants a restart noticed while no one
  is talking calls `CheckBackendAsync` on a timer; a failed request also makes the next look immediate.
- **State.** `IBackendScheduler.State` lists each slot with its family, running and queued requests,
  and the eviction and refusal counts and the last restart seen.

```json
{
  "Llm": {
    "Sampling": [ { "Match": "gemma", "Temperature": 1.0, "TopP": 0.95, "TopK": 64 } ],
    "Scheduler": { "MaxQueuePerSlot": 8, "Concurrency": 1 }
  }
}
```

A tool schema goes out through `IToolSchemaSanitizer`, which a host registers to rewrite keywords its
backend family rejects; the default sends schemas as registered.

### The context budget

A slot holds `-c / -np` tokens, read from the server, and the system prompt, the tool catalog, the
replayed history and a few tool outputs fill it. Every threshold below is a share of that window, so a
larger slot raises them all. `ContextFitter` decides before
each request whether the request fits and, when it does not, what to drop.

- **The estimate.** A request's tokens are its characters divided by a ratio learned per prompt family
  (`TokenCalibration`): the first reported prompt size replaces the default of 3.0 characters per
  token and later ones move it. No extra round trip. The budget is the slot's window less a reserve
  for the reply (`ReserveFraction`, 15 percent).
- **Three checks.** Before the turn's first request, before every request that follows a tool round,
  and once when the backend refuses a request as too large (a 400 `exceed_context_size_error`,
  `ContextExceededException`): the context is reduced as far as the stages allow and that request is
  sent once more; a second refusal ends the turn with an error. The refusal's own `n_prompt_tokens`
  calibrates the estimate.
- **Stage 1, no model call.** Tool outputs earlier than the latest round are replaced with a short
  placeholder, oldest first, until the request fits. The latest round's outputs stay whole and a
  skill's body (`use_skill`) is never cleared.
- **Stage 2, a checkpoint.** If clearing is not enough, the replayed history is folded into a
  summary by a request of its own: a short system prompt that forbids continuing the conversation, no
  tools, the previous summary alongside the turns to fold in (so a checkpoint updates the last one),
  on the conversation's own family and slot. A verbatim tail of whole turns, at most `TailFraction` of
  the window (a fifth), stays behind the summary, so a tool call is never parted from its result. The
  turn in progress is never summarized.
- **The summary.** Markdown with the sections Objective, Important details, Completed, Active,
  Blocked, Next move and Relevant records, then a `User messages` section the harness writes itself:
  the person's messages word for word, the newest kept when they do not all fit
  (`UserMessagesFraction` of the window). It replays behind a lead-in saying it is background, the
  latest user message is what to answer, and the tools are still available.
- **Visible.** The loop emits `AgentEventKind.Compacting` (`clearing`, `summarizing`) before a
  stage that costs time, so a surface shows the wait instead of stalling; Agent.Service carries it as
  the `context.compacting` frame.
- **Manual compaction.** `IConversationCompactor.CompactAsync` without a tail folds the whole replay
  through the same code; the `/compact` command and the compact route use it.

```json
{
  "Llm": {
    "Context": { "Enabled": true, "ReserveFraction": 0.15, "TailFraction": 0.2, "CharsPerToken": 3.0 }
  }
}
```

### What the host supplies, per turn

Everything in `AgentTurn` is policy, and all of it is the host's:

| Field | What it is for |
|---|---|
| `Plugin` | Whose conversation this is. Required. |
| `PromptFamily` | The key naming this turn's prompt, which decides the slot it runs on. |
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
| `Replies` | The checks a reply is held to before a turn ends on it, `ReplyGuard`, which composes them into `AgentTurn.ReviewReply`, and `MeasuringToolDispatcher`, which feeds every tool result to the figures check. |
| `Profiles` | `ProfileValidator`, `ProfileGate` and `ProfileReplyReview`: a plugin's profile checked, and turned into the per-message gate and the reply review of a turn. |
| `Skills` | `SkillCatalog`, the `<available_skills>` prompt block, and `SkillTools`, the base tool `use_skill`. |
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
knows it. `MemoryTools` is built for a plugin, which it records on every note it writes, and a note
another plugin wrote is recalled with that plugin named.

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

### A plugin's profile drives the turn

A plugin registers a static **profile** (`TheKrystalShip.Agent.Contracts.PluginProfile`) and the
harness derives the rest from it. The JSON a plugin sends, camelCase, unknown fields ignored and every
field optional but the names:

```json
{
  "id": "kgsm",
  "version": "1.0.0",
  "promptAppendix": "You manage game servers.",
  "tools": [
    {
      "name": "stop_server",
      "description": "Proposes stopping a server.",
      "parameters": { "type": "object", "properties": { "instance": { "type": "string" } }, "required": ["instance"] },
      "class": "staged",
      "parallel": false,
      "replay": false,
      "resultLimit": 4000,
      "timeoutSeconds": 30
    }
  ],
  "skills": [
    { "name": "backups", "description": "How backups are taken and restored.", "body": "...", "references": { "restore.md": "..." } }
  ],
  "guards": {
    "fabricatedFigures": true,
    "actionClaims": { "completedVerbs": ["stopped", "backed up"], "offeredVerbs": ["stop", "back up"] },
    "perMessageLimits": { "staged": 3, "search": 4, "fetch": 2 }
  }
}
```

- **`ProfileValidator`** returns every problem, each naming the tool or skill at fault.
- **`ProfileGate`** is the per-message gate of one turn: calls counted per tool class against
  `perMessageLimits`, a repeated search or fetch refused without being counted. It never authorizes;
  the plugin refuses at execution.
- **`ProfileReplyReview`** builds `AgentTurn.ReviewReply` from `guards`: the figures check over
  `MeasuredValues` (fed by wrapping the dispatcher in `MeasuringToolDispatcher`) and the unbacked-action
  check over the profile's verbs.
- **Skills** follow [agentskills.io](https://agentskills.io/specification). `SkillCatalog.Render`
  puts names and descriptions in the prompt; `SkillTools` is `use_skill(name, file?)`, which returns a
  body into the conversation, where it replays verbatim until a compaction checkpoint, and answers a
  repeat load with a stub.

`PluginProfile.ContentHash()` identifies a profile by content, stable across property order and
whitespace.

## `TheKrystalShip.Agent.Service`

An assistant as an HTTP service is the same on every product, so it is one package: the routes, their
bodies and their refusal sentences are the contract's (`docs/wire-contract.md`), and an assistant differs
only in what its turns say and what its confirmations do.

**It never decides who a caller is or what they may do.** Every route asks the host's
`IAssistantCallers`: who this request's caller is, which conversation it addresses (and so whose
memory that is — a shared conversation owns its own), which of the caller's own chats an id names and
the prefix they are stored under, which actions they hold, and who somebody is again from what was
recorded when they staged an action, for the notification button that arrives with no session. One
host answers from a cluster session and a replica of its authority, another from an access token's
actions; this package works the same over either.

```csharp
services.AddLocalLlm(configuration);
services.AddSingleton<IAssistantCallers, MyCallers>();
services.AddSingleton<IAssistantTurnRunner, MyTurns>();                  // what a turn says, as frames
services.AddSingleton<IAssistantConfirmations, MyConfirmations>();       // what a token redeems
services.AddSingleton<IAssistantToolOffer, MyToolOffer>();               // what /tools lists
services.AddAssistantTurns();
services.AddAssistantCommands(
    new ChatCommandCatalog([.. BaselineCommands.All("my:chat"), myOwnCommand]),
    commands => commands.AddBaseline(clearSharedAction: "my:clear-shared")
                        .Handle(myOwnCommand.Name, MyOwnCommandAsync));
services.AddAssistantPush<MyHeldAction>();
services.AddSingleton<IConfirmationPushHost<MyHeldAction>, MyPushHost>();
services.AddAssistantSpeech("/run/my-speech/speech.sock");              // optional: the voice plugin

app.MapAssistantTurns();                     // on whatever group the host authenticates
app.MapAssistantConversations();
app.MapAssistantConfirm();
app.MapAssistantSpeech();
app.MapAssistantMemory();
app.MapAssistantCommands();
app.MapAssistantPush<MyHeldAction>(open: app); // the button route is anonymous
```

Every `Map…` hands back its routes, so the host adds its own metadata — the action a route needs, an
endpoint filter — without the package naming any.

The routes file conversations and memories under `AssistantPluginOptions.Plugin`
(`Assistant:Plugin`), the name of the plugin the host is.

- **Turns.** A turn is a session, not a request: one at a time per conversation with up to three
  waiting, the request that asked is only its first watcher, every other surface of that person can
  attach to it, and a stop is a call any of them can make. The host's `IAssistantTurnRunner` produces
  the frames once and the engine hands every watcher the same ones, a late or lagging watcher the
  whole turn so far (`turn.attach`), and the event stream of every surface looking at that
  conversation the rest. A running turn whose person has left every surface for a minute is stopped;
  a request that would overflow the slot is fitted before it is sent, inside the turn. A product's
  own frames pass through untouched. `IAssistantTurnRequests` is how a host reads a request beyond the
  standard fields and what it answers a caller that asked for no stream; without one, the body's chat
  id names the conversation and a buffered turn runs through the engine and is answered whole.
- **Conversations.** The caller's own chats, listed with the switches standing on each, read back
  whole with what still waits on them (`IAssistantPendingProposals`), hidden, rated per turn, and
  compacted on demand — each change told to the caller's other surfaces.
- **Confirm.** `IAssistantConfirmations` decides everything that can refuse before anything is
  written, then hands over the work; the route answers it whole or streams its steps, a keep-alive and
  a terminal `result`.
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

## `TheKrystalShip.Agent.Service.Speech`

The voice plugin. `AddAssistantSpeech(socketPath)` points an assistant at a speech daemon through the
`TheKrystalShip.Speech` client; without it the assistant answers `/speech` as one that neither hears nor
speaks and never emits an audio frame.

- **Read aloud while it is written.** A turn asked to be spoken has each sentence synthesised the moment
  it is complete, in order and one at a time, on its own task, so the first sentence plays while the
  model writes the third and nothing the reader receives waits for it. The engine holds the turn's
  `done` until the last sentence has been said. A sentence that fails is skipped: the reader has it as
  text.
- **Heard with the assistant's own names.** `/transcribe` primes the recogniser with what the host's
  `IAssistantSpeechVocabulary` composes, read again every two minutes, and discards a transcript that is
  only that priming coming back. A host without one primes nothing.

The Discord half of a voice — listening in a voice channel, waking on a trigger word — is
`TheKrystalShip.Discord.Voice`, below.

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
