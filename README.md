# tks-assistant

The organization's assistant: one central service, the **harness** (`tks-assistant`), that every product
reaches over HTTP, and the libraries it is built from. The harness owns everything an assistant is
apart from its domain: the turn loop, the model backends and their slots, the base prompt, the
conversations, skills and the reply guards. A product is a **plugin**: a thin service that registers
its own prompt, tools and skills, fronts its people, and runs its own tools when the harness asks.
Several projects, one repository.

## Projects

| Project | What it is |
|---|---|
| `src/Harness` | The application: `tks-assistant`, the central assistant service. Ahead-of-time compiled; not a package. |
| `TheKrystalShip.Harness.Core` | The harness without a transport: turns, profiles, the base prompt, permission, tools, attachments and conversations, with no web framework. `LocalHarness` is what a plugin does with it, called in process; `src/Harness` serves it over HTTP. Not a package. |
| `src/Harness.Native` | `libtksharness.so`: the core behind a C interface, ahead-of-time compiled, for an app's own process, with the model on the host's LiteRT-LM engine (`docs/native-interface.md`). `scripts/build-android.sh` builds it for Android. Not a package. |
| `TheKrystalShip.Llm` | The tool-calling agent loop over a local language model, the backend scheduler, and the conversation it keeps. |
| `TheKrystalShip.Agent.Contracts` | The wire contract between the harness and its plugins: the profile a plugin registers, the turn request, the frames of a turn's stream, the tool result a plugin posts back and the completion request, with the source-generated JSON context both sides serialize them with. The package a plugin compiles against. |
| `TheKrystalShip.Agent.Plugin` | The framework a product is a plugin with: a tool declared once as a type (its description, argument record and handler, with the schema, argument reader and registry written by the source generator the package carries), guards and speech declared on the builder, the host (settings file, logging, options, `/health`, relayed routes), the profile registered and kept registered, tuning mode, a tool's asks and the person's answers, the undo of a change, notifications for the asks waiting on a person who has walked away, and the routes its people call, relayed to the harness. `docs/writing-a-plugin.md` is the way to write one. |
| `TheKrystalShip.Agent.Plugin.Testing` | What a plugin tests itself with: a tool run with arguments as a model writes them and a stand-in principal, replay of the HTTP a plugin's tools make upstream, and the behavioural suite runner (cases as data, run against a live harness, reporting pass rate, tool choice and turn latency). |
| `TheKrystalShip.Agent` | What an assistant needs around the loop: its text on disk, the checks a reply is held to, the gate, review and skills a plugin's profile drives, memory tools and the command catalog. |
| `TheKrystalShip.Discord.Voice` | Listening and speaking in a Discord voice channel. |

Libraries are consumed as versioned `PackageReference`s from the org feed
(`https://nuget.pkg.github.com/TheKrystalShip/index.json`, keyed `github`). Nothing here references a
sibling checkout, and nothing here knows what it is being used to talk about.

Two contracts:

- **`docs/harness-protocol.md`** is the contract between a plugin and the harness: authentication,
  profiles, turns, the frames of a turn's stream, tool calls, permission and asks, changes, replay and
  cancellation, and the per-person event stream.
- **`docs/wire-contract.md`** is the contract every plugin serves to a browser or bot: the turn stream
  (the harness's own frames, relayed as they are) and its reattach, conversations, memory, commands and the tool catalog, answering an ask and the saved
  approvals, keeping or undoing a change, notifications and the event stream. `TheKrystalShip.Agent.Plugin` serves it. A product's own
  additions are documented by that product.

## Deploying

The repository deploys two projects, each on the KGSM deploy template (`setup.sh` once, `deploy.sh`
after, no sudo); `deploy/README.md` indexes them.

- **The harness**, `tks-assistant` (`deploy/harness/`, `packaging/harness/`): `tks-assistant.service` on
  `127.0.0.1:8082`, plugin keys, the model-server key and LAN access.
- **The model server**, `tks-model-server` (`deploy/model-server/`, `packaging/model-server/`):
  llama.cpp holding the chat model the harness answers every assistant turn with, on loopback with one
  key per client, loaded at boot and never unloaded, one slot per assistant's prompt family. `deploy/model-server/README.md` holds its flags, the
  slot and context rules an assistant is configured by, and what it costs on the card.

## `TheKrystalShip.Llm`

A turn is the model and a set of tools taking turns until the model answers in words. The library
owns that loop and nothing about what the tools do:

- **The loop.** Call the model, repair each tool call it asks for, gate it, dispatch the ones allowed,
  feed the results back, repeat until the model answers in words. A turn has no step limit unless its
  `AgentTurn.Steps` sets one, as an OpenCode agent's `steps`: the last of those requests keeps its tools,
  is sent with `tool_choice: none` and carries OpenCode's maximum-steps note
  (`LlmAgentOptions.MaxStepsNote`), and its text is the reply. With `AgentTurn.BudgetWarningRatio`, the
  newest tool result at that share of the steps carries Hermes Agent's budget checkpoint, once. A step
  that stops at its token limit (`finish_reason: length`) is continued with OpenCode's note, twice at
  most; a third fails the turn.
- **The loop guard** is Hermes Agent's (`ToolLoopGuard`, thresholds in `LlmAgentOptions.LoopGuard`). It
  counts a call failing again with the same arguments, one tool failing whatever its arguments, and an
  idempotent call answering the same again, and appends its warning to the result that crosses a
  threshold. Three identical calls with identical results in a row, or a cycle of two to four such calls
  run three times, draw a note; a repeated result of 512 characters or more is read as a reference to the
  first. A tool's class says whether it is idempotent (`read`, `search`, `fetch`) or mutating; a mutating
  success makes the next retry a new experiment. `Repeatable` exempts a poller from the notes and
  `FailureTolerant` keeps a tool whose failure is a finding from ending a turn. With hard stops on
  (`ToolLoopOptions.HardStop`, or `AgentTurn.HardStop`), the guard refuses a call that failed five times
  unchanged or answered the same five times, and ends the turn with Hermes's fixed reply when a streak or
  cycle reaches five laps or a tool fails eight times; they are off for a turn a person attends.
- **A bad call is a result, not a failure.** A tool name differing from an offered tool's only in case
  is mapped to it, and the arguments are coerced against the tool's schema (`"42"` to 42, `"true"` to
  true, a JSON-encoded string to its array or object, a scalar into a one-element array), keeping what
  was sent when unsure. A call to a tool that is not offered and input the schema still rejects are not
  dispatched: the model is handed a result saying what was wrong and to rewrite the call, and the loop
  guard counts it as a failure. A required property missing beside one the schema does not declare names the
  undeclared one and the properties the tool takes, since that is usually the same property misspelt. Those results, and a dispatcher's failures (`ToolOutput.Failure`), carry
  `IsError` on the tool-result event and the recorded call.
- **Results fit the context.** A tool result is cut after the last whole line within
  `LlmToolDefinition.ResultLimit` (`LlmAgentOptions.MaxToolOutputChars` when unset) and ends with
  OpenCode's marker: `[showing lines 1-N of M; read on with read_result, call_id "tc_0", offset N+1]`.
  `read_result` (`ReadResultTool`) pages through any result from a line, and the loop answers it from the
  results of the running turn it holds whole and then the conversation's recorded ones. Every call the model
  makes is named `tc_N` by the loop, an id the model copies right. The stream and the record carry the result
  whole.
- **A todo list, OpenCode's.** `todowrite` (`TodoWriteTool`) takes the whole list on every call, each item
  `pending`, `in_progress`, `completed` or `cancelled`; the loop answers it with OpenCode's summary and the list
  as the call's card, and the conversation's list is the one its newest successful call sent. When a summary
  has folded that call, the unfinished items are shown beside the next message under Hermes's header.
- **Stop gates, Hermes's.** When the model stops calling tools, a todo list with items unfinished sends it back
  (`LlmAgentOptions.TodoStopNote`, at most `TodoStopNudges` times), then the host's verification hook
  (`AgentTurn.Verify`, Hermes's `pre_verify`, asked when the turn changed something, at most
  `VerifyStopNudges` times), then the reply review. A gate that fires keeps the reply the model stopped on as
  the start of the turn's reply, a paragraph before what the model writes next, and as the whole reply should
  the turn reach its step limit.
- **Three backends behind `ILlmClient`.** `Llm:Provider` picks llama.cpp's `llama-server`, Ollama, or
  LiteRT-LM, and nothing above the interface can tell which. `Llm:Think` is sent on every request to
  the two servers in both states, because a template left to its default reasons, and reasoning on a
  tool call costs three times the latency.
- **LiteRT-LM runs in the host's process.** The host registers an `ILiteRtLmEngine` (on Android, its
  Kotlin engine behind a native bridge), whose records are registered in `LiteRtLmJsonContext`. The
  engine keeps one conversation; `LiteRtLmClient` keeps it open and sends only the new message while a
  request adds to what it holds (the person's message, or one message carrying the results of the calls
  before it), passing over a model message with nothing in it, and opens it again from the request
  otherwise. A person's earlier message is held as it was sent, with the reminder that followed it, and
  matches the history that replays it without one. A turn's first request (`LlmRequestOptions.TurnStart`)
  goes on from the turn before when that is the turn the engine holds: the history before it is what was
  compared then and it opens on the same message, so the turn as the model read it (a draft a reply check
  sent back and its note, a skill's tools, a reply before it was corrected) is not compared with the turn
  as recorded. A conversation goes on from turn to turn, and opens again on a retry, a branch, a summary or
  cleared results. A failure the engine reports once a request is cancelled is that cancellation. A call the engine cannot parse opens it again and tells the model; tool choice `none`
  keeps the text and leaves the calls out. There are no slots, and the window is `Llm:ContextWindow`.
- **The context window is the server's.** Usage is reported, and every request fitted ("The context
  budget" below), against the window one request has (`ILlmContextWindow`). llama-server divides its context between its slots and
  states the per-slot figure in `GET /props`, read at most once a minute; `Llm:ContextWindow` stands
  until the server has answered once, and is the window outright for Ollama, which takes it per
  request, and for LiteRT-LM, whose engine is opened with it.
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
  and carry an id, which pairs a result with its call: the loop names every call the model makes
  `tc_N`, counting on from the calls the conversation replays. A tool's card
  (`ToolOutput.Data`) is raw JSON, passed to the surface and into the record untouched.
- **The conversation, kept.** `SqliteConversationStore` appends every finished turn — prompt, tool
  trajectory, reply, usage, outcome — and is both what the model replays and the record. A replayed
  turn keeps its shape (the prompt, the calls, the reply), and every call replays with its result as
  the model read it, under the id it read it by (`RecordedToolCall.CallId`, `Read`); a call recorded
  without them replays against a placeholder. `ConversationCompactor` folds the front of a long
  conversation into a checkpoint summary, keeping a verbatim tail, without deleting anything.
- **Conversations belong to a plugin.** A conversation is the pair (plugin, conversation id):
  every store call names the plugin it acts for, and the same id under two plugins is two
  conversations. `AgentTurn.Plugin` says whose a turn is.
- **Memory belongs to a person.** `SqliteMemoryStore` keys a note by an opaque subject string and
  records the plugin that wrote it. A person's notes are one set across plugins: reading returns
  all of them, each tagged with its source, and the cap counts all of them.
- **What a person set about themselves.** `SqlitePersonStore` keeps a person's profile fields (one value or a
  list of entries per key), append-only and latest-wins per key, in the same file. What a field means is the
  host's.
- **A preamble.** `AgentTurn.Preamble` is a system message between the system prompt and the history, never
  recorded; a summary of the history replaces what follows the leading system messages and leaves them standing.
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
  token and later ones move it. No extra round trip. An image counts apart from the characters, at
  what the backend says one costs (`ILlmImageInput`; llama.cpp's is measured once each time the server
  restarts), and what the images took is taken off a reported size before it moves the ratio. The budget is the slot's window less a reserve
  for the reply (`ReserveFraction`, 15 percent). One model step is asked to write no more than
  `StepFraction` of the window (25 percent), reasoning included, so a reply that never stops ends at
  that many tokens and not at a full context.
- **Three checks.** Before the turn's first request, before every request that follows a tool round,
  and once when the backend refuses a request as too large (a 400 `exceed_context_size_error`,
  `ContextExceededException`): the context is reduced as far as the stages allow and that request is
  sent once more; a second refusal ends the turn with an error. The refusal's own `n_prompt_tokens`
  calibrates the estimate.
- **Stage 1, no model call: Hermes Agent's prune.** A tool result of `DuplicateMinChars` (200) or
  more that a newer result repeats byte for byte stands as `[Duplicate tool output — same content as a
  more recent call]`. Then results older than the newest `ProtectLastMessages` (20) messages are
  replaced, oldest first, with Hermes's one-line account of the call, `[tool] k=v k=v (N chars
  result; read it again with read_result, call_id "tc_3")`, until the request fits; `read_result`
  reads a recorded call of the conversation from the store. Then the replayed history's images give
  way, oldest first, each standing as a line that names it. The running turn's images stay, and a
  skill's body, a question and the account of a picture are never cleared. A model that reads no
  images is sent none.
- **Stage 2, a checkpoint.** If clearing is not enough, the replayed history is folded into a
  summary by a request of its own: a short system prompt that forbids continuing the conversation, no
  tools, the previous summary alongside the turns to fold in (so a checkpoint updates the last one),
  on the conversation's own family and slot. A verbatim tail of whole turns, at most `TailFraction` of
  the window (a fifth), stays behind the summary, so a tool call is never parted from its result. The
  turn in progress is never summarized.
- **The summary** is OpenCode's: its template (Objective, Requirements, Decisions, Work State with
  Completed, Active and Blocked, Next Move, Relevant Records, Important Context) and rules, its update
  prompt when a previous summary is given, with its rewrite of a checkpoint in an earlier format, and
  its nudge, sent once, when a reply leaves the template out. Relevant Records stands where OpenCode
  lists files. It replays behind a lead-in saying it is background, the latest user message is what to
  answer, and the tools are still available.
- **Prepared ahead.** Unless `PrepareAhead` is off (as for a backend that holds one conversation, which a
  background request would replace), a turn that ends within `PrepareLeadFraction` (a fifth) of the window of its
  budget has the conversation's next summary written in the background
  (`IConversationCompactor.PrepareAsync`), and the compaction that comes due swaps it in with every turn
  after the folded ones kept verbatim, when they fit `PreparedTailFraction` (two fifths) of the window
  and the conversation still replays the checkpoint the summary was written from; otherwise the summary
  is written afresh. OpenCode's background summary.
- **Visible.** The loop emits `AgentEventKind.Compacting` (`clearing`, `summarizing`) before a
  stage that costs time, so a surface shows the wait instead of stalling; the harness carries it as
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

Everything in `AgentTurn` is policy, and all of it is the host's (the harness, for a plugin's turn):

| Field | What it is for |
|---|---|
| `Plugin` | Whose conversation this is. Required. |
| `PromptFamily` | The key naming this turn's prompt, which decides the slot it runs on. |
| `SystemPrompt` | The standing instructions. Rendered ahead of the tool catalog, so it should change only when the instructions do. |
| `Tools` | The tools offered this turn. The set is the whitelist. |
| `Context` | What is true right now, sent as a system message after the replayed history and before the prompt, and never recorded. |
| `Reminder` | The same kind of thing, appended to the latest user message instead, for a chat template that takes a system message only first. Never recorded. |
| `Dispatcher` | Runs this turn's calls in place of the registered dispatcher, for a host whose tools are reached through the turn itself. |
| `Gate` | Evaluated before each call is dispatched: allow it, or hand the model a refusal instead. |
| `ReviewReply` | Evaluated on the finished reply: accept it, append to it, or re-prompt it, at most twice a turn, with a note the model reads inside `<reply-review>`. |

**Where live state goes decides what a turn costs.** A backend reuses the computed prefix of a
request up to the first token that differs from the last one. The system prompt comes before the
catalog in the rendered request, so a room's position or an instance list written into it makes
every turn prefill the catalog and the whole conversation again. `Context` and `Reminder` are placed
where the only thing after them is the prompt.

A host also registers the `IToolDispatcher` that executes calls. It never throws: a failure is a
result string the model can read and recover from. A `ToolOutput` can say the turn is over
(`Terminate`; the turn ends after a round in which every result says so) and how long the call took
(`DurationMs`, when the dispatcher ran it somewhere the loop cannot time).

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
| `Prompts` | `PromptDirectory`: prompt text read from disk on every call, blank counted as absent, with an optional variant subdirectory that answers first. |
| `Replies` | The checks a reply is held to before a turn ends on it, `ReplyGuard`, which composes them into `AgentTurn.ReviewReply`, and `MeasuringToolDispatcher`, which feeds every tool result to the figures check. |
| `Profiles` | `ProfileValidator`, `ProfileGate` and `ProfileReplyReview`: a plugin's profile checked, and turned into the per-message gate and the reply review of a turn. |
| `Skills` | `SkillCatalog`, the `<available_skills>` prompt block, and `SkillTools`, the base tool `use_skill`. |
| `Memory` | `MemoryTools`: `remember` and `forget`, lines of free text over the loop's memory store, for a host to compose into its dispatcher, and `MemoryOwner`, the ambient owner a turn's memory belongs to. |
| `Commands` | `ChatCommandCatalog`: the commands a deployment answers to, filtered to what a caller holds, and `BaselineCommands`, the ones every assistant offers. |

### Memory is offered, never imposed

`MemoryTools` implements the two capabilities `memory.write` and `memory.forget`: a line of free text saved, with
the day it was saved, and a line removed by words it holds, the oldest dropped when the memory is full.
None of them takes an owner: the host opens `MemoryOwner.BeginTurn` with the owner of the
conversation the turn runs in, in the flow the dispatcher runs on, and every call outside such a scope
refuses. Whether a model is handed them at all is its catalog's to say, and what they are called
there is passed to each call, so a refusal pointing at another of them names it the way the model
knows it. `MemoryTools` is built for a plugin, which it records on every line it writes, and a line another
plugin wrote is shown with that plugin named.

### The text and the decisions live in code

A tool's catalog entry carries everything the model reads about it — its description, each
parameter's prose, type, whether it is required, its allowed values — and is declared with the tool in
code. Which tools a caller is offered, and whether a call runs at once or waits for a person, are
declared by the host in code too, where a change to which tools act immediately is reviewed like any
other.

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
- **`UnreadResults`** — a reply that says the answer was not found while the turn's latest web search
  pointed at a page of results it did not read. Sent back once with the call that reads it; never corrected.
  The search's page opening and its pointer to the next page are worded there, beside the check.
- **`DeferredLook`** — a reply that stops on a promise or an offer to look something up, when the
  assistant has the tools to look. Sent back up to twice to make the calls; never corrected.
- **`DeferredOffer`** — a reply that offers an action instead of calling the tool for it, on a turn that
  acted on nothing, in the host's own offered verbs. Sent back to call the tool (an action that needs the
  person's approval asks them), drop the offer, or ask.

`ReplyGuard.Review` gives each check one second attempt, taking the rejected reply back, and then a
correction appended to the reply (none for the deferred checks and the unread results, whose second reply stands), asking
them in order so a check about whether the work was done precedes one about how it was described.

```csharp
using var given = MeasuredValues.BeginTurn(prompt, systemPrompt, context);
var turn = new AgentTurn
{
    // ...
    ReviewReply = ReplyGuard.Review(
    [
        ReplyChecks.DeferredLook(),
        ReplyChecks.DeferredOffer(DeferredOffer.For("stop|restart"), () => dispatcher.Acted),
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
      "description": "Stops a server, once the person allows it.",
      "parameters": { "type": "object", "properties": { "instance": { "type": "string" } }, "required": ["instance"] },
      "class": "write",
      "title": "Stop {instance}",
      "parallel": false,
      "replay": false,
      "resultLimit": 4000,
      "timeoutSeconds": 30,
      "repeatable": false,
      "failureTolerant": false
    }
  ],
  "steps": 40,
  "budgetWarningRatio": 0.75,
  "permissions": [ { "permission": "stop_server", "pattern": "*", "action": "ask" } ],
  "skills": [
    { "name": "backups", "description": "How backups are taken and restored.", "body": "...", "references": { "restore.md": "..." } }
  ],
  "guards": {
    "fabricatedFigures": true,
    "actionClaims": { "completedVerbs": ["stopped", "backed up"], "offeredVerbs": ["stop", "back up"] },
    "claims": [ { "name": "servers", "pattern": "server (?<name>[a-z]+) is", "group": "name", "against": "toolResultsAndContext" } ],
    "perMessageLimits": { "write": 3, "search": 4, "fetch": 2 }
  }
}
```

- **`ProfileValidator`** returns every problem, each naming the tool or skill at fault.
- **`ProfileGate`** is the per-message gate of one turn: calls counted per tool class against
  `perMessageLimits`, a repeated search or fetch refused without being counted. It never authorizes;
  the plugin refuses at execution.
- **`ProfileReplyReview`** builds `AgentTurn.ReviewReply` from `guards`: the figures check over
  `MeasuredValues` (fed by wrapping the dispatcher in `MeasuringToolDispatcher`) and the unbacked-action
  check over the profile's verbs, and one claim check per entry of `guards.claims` (a name in the reply
  that no tool returned; `docs/harness-protocol.md` section 3.1).
- **Skills** follow [agentskills.io](https://agentskills.io/specification). `SkillCatalog.Render`
  puts names and descriptions in the prompt; `SkillTools` is `use_skill(name, file?)`, which returns a
  body into the conversation, where it replays verbatim until a compaction checkpoint, and answers a
  repeat load with a stub.

`PluginProfile.ContentHash()` identifies a profile by content, stable across property order and
whitespace.

## The harness

`src/Harness` builds `tks-assistant`: an ASP.NET Core minimal-API application, compiled ahead of time,
with source-generated JSON and options binding throughout. It listens on `127.0.0.1:8082` by default
(`Harness:Listen`). It is a transport over `TheKrystalShip.Harness.Core` (`src/Harness.Core`), which holds
everything below but the routes, plugin keys, status, the image sweep, the backend watch and the speech and
image daemons' clients; the core registers with `AddHarnessCore` and references no web framework, so a host
without HTTP embeds it. Every route a plugin calls answers through `LocalHarness`, the same calls a host makes
in process, and maps each refusal's code to its status. The harness holds:

- **The loop and the backends.** `TheKrystalShip.Llm`'s streaming loop over its scheduler: one slot per
  profile's prompt family, warm-up on registration and after a backend restart (a timer asks the
  backend whether it restarted, `Harness:BackendCheckInterval`), the pre-flight context budget.
- **The profile registry.** Each plugin's profile, validated, keyed by plugin id and content hash.
- **The prompt.** A base prompt per model family from the prompts directory beside the binary, the
  plugin's appendix and the skills catalog, the same bytes every turn.
- **The turns.** One at a time per conversation, each with a numbered, bounded log that a plugin
  reattaches to and replays, and tool calls sent to the plugin as frames on the turn's own stream.
- **The reply guards.** The per-message gate and the figures and action-claim checks, driven by the
  profile's data.
- **Permission, after OpenCode** (kgsm-docs decisions 0110 and 0114). Rules of a permission, a pattern and
  an action, from the profile, the plugin's rules for the person, the person's saved approvals and, for a
  turn nobody is attached to, the unattended set: deny first, then the last match, and no match asks. A
  running call asks on `POST /turns/{turnId}/tools/{callId}/permission`; an ask the rules leave to the person
  is sent as `permission.asked`, the call waits with its timeout stopped, and the person's `once`, `always`
  (saved as an entry of `approval_entries`) or `reject` reaches the call as `permission.replied`. The model reads
  OpenCode's words for a denial and a rejection, and a rejection without feedback ends the turn.
- **Changes, recorded and never reversed here.** A reversible tool's result carries a descriptor of a change
  the person may undo and the plugin's payload for undoing it. The harness stores it with the recorded call,
  sends it on the turn's stream, serves the undecided ones back to the plugin, and records how it ended
  (kept, undone, failed), so a transcript shows what became of every change.
- **Event streams per person.** A numbered, bounded, replayable log of each person's conversation-level
  changes (started, updated, deleted, switches, a change made or settled, an ask waiting or answered), which
  a plugin relays so one person's surfaces stay in step.
- **Conversations** in the SQLite file `Conversation:DatabasePath` names, filed under the plugin and
  the person (the tks-auth subject a plugin names), so a plugin lists, reads, hides, rates and compacts
  its people's conversations by subject.
- **Attachments**, pictures and text files a person sends with a message, uploaded before the turn
  that names them and kept in the same database for as long as that turn's record. A picture is a PNG
  or a JPEG with what the camera wrote beside it taken out; a text file is UTF-8, within a token cap a
  message's files share. The model reads a file as a fenced block before the prompt and a picture
  beside it (`docs/harness-protocol.md` §9.4).
- **Memory**, one set per person shared by every plugin, each memory tagged with the plugin that
  wrote it. The model saves and removes lines with `remember` and `forget` and reads them all in the `<memory>`
  block before the conversation, within a share of the slot's window; the person's own profile fields stand in
  `<person>`, set through a plugin's screens; a plugin relays the memory and profile routes to its people.
- **Base tools** the harness runs itself, always offered and described tersely with their limits:
  the memory tools, `fetch_url` (http and https text only, never a private or loopback address, with
  byte and time caps and a head-and-tail window on a long page), `web_search` (Tavily, offered only
  with `WebSearch:ApiKey`, under one daily budget `WebSearch:MaxCallsPerDay` that survives a restart),
  `generate_image` and `view_image` (offered with `Images:SocketPath`), `tool_search` and `tool_describe` for
  a profile's deferred tools, and `use_skill`.
- **The base commands** (`help`, `new`, `compact`, `memory`, `think`) a plugin relays; its own
  commands are its own.
- **Speech**, as the speech daemon's one client over its unix socket (`Speech:SocketPath`,
  `Speech:Enabled`). A turn with `speak` is read aloud sentence by sentence as `audio.delta` frames, the
  final frame held until the last sentence is out; five routes (`/speech`, `/speech/wake`,
  `/speech/transcribe`, `/speech/scan`, `/speech/say`) hear and say for a plugin, primed with its
  profile's vocabulary and voiced in its profile's voice. Every path answers with an absence, never an
  exception, on a host without a daemon, a model or a card.
- **Pictures**, as the image daemon's one client over its unix socket (`Images:SocketPath`, set by the
  service unit; `Images:Enabled`). The `generate_image` tool draws one picture from a prompt, a preset, an
  aspect and a seed, the `view_image` tool shows the model a picture it drew, and the person's form submits the
  same job on `POST /people/{subject}/images`. A picture is kept with its conversation, undecided until the
  person keeps or discards it, and an undecided one is removed after `Images:UndecidedRetention`. The tool is
  offered only to a turn whose rules allow `generate_image`, which the plugin sends for a person it vouches for.
  Progress is `image.*` frames. `docs/harness-protocol.md` §13.
- **Metering.** A `step.ended` frame closes every model request with its prompt, cached and
  completion tokens, accumulated per plugin; `GET /status` reports the backend, the slots, each
  profile's warmth and the prefix reuse ratio of each plugin.

Its routes, at a high level:

| Route | Purpose |
|---|---|
| `GET /health` | open |
| `GET /status` | backend, scheduler, profiles, per-plugin usage and the speech daemon |
| `PUT /profiles/{plugin}` | register a plugin's profile |
| `POST /turns` | open a turn; the response is its event stream |
| `GET /turns/{turnId}/events` | reattach and replay |
| `DELETE /turns/{turnId}` | cancel |
| `POST /turns/{turnId}/tools/{callId}` and `.../progress` | answer a tool call, or report on it |
| `GET /turns/{turnId}/pending` | the calls a turn waits on |
| `POST /complete` | a completion with no tools |
| `/people/{subject}/conversations[/{id}[/branches, /compact, /turns/{recordId}/feedback]]` | a person's conversations |
| `/people/{subject}/memories[/{key}]` and `GET /memories/limits` | a person's memories |
| `POST /people/{subject}/attachments`, `GET /people/{subject}/conversations/{id}/attachments/{attachmentId}` and `GET /attachments/limits` | the files a person attaches to a message |
| `/people/{subject}/images[/presets]`, `/people/{subject}/conversations/{id}/images[/{imageId}[/keep, /discard]]` | the pictures a person draws, keeps and discards |
| `GET /commands` and `POST /commands/{name}` | the base commands |
| `GET /speech`, `POST /speech/wake`, `/speech/transcribe`, `/speech/scan`, `/speech/say` | speech |

Every route but `/health` needs a plugin key (`Authorization: Bearer`), from a key file
(`Harness:PluginKeysPath`) read again when it changes. The harness never sees a person's token and
never decides what a person may do: the plugin fronts every route and refuses at execution.
`docs/harness-protocol.md` holds the routes, frames, timeouts, idempotency and replay in full, and
`docs/harness-openapi.json` is its OpenAPI document, generated by `tests/Harness.Tests` from the routes
and the contract types and checked against the committed copy
(`TKS_UPDATE_OPENAPI=1 dotnet test tests/Harness.Tests` regenerates it).

The contract types are `TheKrystalShip.Agent.Contracts`; a plugin compiles against them.

```bash
dotnet run --project src/Harness                      # listens on 127.0.0.1:8082
dotnet publish src/Harness -c Release -r linux-x64    # the ahead-of-time binary, prompts beside it
```

## `TheKrystalShip.Agent.Plugin`

A plugin is its domain plus a few lines of wiring. The package supplies the rest: an ASP.NET Core
library that references `TheKrystalShip.Agent.Contracts`, `TheKrystalShip.Notifications`
and the shared framework, annotated for ahead-of-time compilation with no
analyzer warning.

**What a plugin writes**

- **A directory** holding the prose of its profile: `prompt.md` (the appendix to the base prompt) and
  `skills/<name>/SKILL.md` for each [Agent Skill](https://agentskills.io/specification), with the files
  under its `references/` as its reference files. `PluginProfileLoader` reads them. The tool catalog,
  the reply-guard data and the speech are declared in code on the plugin's builder
  (`docs/writing-a-plugin.md`), and the `PluginProfile` is those plus the directory.
- **Its tools**: an `IPluginTool` (`Name`, `ExecuteAsync(JsonElement arguments, PluginToolContext)`), or a
  delegate. The context carries the person who opened the turn (subject, display name and the plugin's
  own principal object), the conversation, `ReportProgressAsync` and a cancellation token that fires
  when the turn is cancelled. A tool answers `PluginToolResult` (`Text` for the model, `Card` for the
  person's surface, `IsError`, `Terminate`). A tool that throws becomes an error result naming it.
- **Its asks**: a tool that acts asks first, `await context.AskAsync(new PermissionAsk { Title, Summary,
  Patterns, Edits })`, as an OpenCode tool calls `ctx.ask`. It returns once the rules or the person decide,
  with the person the call goes on as (the one who answered, as the plugin resolved them from the session
  their answer carried); a denial or a rejection throws `PermissionRefusal`. A tool's default rule is its
  attribute's `Permission`; `ITurnRules` (`AddTurnRules<T>()`) writes what the person may do as rules sent
  with each turn, and `.Unattended(...)` declares the unattended set. An ask that a push's button may not
  answer, because the action needs a credential only the person's session holds, says `Notification = false`.
- **Its reversible tools**: a tool whose catalog class is `reversible` makes a change at once and answers
  `context.Changed(...)`, with its `edits` the person sees as a diff and a payload the harness keeps with the
  conversation. The tool implements `IChangeTool`: `ReverseAsync` reverses an undone change from that payload,
  after a restart too, getting a `ChangeRun` with the person who undid it. Nothing expires.
- **Its sign-in**: `AddTksAuthPeople(...)` for a product on the organization's identity provider (one
  setup, one `TksPrincipal`, `401`, `403` and `502` fixed; `docs/writing-a-plugin.md`), or its own
  `IPluginPeople.ResolveAsync(HttpContext)` returning the subject, display name and the principal, or null
  for `401`. The harness never sees what it checks.
- **Optionally its live context**: `IPluginTurnContext.BuildAsync`, the blocks the model reads after
  the conversation on each turn, built only from what that person may see.

```csharp
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSingleton<NoteBook>();
builder.Services.AddAssistantPlugin(builder.Configuration)   // Assistant:PluginId, HarnessAddress, PluginKey, Directory, DataDirectory
    .AddTool<AddNote>()
    .AddTool<ListNotes>()
    .AddTool<ClearNotes>()                                   // a tool that asks
    .AddTurnContext<NotebookContext>()
    .AddPeople<SessionPeople>();

var app = builder.Build();
app.MapAssistant("/assistant");
app.Run();
```

**What the package does**

- **Registers the profile** when the host starts, retrying with a growing wait while the harness is
  unreachable, and again whenever a request names a hash the harness answers `profile-unknown` for (a
  harness restart): it registers and tries the request once more. Registering a profile the harness
  already holds changes nothing there.
- **Checks the catalog against the handlers** at startup. A tool in the catalog with no handler, or a
  handler the catalog does not list, stops the host from starting and names the tool.
- **Holds each turn's stream** from the moment it opens it until it ends. A `tool.called` frame runs the
  tool and posts the result with its duration; cancelling the turn, or the harness ending it, cancels
  the tools still running. A person's own stream is a second attachment to the harness's replayable
  log, so a person who leaves or reconnects interrupts nothing and is replayed what they missed.
- **Runs a call at most once per process, and only while the harness lists it as pending.** A replayed
  backlog (a reattach, or a message id retried after the plugin restarted) never repeats an answered
  call. When the harness cannot say what is pending, a tool declared `replay: false` (a tool that acts) is
  refused with an error result and never runs twice; other tools run.
- **Asks and answers.** A tool's ask is posted to the harness and, when the person is asked, waits for the
  `permission.replied` the turn's stream carries. `POST /turns/{turnId}/permissions/{requestId}` takes the
  person's answer: only the person whose turn asked may give it, and the call goes on as them. `GET` and
  `DELETE /permissions` are the person's saved approvals, relayed.
- **Holds a change for its undo.** A change is a 32-hex handle from a cryptographic source, bound to the
  person it was made for, single-use, never expiring. The tool's result carries a descriptor (`handle`,
  `kind`, `verb`, `subject`, `target`, `summary`, `edits`) and the payload, which the harness records; a change
  this process no longer holds is held again from the harness. `POST /confirm { handle, decision }` takes
  `keep` or `undo`: only the person it was made for may decide (`403` otherwise, and the handle stands), and a
  second press is `409`. An undo runs once with its progress streamed to the caller, under the plugin's
  lifetime so a caller that leaves does not stop it, and records the ending at the harness.
- **Notifies.** Through `TheKrystalShip.Notifications`: an ask whose person has no stream open is recorded as
  a row of the `proposal` kind ("Actions waiting on you") in their notification history (and pushed to their
  devices), and the row is rewritten as the ask settles. The history, the push subscriptions and the VAPID
  pair are kept in `DataDirectory`; a plugin with no `DataDirectory` has no notifications. The anonymous
  `POST /push/actions/{handle}` redeems a button: Allow once lets the call go on as the person whose turn
  asked, Reject rejects it. Buttons post to `PublicBaseUrl` (the plugin's public address, prefix included);
  blank sends none. Options are `Push:Enabled`, `Subject` (the VAPID contact),
  `PresenceGraceSeconds` and `PollSeconds`. A plugin that puts its own authentication in front of the
  route group exempts `POST {prefix}/push/actions/*`.
- **Relays the person's event stream** as `GET /events`, with the plugin's own events added (an undo that has
  started to run) and the plugin's presence tracking fed by every stream it holds open.
- **Speaks and hears through the harness.** A turn that sets `speak` relays the harness's `audio.delta`
  frames to its client, and the plugin's `Speech(...)` declaration
  gives the profile its Kokoro voice and fixed vocabulary. `{prefix}/speech`, `/speech/wake`,
  `/speech/transcribe`, `/speech/scan` and `/speech/say` sit behind the plugin's own sign-in and relay to
  the harness; a transcription carries the terms an optional `ISpeechVocabulary`
  (`AddSpeechVocabulary<T>()`) supplies for that person, in the `X-Speech-Vocabulary` header, and a
  client cannot send terms of its own. `PluginSpeech` is the same surface for the plugin's own process,
  a Discord bot for one: capabilities, wake, transcribe (words, an empty string for a quiet room, null
  for a pass that did not happen), scan and say.
- **Relays attachments.** `{prefix}/attachments` uploads a file for the signed-in person, read to at most
  `AttachmentUploads.MaxBytes` (8 MB) and never past it, whatever the host's own request limit, and the harness decides what it is; a turn's
  `attachments` names the uploads, and an attachment reads back for its person, or for a reviewer the
  plugin's `IPluginReviewAccess` admits, as bytes that are `private, immutable` and `nosniff`.
- **Serves the routes its people call** (`docs/wire-contract.md`) under the prefix given to
  `MapAssistant`: the turn (streamed or buffered) and its attachments, cancel and reattach,
  conversations, memory, commands and the tool catalog, answers, changes, push, events and speech, and for a plugin whose
  people run tools of their own, the routes of a profile the client registers (`wire-contract.md` §13). Each resolves its caller with `IPluginPeople`,
  acts for that person's subject and answers a refusal as `{ error, code }`. Every route of the harness
  that the harness marks for a person (it publishes them when the profile is registered) is relayed with
  no code of the plugin's: the site's path is the harness's without `/people/{subject}`, the subject is the
  verified one, and a route the harness does not mark is `404`. A harness that cannot be
  used is `503 assistant-unavailable`. `MapAssistant` returns the route group, so the plugin adds its
  own conventions to it.
- **Offers the harness client** (`HarnessClient`, over the contract types, the key sent only as the
  bearer token) for anything else a plugin asks the harness, such as `CompleteAsync` for a tool that
  needs the model.

`tests/Agent.Plugin.Tests` is the package's suite and holds the reference plugin (a notebook with a tool that
writes, one that changes and one that asks, a skill and a live context block) on a test server, talking to a real
in-process harness over a scripted model.

The Discord half of a voice, listening in a voice channel and waking on a trigger word, is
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
