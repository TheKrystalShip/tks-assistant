# tks-assistant

The organization's assistant: one **harness** (`tks-assistant`) that every product's agent runs in, one **front
service** (`tks-assistant-front`) that every person's chat talks to, and the libraries they are built from. The
harness owns everything an assistant is apart from its domain: the turn loop, the model backends and their slots, the
base prompt, the conversations, memory, skills and the reply guards. A product is an **agent**: its prompt, skills
and tools are an MCP server of the product's own, which the harness reads and calls as the person. The front signs
people in, relays the chat wire to each product's site, and is the harness's only caller. Several projects, one
repository.

## Projects

| Project | What it is |
|---|---|
| `src/Harness` | The application: `tks-assistant`, the central assistant service. Ahead-of-time compiled; not a package. |
| `TheKrystalShip.Harness.Core` | The harness without a transport: turns, profiles, the base prompt, permission, tools, attachments and conversations, with no web framework. `LocalHarness` is what the routes do, called in process; `src/Harness` serves it over HTTP. Not a package. |
| `src/Front` | The application: `tks-assistant-front`, the service every person's chat talks to. It signs people in from the token they hold for a product's site, relays the wire contract and calls the harness. Ahead-of-time compiled; not a package. |
| `src/Acp` | The application: `tks-acp`, the harness's agent of the Agent Client Protocol on standard input and output, for a client that starts it on this machine. Ahead-of-time compiled; not a package. |
| `src/Harness.Native` | `libtksharness.so`: the core behind a C interface, ahead-of-time compiled, for an app's own process, with the model on the host's LiteRT-LM engine (`docs/native-interface.md`). `scripts/build-android.sh` builds it for Android. Not a package. |
| `TheKrystalShip.Llm` | The tool-calling agent loop over a local language model, the backend scheduler, and the conversation it keeps. |
| `TheKrystalShip.Agent.Contracts` | The contract types the harness, the front and an embedding app share: the profile an agent's definition is read into, the turn request, what the Agent Client Protocol says of a turn and of a person beside its own messages, the agents and the headers of their calls, with the source-generated JSON context all sides serialize them with. |
| `TheKrystalShip.Agent.Mcp.Core` | What an MCP server's tools are made of, with no web host and no person: the tool declarations and the source generator that turns them into server tools, the call's context, the wire records, and the caller a host supplies (`IToolHost`, `IToolCaller`). `LocalToolHost` and `LocalOwner` serve a stdio server's tools to the machine's own owner. |
| `TheKrystalShip.Agent.Mcp`, `TheKrystalShip.Agent.Mcp.Testing` | A product's agent server over the Model Context Protocol on ASP.NET Core, on `Agent.Mcp.Core`: bearer validation, the person as the caller, asks and questions as elicitations with sealed request state, events, and the conformance suite it passes. `AddAgentFiles<T>(mount, writable, description)` serves the agent's files from an `IAgentFiles` storage through hidden tools the harness's file tools call as the person. |
| `TheKrystalShip.Agent` | What an assistant needs around the loop: its text on disk, the checks a reply is held to, the review and skills an agent's profile drives, memory tools and the command catalog. |
| `TheKrystalShip.Discord.Voice` | Listening and speaking in a Discord voice channel. |

Libraries are consumed as versioned `PackageReference`s from the org feed
(`https://nuget.pkg.github.com/TheKrystalShip/index.json`, keyed `github`). Nothing here references a
sibling checkout, and nothing here knows what it is being used to talk about.

Two contracts:

- **`docs/harness-protocol.md`** is the contract between the harness and its caller: who reaches it, agents and the
  headers of their calls, the connection of the Agent Client Protocol, turns, permission and asks, changes, cancellation, what is told
  of a person, and the routes for all that can be read.
- **`docs/wire-contract.md`** is the contract the front serves to a page: the connection its conversations are held over
  (the Agent Client Protocol), what happens to the person and the voice session with them, and what it reads beside them: memory, the person's profile, commands, the saved
  approvals, notifications, speech and review.

## Deploying

The repository deploys three projects, each on the KGSM deploy template (`setup.sh` once, `deploy.sh`
after, no sudo); `deploy/README.md` indexes them.

- **The harness**, `tks-assistant` (`deploy/harness/`, `packaging/harness/`): `tks-assistant.service` on
  `127.0.0.1:8082`, the front's key and the model-server key.
- **The front service**, `tks-assistant-front` (`deploy/front/`): `tks-assistant-front.service` on
  `127.0.0.1:8083` behind nginx at its public name, its settings file and its state directory.
- **The model server**, `tks-model-server` (`deploy/model-server/`, `packaging/model-server/`):
  llama.cpp holding the chat model the harness answers every assistant turn with, on loopback with one
  key per client, loaded at boot and stopped only while the harness lends the card, one slot per assistant's prompt family. `deploy/model-server/README.md` holds its flags, the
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
  cycle reaches five laps or a tool fails eight times; they are off for a turn a person attends. There, a call that would come out the same for the fifth time is not run
  either, and the model is asked once more with its tools off.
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
  OpenCode's marker: `[showing lines 1-N of M; read on with read, path "/conversation/results/tc_0", offset N+1]`.
  Every result of the conversation is a file of the results mount, `/conversation/results/<call_id>`, which `read`
  pages through from a line; the loop answers that mount itself from the results of the running turn it holds whole
  and then the conversation's recorded ones. Every call the model makes is named `tc_N` by the loop, an id the model
  copies right. The stream and the record carry the result whole.
- **The file tools.** `read`, `write`, `edit`, `grep` and `glob` (`TheKrystalShip.Llm.Files.FileTools`) take the shapes
  the open harnesses share: `read` answers `<path> (lines a-b of n)` and `N: text` lines inside the quoting of outside
  text, ending `[More lines: continue with offset=N]` when more follows, and lists a folder with a `/` after each
  folder and each file's size; `grep` answers grep's `path:N:text`, `path-N-text` and `--`; `glob` one path per line,
  newest first, or `No files found under` the mounts it searched; `edit` replaces `old_string` where it appears exactly once, or everywhere with
  `replace_all`. They read a space of mounts (`IFileMount`), a path resolving to the mount with the longest matching
  prefix: `/` lists the mounts, and a path outside every one fails naming them. One formatter (`FileShape`) writes every
  answer, and a mount's notes follow it. A host supplies its mounts on the turn (`AgentTurn.Files`, an
  `IFileToolHost`), beside the results mount the loop answers; `TextMount` is a read-only mount over text the process
  holds. A change hands its mount the file before and after, the version read, and the ask with its diff; the mount
  asks, writes if the file is still that version, and answers the undo.
- **A todo list, OpenCode's.** `todowrite` (`TodoWriteTool`) takes the whole list on every call, each item
  `pending`, `in_progress`, `completed` or `cancelled`; the loop answers it with OpenCode's summary and the list
  as the call's card, and the conversation's list is the one its newest successful call sent. When a summary
  has folded that call, the unfinished items are shown beside the next message under Hermes's header.
- **Stop gates, Hermes's.** When the model stops calling tools, a todo list with items unfinished sends it back
  (`LlmAgentOptions.TodoStopNote`, at most `TodoStopNudges` times), then the reply review. A gate that fires keeps the reply the model stopped on as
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
  top-p, top-k, tool choice, a token cap, a llama.cpp slot). An unset field leaves the model
  profile's value standing, and one the profile leaves unset is the server's own.
- **A choice of model.** `Llm:Choices` names models beside `Llm:Model`, each with its family and variant, for a llama-server that
  is a router. `ModelProfileSource` holds them and the one in use; a class that keeps something it learned of a model keeps it by
  the model. `ModelSwitch` stands before `IBackendPresence` and changes the one in use while nothing is asked of the server
  (`kgsm-docs/systems/assistant/harness.md`, "A choice of model").
- **The model profile.** `Llm:Family` and `Llm:Variant` declare the model the server runs, and
  `ModelProfileSource` resolves them once, at startup, into the values everything that varies by model
  reads: what people call the model, the base prompt, sampling, and how the backend renders the family (its dialect: the schema
  projection, the template variable that switches reasoning, the tokens barred without reasoning, the
  markers that identify its template). Each value is the first set of `Llm:Profile`, the variant, the
  family and the generic profile; the model's name is never read. A family that is not registered, or a
  variant it does not have, runs the generic profile and says so. `ModelIdentity` checks the served
  model against the declaration (llama.cpp renders a probe through its template, at start and again
  when it serves another model) and reports what the backend cannot carry. The families, the reasons
  for this shape and its rules are on the Harness Model Layers page, the authority for it
  (https://claude.ai/artifact/RgJz4sbKqbSdiAyY9dgQNd).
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
- **Conversations belong to an agent.** A conversation is the pair (agent, conversation id):
  every store call names the agent it acts for, and the same id under two agents is two
  conversations. `AgentTurn.Plugin` says whose a turn is.
- **Memory belongs to a person and an agent.** `SqliteMemoryStore` keys an entry by an opaque subject string, the
  agent that wrote it and its key. An agent reads only the entries its own id wrote, and the same key under two agents
  is two entries. Nothing caps how many a person holds or how long one is, and forgetting erases what a key ever
  said. The search of them is the host's index (`IMemoryIndex`), which is told of every write in the write's own transaction.
- **What a person set about themselves.** `SqlitePersonStore` keeps a person's profile fields (one value or a
  list of entries per key), append-only and latest-wins per key, in the same file. What a field means is the
  host's.
- **A preamble.** `AgentTurn.Preamble` is a system message between the system prompt and the history, never
  recorded; a summary of the history replaces what follows the leading system messages and leaves them standing.
- **The stores' file carries a schema version** (`PRAGMA user_version`). A file of the versions `StoreSchema`
  knows how to bring forward is, each step in one transaction that only appends. Any other is refused with an error that
  names it and is left unmodified.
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
- **A server another harness uses too.** `Llm:Scheduler:LastSlotAlone` keeps this one to the last slot.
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
    "Family": "gemma4",
    "Variant": "12b",
    "Profile": { "TopK": 64 },
    "Scheduler": { "MaxQueuePerSlot": 8, "Concurrency": 1 }
  }
}
```

A tool schema goes out through the schema projection the profile's dialect names (`ISchemaProjection`,
registered by name). `passthrough` sends schemas as the agent declared them. `gemma4-native` writes them in
the part of JSON Schema Gemma 4's template renders: a type list of one type and null becomes that type with
`nullable: true`, an enum loses its null entry, an `anyOf` or `oneOf` of one schema and null becomes that
schema, nullable, and a non-null default, bounds, `pattern` and `format` become sentences at the end of the
description. A host selects one with `Llm:Profile:<backend>:SchemaProjection` and registers its own beside
them. Calls are always validated against the declared schema.

### The context budget

A slot holds `-c / -np` tokens, read from the server, and the system prompt, the tool catalog, the
replayed history and a few tool outputs fill it. Every threshold below is a share of that window, so a
larger slot raises them all. `ContextFitter` decides before
each request whether the request fits and, when it does not, what to drop.

- **The count.** A backend that can tokenize its prompt supplies an `ILlmTokenCounter`, and the fitter decides
  from the tokens the model reads exactly: llama.cpp's counter renders the request through the server's
  `POST /apply-template`, so the chat template, the tool definitions and the reasoning variable are the
  model's own, and counts the text with `POST /tokenize`. Each message's tokens are the difference of two
  neighbouring prefixes of the request, never a message tokenized apart. A count is cached under a hash of the
  prefix and the server's restart epoch, so a conversation that grew costs the counting of what is new and a
  replayed history costs nothing. LiteRT-LM's counter (`LiteRtLmTokenCounter`) asks the engine to render the
  prompt (`ILiteRtLmEngine.RenderAsync`: the engine opens a scratch conversation the way it opens one from the
  request, and renders what it would prefill for the last message) and counts the text with the tokenizer
  read out of the model file itself (`LiteRtLmTokenizer`, a dependency-free SentencePiece encoder), plus the
  start token the model declares. A tool is the instruction rendered with and without it; a tokenizer the
  encoder does not reproduce exactly is refused, and the count is unavailable. After every model call the
  count of the request just sent is compared with the prompt tokens the backend reported, and a warning gives
  both figures when they differ; LiteRT-LM reports `LlmUsage.Verbatim` false for a request it answered from a
  conversation it kept, which reads what it holds (an earlier message's reminder, no newline after a finished
  reply), and that request is not compared. A backend with no
  counter (Ollama, for one) is estimated instead: a request's tokens are its characters divided
  by a ratio learned per prompt family (`TokenCalibration`), which the first reported prompt size replaces
  the default of 3.0 characters per token with and later ones move. Each family's ratio is kept in the
  conversation database (`ICalibrationStore`), tagged with the configured `Llm:Model`, and read back on
  start; a ratio learned for another model is not read. An image counts apart from the text, at what the
  backend says one costs (`ILlmImageInput`; llama.cpp's is measured once each time the server restarts). The
  budget is the slot's window less a reserve
  for the reply (`ReserveFraction`, 15 percent). One model step is asked to write no more than
  `StepFraction` of the window (25 percent), reasoning included, so a reply that never stops ends at
  that many tokens and not at a full context.
- **Three checks.** Before the turn's first request, before every request that follows a tool round,
  and once when the backend refuses a request as too large (a 400 `exceed_context_size_error`,
  `ContextExceededException`): the context is reduced as far as the stages allow and that request is
  sent once more; a second refusal ends the turn with an error. LiteRT-LM's refusal is read out of the words it fails with
  (`LiteRtLmRefusal`). The refusal's own `n_prompt_tokens`
  is checked against the count, or calibrates the estimate of a backend that cannot count.
- **Stage 1, no model call: Hermes Agent's prune.** A tool result of `DuplicateMinChars` (200) or
  more that a newer result repeats byte for byte stands as `[Duplicate tool output — same content as a
  more recent call]`. Then results older than the newest `ProtectLastMessages` (20) messages are
  replaced, oldest first, with Hermes's one-line account of the call, `[tool] k=v k=v (N chars
  result; read it again with read, path "/conversation/results/tc_3")`, until the request is down to a mark,
  `ClearToFraction` of the budget (60 percent), so that one clearing makes room for many steps; `read` of that path
  reads the recorded result from the store. Then the replayed history's images give
  way, oldest first, each standing as a line that names it. The running turn's images stay, and so do a
  skill's body and a result a skill was loaded with; a question and the account of a picture are never cleared. A model that
  reads no images is sent none.
- **What was cleared stays cleared.** The fitter writes what it took out as an entry of the conversation
  (`IConversationStore.AppendClearedAsync`: each result by its call id, its length and the text that stands for it, whether it
  was cleared or gave way to leave room for a reply, and the attachments no longer shown), and every replay leaves it out in the same words, a turn that is resumed and a branch
  included, so a turn's request begins with the text of the one before it. It holds until the next checkpoint, whose tail
  replays whole; the running turn's own results are written again after a checkpoint made in its middle. A rewind takes back
  what was cleared in the turns it takes back. A result cut to fit stands as a part of its text, so rewriting the result, as
  forgetting a memory does, takes that out too. A warm-up fits the conversation without writing anything down. With `ClearToFraction` at 1 nothing is kept and clearing stops at the budget.
- **Stage 2, a checkpoint.** If clearing is not enough, the replayed history is folded into a
  summary by a request of its own: a short system prompt that forbids continuing the conversation, no
  tools, the previous summary alongside the turns to fold in (so a checkpoint updates the last one),
  on the conversation's own family and slot. A verbatim tail of whole turns, at most `TailFraction` of
  the window (a fifth), stays behind the summary, so a tool call is never parted from its result. The
  turn in progress is never summarized.
- **Room for a reply.** A request that still leaves the reply less than `LeastReplyFraction` of the window (5 percent), or that
  the backend refused, cannot be answered, so what the stages keep gives way as far as it must: the history's results inside
  the protected tail, then the history's skills; the results of the running turn's earlier rounds, then their skills; the
  skill loaded last, unless the newest round answered with it; and last the newest results, cut to one length from the longest
  down with the line to read on from. A result stands as its one-line account. A skill gives way whole and never in part, and a
  line in its place names the call that loads it again (`SkillText`); a skill loaded beside a reading gives way before the
  reading is cut. In a small window the prompt and the tools can
  take more than the budget by themselves, and this is what makes room there. What the running turn holds gives way only
  when the request was counted or refused, never for an estimate.
  The tail behind a summary is then no longer than what is left beside the prompt, the tools and the turn. A result that stands
  shorter carries the length it had (`LlmMessage.WholeLength`), so a backend that keeps a conversation open opens it again
  when it holds a longer text.
- **A skill that gave way is not loaded.** The host is told of the messages after each fit, and at the start of a turn that replays cleared ones
  (`AgentTurn.RoomMade`), so `skill`
  answers with the whole text again and not with "already loaded above", whether the text gave way or a summary folded it. A
  change of a skill an earlier turn loaded is held back again until its steps are read; a reading runs without them, since the
  room is for what it reads. The loop guard takes the first load after a skill gave way for no repeat.
- **A skill asked for twice stays by its tools.** A small model loads a skill again before it calls a tool of it, and the
  second answer lists the tools once more. The first text then gives way before anything else does, to one line, and the
  second answer stands for the skill, opening with that it is loaded (`SkillText.ToolsAlone`). A further load is answered
  with the same words, so the loop guard sees the repeat and closes the turn.
- **A window that fills while the model writes** cuts the reply there (`FinishReasons.Window`). LiteRT-LM ends such a reply as
  it ends any other, so its client reads the cut out of the engine's counts, as it does a reply that reached the most a step
  may write. Room is made as for a refused request and the reply goes on; when there is none to make, it stands as far as it
  goes, with `LlmAgentOptions.WindowFullNote` under it. A message no room can be made for ends its turn in one sentence
  (`ContextExceededException`): that the message is too long, when a new conversation would not hold it either
  (`ContextFitter.MessageTooLongAsync`), or else that the conversation no longer fits. It replays as its beginning
  (`ModelContextProjection`), so that the conversation goes on after it.
- **The summary** has OpenCode's headings (Objective, Requirements, Decisions, Work State, Next Move, Relevant Records,
  Important Context) under words that say by kind what to keep: names, numbers, decisions with their reasons and what was turned
  down, corrections, actions, what is open. Its request has OpenCode's update prompt when a previous summary is given, with its
  rewrite of a checkpoint in an earlier format, and its nudge, sent once, when a reply leaves the headings out. A request that fails is tried once more, its turns in
  requests that each carry at most half as much. Relevant Records stands where OpenCode
  lists files. It replays behind a lead-in saying it is background, the latest user message is what to
  answer, and the tools are still available.
- **Prepared ahead.** Unless `PrepareAhead` is off (as for a backend that holds one conversation, which a
  background request would replace), a turn that ends within `PrepareLeadFraction` (a fifth) of the window of its
  budget has the conversation's next summary written in the background, once while the one held still fits
  (`IConversationCompactor.PrepareAsync`), and the compaction that comes due swaps it in with every turn
  after the folded ones kept verbatim, when they fit `PreparedTailFraction` (two fifths) of the window
  and the conversation still replays the checkpoint the summary was written from; otherwise the summary
  is written afresh. OpenCode's background summary.
- **What a summary forgets** is measured by [`tools/summary-check`](tools/summary-check/README.md), which also tries another
  wording for what it keeps.
- **Still over.** A turn whose request stays over its budget with everything cleared and folded is logged once, with how
  many of the messages are its own, which are never folded.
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

Everything in `AgentTurn` is policy, and all of it is the host's (the harness, for an agent's turn):

| Field | What it is for |
|---|---|
| `Plugin` | Whose conversation this is. Required. |
| `PromptFamily` | The key naming this turn's prompt, which decides the slot it runs on. |
| `SystemPrompt` | The standing instructions. Rendered ahead of the tool catalog, so it should change only when the instructions do. |
| `Tools` | The tools offered this turn. The set is the whitelist. |
| `Reminder` | What is true right now, appended to the latest user message after a blank line. The turn's record keeps it beside the prompt, and the history replays the prompt with it. |
| `Dispatcher` | Runs this turn's calls in place of the registered dispatcher, for a host whose tools are reached through the turn itself. |
| `Files` | Runs this turn's file tools over the host's mounts, beside the conversation's tool results the loop holds and hands it. |
| `Hooks` | Code that runs at fixed points of the turn (`ITurnHook`): before a call, which it may hold or refuse; after one, where it may add a note; and before the end, where it accepts the reply, appends to it, or sends the turn back, at most `MaxSendBacks` times. `ReplyReviewHook` makes a hook of a review of the reply. |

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
| `Replies` | The checks a reply is held to before a turn ends on it, `ReplyGuard`, which composes them into the review a `ReplyReviewHook` holds the reply to, and `MeasuringToolDispatcher`, which feeds every tool result to the figures check. |
| `Profiles` | `ProfileValidator` and `ProfileReplyReview`: an agent's profile checked, and turned into the reply review of a turn. |
| `Skills` | `SkillCatalog`, the `<available_skills>` prompt block, and `SkillTools`, the base tool `skill`. |
| `Memory` | `MemoryTools`: `remember` and `forget`, lines of free text over the loop's memory store, for a host to compose into its dispatcher, and `MemoryOwner`, the ambient owner a turn's memory belongs to. |
| `Commands` | `ChatCommandCatalog`: the commands a deployment answers to, filtered to what a caller holds, and `BaselineCommands`, the ones every assistant offers. |

### Memory is offered, never imposed

`MemoryTools` implements the two capabilities `memory.write` and `memory.forget`: a line of free text saved, with
the day it was saved, and a line removed by words it holds or by its key. Nothing is dropped to make room.
None of them takes an owner: the host opens `MemoryOwner.BeginTurn` with the owner of the
conversation the turn runs in, in the flow the dispatcher runs on, and every call outside such a scope
refuses. Whether a model is handed them at all is its catalog's to say, and what they are called
there is passed to each call, so a refusal pointing at another of them names it the way the model
knows it. `MemoryTools` is built for an agent, which it records on every line it writes, and reads only the lines that agent wrote.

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
- **`UnmadeChangeClaim`**: a reply that says a change was made in a turn whose every change failed or was refused, or
  that says one was made just now in a turn that tried none, or that the assistant made one in a conversation that holds
  none. Sent back once, then corrected. When every change was
  turned away before it ran (`ToolOutput.TurnedAway`), nothing failed and nobody said no, so the model is told to do it now.
- **`UnreadResults`** — a reply that says the answer was not found while the turn's latest web search
  pointed at a page of results it did not read. Sent back once with the call that reads it; never corrected.
  The search's page opening and its pointer to the next page are worded there, beside the check.
- **`DeferredLook`** — a reply that stops on a promise or an offer to look something up, or to do the work, in a
  turn where no tool ran, when the assistant has the tools to look. Sent back up to twice to make the calls; never corrected.

`ReplyGuard.Review` gives each check one second attempt, taking the rejected reply back, and then a
correction appended to the reply (none for the deferred look and the unread results, whose second reply stands).

```csharp
using var given = MeasuredValues.BeginTurn(prompt, systemPrompt, context);
var turn = new AgentTurn
{
    // ...
    Hooks = [new ReplyReviewHook(ReplyGuard.Review([ReplyChecks.DeferredLook(), ReplyChecks.FabricatedFigures()]))],
};
```

### An agent's profile drives the turn

The harness reads each agent's definition from its MCP server and builds a static **profile**
(`TheKrystalShip.Agent.Contracts.PluginProfile`) from it; an app that embeds the harness registers one in process.
The turn derives the rest from the profile. Its JSON, camelCase, unknown fields ignored and every field optional but
the names:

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
  "mount": { "path": "/servers", "writable": true, "description": "every server's files, /servers/<server>/<path>" },
  "skills": [
    { "name": "backups", "description": "How backups are taken and restored.", "body": "...", "references": { "restore.md": "..." } }
  ],
  "guards": { "fabricatedFigures": true }
}
```

- **`ProfileValidator`** returns every problem, each naming the tool or skill at fault.
- **`ProfileReplyReview`** builds the review of a turn's reply: the figures check over `MeasuredValues`, by `guards` (fed by
  wrapping the dispatcher in `MeasuringToolDispatcher`), and the unmade-change check for an agent with the person's memory,
  a `write` or `reversible` tool or a writable mount.
- **`mount`** is where the agent's own files stand among the file tools' mounts, read and changed through the hidden
  storage tools its server answers (`files_read`, `files_content`, `files_write`, `files_glob`, `files_grep`).
- **Skills** follow [agentskills.io](https://agentskills.io/specification). `SkillCatalog.Render`
  puts names and descriptions in the prompt; `SkillTools` is `skill(name, file?)`, which returns a
  body into the conversation, where it replays verbatim until a compaction checkpoint, and answers a
  repeat load with a stub that names the skill's tools and how to call them.

`PluginProfile.ContentHash()` identifies a profile by content, stable across property order and
whitespace.

## The harness

`src/Harness` builds `tks-assistant`: an ASP.NET Core minimal-API application, compiled ahead of time,
with source-generated JSON and options binding throughout. It listens on `127.0.0.1:8082` by default
(`Harness:Listen`). Its state is one SQLite file, `assistant.db` in the state directory of the account it runs as
(`$XDG_STATE_HOME/tks-assistant`, `~/.local/state/tks-assistant` when that is unset, `%LOCALAPPDATA%\tks-assistant` on
Windows), unless `Conversation:DatabasePath` names another. It reaches the speech daemon, the image daemon and the
card's broker at the sockets the host names (`Speech:SocketPath`, `Images:SocketPath`, `Card:SocketPath`), and runs
without each it is given none of. It is a transport over `TheKrystalShip.Harness.Core` (`src/Harness.Core`), which holds
everything below but the routes, the agents' headers, status, the image sweep, the backend watch and the speech and
image daemons' clients; the core registers with `AddHarnessCore` and references no web framework, so a host
without HTTP embeds it. Every route answers through `LocalHarness`, the same calls a host makes
in process, and maps each refusal's code to its status. The harness holds:

- **The loop and the backends.** `TheKrystalShip.Llm`'s streaming loop over its scheduler: one slot per
  profile's prompt family, warm-up on registration and after a backend restart (a timer asks the
  backend whether it restarted, `Harness:BackendCheckInterval`, and one that does not answer several times a
  second), the pre-flight context budget.
- **Another company's agent in the model's place,** on a host that names one (`src/Harness.Outside`). `Harness:Outside:Vendor` is `claude-code`; `Program`
  and `Arguments` start what speaks the Agent Client Protocol for it, `Runtime` names Claude Code itself, and `Model` one of its models. It answers one
  person, on their own account, with the harness's instructions and tools and none of its own, and no language model is loaded.
- **The agents.** `Assistant:Agents:<id>` names an agent's display name and how its MCP server is reached: at its address
  over Streamable HTTP (`Url`), with the headers its calls carry, or as a program the harness starts as its child and
  speaks to over stdio (`Command`, `Arguments`, `Environment`, `WorkingDirectory`), started again after it exits and
  given none of the harness's own settings. The harness reads each server's definition (instructions, tools, skills), builds the profile, and reads
  it again when its time to live runs out. A profile is keyed by agent id and content hash; a hidden tool is never
  offered to the model. `GET /agents` lists them.
- **The headers of a call.** An agent's calls carry its configured headers (`Assistant:Agents:<id>:Headers`), and,
  for an agent with a header source (`HeaderSource`), the headers the source answers for each call, kept until shortly
  before they stop holding. A source may refuse a person; a lasting refusal holds their work nobody watches until the
  source says their access is back (`POST /people/{subject}/resume`). The products' front is their source.
- **The prompt.** The model profile's base prompt from the prompts directory beside the binary (one
  file per exact model, `base.<family>-<variant>.md`, and `base.generic.md`), the agent's appendix and
  the agent's skills catalog, the same bytes every turn.
- **The turns.** One at a time per conversation, each with a numbered, bounded log that the front
  reattaches to and replays. A tool call is an MCP call that carries the conversation and whether anyone is
  watching; a permission ask is an elicitation the permission engine answers.
- **Its own work.** Queued input, monitors' wakes and unfinished turns are started by the harness as the person, and a
  monitor's polls run as the person, with no model (`docs/harness-protocol.md` §5.8).
- **The reply guards.** The unmade-change check, the unbacked follow-up while `monitor` is offered, the deferred look and the
  fabricated figures (`docs/harness-protocol.md` §3.1); a host turns the deferred-look check off with
  `Harness:DeferredLookCheck`.
- **Permission, after OpenCode** (kgsm-docs decisions 0110 and 0114). Rules of a permission, a pattern and
  an action, from the profile, the person's saved approvals and, for a turn nobody is attached to, the unattended
  set: deny first, then the last match, and no match asks. An ask the rules leave to the person is sent as
  `permission.asked`, the call waits with its timeout stopped, and the person's `once`, `always` (saved as an entry
  of `approval_entries`) or `reject` reaches the call as `permission.replied`. The model reads OpenCode's words for
  a denial and a rejection, and a rejection without feedback ends the turn. A conversation that has read a memory entry
  whole asks before each `web_search` and `webfetch`, showing the query or the address (`MemoryReads`).
- **Changes.** A reversible tool's result names its undo call. The harness stores it with the recorded call, sends
  the change with the turn, and runs the undo over MCP as the person when they decide
  (`_thekrystalship.com/change/decide`), recording how it ended (kept, undone,
  failed).
- **The file space.** `read`, `write`, `edit`, `grep` and `glob` read the person's attachments
  (`/conversation/attachments`), the conversation's tool results (`/conversation/results`), the agent's skills
  (`/skills`) and the agent's own mount, which its definition declares and its server answers through hidden storage
  tools as the person (`FileSpace`, `AgentFilesMount`). A `write` or `edit` on a writable mount reads the file, makes
  the change, asks through the permission engine with the diff, writes with the version it read, and keeps the change
  with its undo, the earlier text written back.
- **What happens to a person.** Every surface that follows a person is told of each conversation-level
  change of theirs under the agent (started, updated, deleted, a change made or settled, an ask waiting or answered), so one person's surfaces stay in step.
- **Conversations** in the SQLite file `Conversation:DatabasePath` names, filed under the agent and
  the person (the tks-auth subject the front names), so the front lists, reads, hides, rates and compacts
  its people's conversations by subject.
- **Attachments**, pictures, text files and PDFs a person sends with a message, uploaded before the turn
  that names them and kept in the same database for as long as that turn's record. A picture is a PNG
  or a JPEG with what the camera wrote beside it taken out; a text file is UTF-8, within a token cap a
  message's files share; a PDF is kept as it came and read as its text with PdfPig, its first pages while they fit
  in what the text files leave of that cap. The model reads a file or a PDF's text as a fenced block before the
  prompt and a picture beside it (`docs/harness-protocol.md` §9.4).
- **Memory**, one set per person and agent. The model saves and removes lines with `remember` and `forget`
  and reads its agent's in the `<memory>` block before the conversation, within a share of the slot's window.
  The person's profile fields stand in `<person>`: the core fields are shared by every agent, an agent's own
  are read by that agent alone, and the chat's settings set them.
- **Base tools** the harness runs itself, in the standard names and shapes of the open harnesses, described tersely
  by what they do: the memory tools, `webfetch` (http and https text only, never a private or loopback address, with
  byte and time caps; a long page is cut after its first lines, and `read` reaches the rest), `web_search` (through the ordered
  providers of `WebSearch:Providers`, Tavily by key and SearXNG by address, each the next one's fallback and each
  under its own daily budget that survives a restart; offered while one is usable),
  `generate_image` and `view_image` (offered with `Images:SocketPath`, and `generate_image` only on a turn whose
  `mayDraw` the front set), `tool_search`, which returns the full definitions of a profile's deferred tools (declared
  from the first request while they fit `Llm:Tools:DeclareDeferredShare` of the window; the first call of one a skill
  lists loads that skill, a reading running at once and a change held back until it is called again), `skill`,
  and `tool_call`, which calls the deferred tools past that share, where the requests leave them out, and `monitor`, the one tool that brings the assistant back later: it watches a call
  of a read tool, an event type of the agent or a time.
- **The base commands** (`help`, `new`, `compact`, `memory`, `think`) the front relays.
- **Speech**, as the speech daemon's one client over its unix socket (`Speech:SocketPath`,
  `Speech:Enabled`). A turn with `speak` is read aloud sentence by sentence as `audio.delta` frames, the
  final frame held until the last sentence is out; five routes (`/speech`, `/speech/wake`,
  `/speech/transcribe`, `/speech/scan`, `/speech/say`) hear and say. Every path answers with an absence,
  never an exception, on a host without a daemon, a model or a card.
- **Pictures**, as the image daemon's one client over its unix socket (`Images:SocketPath`, set by the
  service unit; `Images:Enabled`). The `generate_image` tool draws one picture from a prompt, a preset, an
  aspect and a seed, the `view_image` tool shows the model a picture it drew, and the person's form submits the
  same job on `POST /people/{subject}/images`. A picture is kept with its conversation, undecided until the
  person keeps or discards it, and an undecided one is removed after `Images:UndecidedRetention`. Progress is
  `image.*` frames. `docs/harness-protocol.md` §13.
- **Metering.** A `step.ended` frame closes every model request with its prompt, cached and
  completion tokens, accumulated per agent; `GET /status` reports the backend, the slots, each
  profile's warmth and the prefix reuse ratio of each agent.

Its routes, at a high level:

| Route | Purpose |
|---|---|
| `GET /health` | open |
| `GET /status` | backend, scheduler, profiles, per-agent usage and the speech daemon |
| `GET /agents` | the agents, with the profile each runs under now |
| `POST /people/{subject}/resume` | an agent's header source says a person's access is back |
| `GET /acp` | a websocket: messages, turns, asks, decisions, what happens to a person and the voice session, by the Agent Client Protocol |
| `POST /halt` | stop everything the agent does |
| `/people/{subject}/conversations[/{id}[/branches, /compact, /turns/{recordId}/feedback]]` | a person's conversations |
| `/people/{subject}/memories[/{key}]` and `GET /memories/limits` | a person's memories |
| `/knowledge[/drafts, /{key}, /write-ups/{id}[/confirm]]` | the agent's knowledge, no person's |
| `/people/{subject}/profile[/{key}]` | the person's profile fields |
| `POST /people/{subject}/attachments`, `GET /people/{subject}/conversations/{id}/attachments/{attachmentId}` and `GET /attachments/limits` | the files a person attaches to a message |
| `/people/{subject}/images[/presets]`, `/people/{subject}/conversations/{id}/images[/{imageId}[/keep, /discard]]` | the pictures a person draws, keeps and discards |
| `/review/...` | an agent's conversations across people |
| `GET /commands` and `POST /commands/{name}` | the base commands |
| `GET /speech`, `POST /speech/wake`, `/speech/transcribe`, `/speech/scan`, `/speech/say` | speech |

No route takes a key. The harness answers programs on its own machine, on loopback or on a unix socket
(`Harness:Listen`, `unix:<path>`), and refuses every request from a page in a browser (one carrying `Origin` or `Sec-Fetch-Site`,
or naming a host beyond loopback). Every route but `/health` and the harness's own lists names the agent in `X-Assistant-Agent`,
and acts for whichever person the request names: who a person is, and what they may do, is the caller's.
`docs/harness-protocol.md` holds the routes, frames, timeouts, idempotency and replay in full, and
`docs/harness-openapi.json` is its OpenAPI document, generated by `tests/Harness.Tests` from the routes
and the contract types and checked against the committed copy
(`TKS_UPDATE_OPENAPI=1 dotnet test tests/Harness.Tests` regenerates it).

```bash
dotnet run --project src/Harness                      # listens on 127.0.0.1:8082
dotnet publish src/Harness -c Release -r linux-x64    # the ahead-of-time binary, prompts beside it
```

## The front service

`src/Front` builds `tks-assistant-front`: an ASP.NET Core minimal-API application, compiled ahead of time, that
every person's chat calls at an origin of its own (`Front:Listen`, `127.0.0.1:8083` by default, behind nginx). It
serves the routes of `docs/wire-contract.md`, and reaches the harness on this machine (`Front:Harness:Address`).

- **Sign-in.** A request carries the person's access token for a product's site as a bearer. The front exchanges it
  at the identity provider (RFC 8693, as the `assistant` application's confidential client) for an `assistant` token
  of the same person, remembers the answer by a hash of the site's token until the earlier of the two expires, and
  never logs or stores a token. The provider names the audience the site's token carried; `Front:Agents:<id>:Audience`
  maps it to the agent, and that agent is the only one the request reaches, whatever the page sends. It goes to the
  harness as `X-Assistant-Agent`.
- **The grant.** The front holds one standing grant per person, as the `assistant` application's confidential client,
  started from the person's `assistant` token the first time it sees them, whenever it has ended, and when it has gone
  unused for `Front:GrantRenewAfter`. It is kept at mode 0600 (`Front:GrantsPath`, in `Front:DataDirectory` by
  default) and never logged; starting, renewing and trading it run one at a time per person. Starting one tells the
  harness the person's access is back at every agent.
- **The header source.** The front is the header source of the products' agents, on a unix socket of its own
  (`Front:HeaderSource:Listen`) that the reverse proxy never reaches. A call that acts for nobody carries the assistant's
  own token for the product's audience; a call as a person carries the product token their grant is traded for. A person
  whose grant has ended is refused `grant-ended`, and one who no longer holds the product `not-entitled`, both lasting.
- **The page.** `Front:PageDirectory` names a directory the front serves at its own address, `index.html` for `/`: the
  chat page of `page/` (Krystal's chat, holding no sign-in), which a front that signs nobody in opens to an agent whose
  `Origin` is the front's own address. A path that is no file goes on to the routes.
- **Signing nobody in.** A front with no identity provider (`Front:Auth:Address` empty) serves one person,
  `Front:Person:Subject` (`local` by default) under `Front:Person:DisplayName` (the account's name by default), who holds
  every action below. A request opens the agent whose `Origin` it comes from, a same-origin read of the front's own
  page (which carries no `Origin`) the agent whose `Origin` is the front's address, and one from a program, with
  neither, the front's only agent. It listens on loopback alone, and refuses `403 not-local` every request that names a
  host beyond loopback, comes from an origin that is no agent's, or comes from another site's page with no `Origin`
  (`Sec-Fetch-Site`). It takes nothing of identity: a secret, an agent's audience or application, or a header source
  stops it at start-up, so a front that loses its provider's address does not serve everyone as one person.
- **Actions.** Review of other people's conversations needs `<application>:assistant.review` in the site's token;
  drawing needs `assistant:images` in the `assistant` token, and a turn tells the harness (`mayDraw`).
- **Relay.** A page's conversations are held over `/acp`, whose messages the front carries to the harness and does not
  read (`src/Front/Relay/AcpLinks.cs`). Every other route of the contract is a relay of the harness's route for the signed-in
  person and agent: conversations, memory, the person's profile, commands, uploads, pictures, speech and review.
- **CORS.** Each agent's `Origin` is allowed, with `Authorization`, `Content-Type`, `X-Time-Zone`,
  `X-Assistant-Origin`, `Accept` and `X-Speech-Vocabulary`; no cookie is read and no credentialed request is allowed.
- **Presence and push.** The front follows each person at the harness, per agent, for as long as it has
  seen them within `Front:WatchRetention` (the people followed are kept in `Front:DataDirectory`). A person is present
  at an agent while a page of theirs has its connection open there, and for `Front:Push:PresenceGraceSeconds` after.
  The harness keeps what it owes a person; the front reads what is due and, for a person away at that moment, an ask
  waiting on them and a turn that ended become notifications
  (`TheKrystalShip.Notifications`) and pushes to their devices, an ask with Allow once and Reject buttons that answer
  it at the harness as the person. A person present when a notice is due saw it, and it is never pushed later. An answer
  sent from a site's chat records `Front:Agents:<id>:SiteName` as its source, and one from a button "a notification".
  A notification opens the conversation at `Front:Agents:<id>:ConversationPath` on
  the product's site.

```bash
dotnet run --project src/Front                                  # listens on 127.0.0.1:8083
dotnet publish src/Front -c Release -r linux-x64                # the ahead-of-time binary
dotnet test tests/Front.Tests                                   # the front's suite, with the harness in process
```

The settings are the `Front` section; `deploy/front/tks-assistant-front.env.example` documents every key.

## The Agent Client Protocol

`src/Harness.Core/Acp` is the harness as an agent of the Agent Client Protocol, version 2, on the core's own events. `LocalHarness.OpenAcp` opens it for one client of one
person, and whoever carries the messages has one of three ways to it: the harness's socket (`GET /acp`, `docs/harness-protocol.md` §5.12), the native library (`acp.*`,
`docs/native-interface.md`), and in process. The front signs a page in and passes its messages on (`src/Front/Relay/AcpLinks.cs`), and `tks-acp` (`src/Acp`) does it for a client
that starts a program and speaks on its standard input and output. Who may open the harness's socket may use it.

```bash
tks-acp --agent <id> --person <subject> [--name <name>] [--harness <address>]

dotnet publish src/Acp -c Release -r linux-x64                  # the ahead-of-time binary
dotnet test tests/Acp.Tests                                     # the agents, on a harness the tests play
tools/suite/alone.sh tools/acp-check/check.sh                   # the protocol's own test kit, on a harness of the run's own
(cd tools/acp-check && npm install) && node tools/acp-check/chat.mjs -- tks-acp --agent <id> --person <subject>
```

The last line is a chat in the terminal on the protocol's own library, which talks to any agent of that version.

- **`Connection`** is the protocol's requests and answers. What a client is told waits in it until whoever carries the messages takes it.
- **`Agent`** is what both kinds of client have: how a message is taken and refused, and naming and deleting a conversation. A failure is that request's error and never the
  harness's end.
- **`AcpAgent`** answers any client. It offers sessions and nothing else: a tool server or a system prompt is refused. A `Session` is one conversation, whose turns are
  shown one after another, so one that another surface or the harness began is shown as one the client asked for. `ShownTurn` turns a turn, running or of the history, into updates.
- **`SurfaceAgent`** answers our own surfaces. It tells a turn whole (`SurfaceTurn`), with what the protocol has no word for in `_meta` (`Meta`), and replays no history.
- **`PersonHarness`** is the harness as the person of a connection: the one place where an agent asks the core anything. The tests put a scripted one in its place.
- **`Settings`** are a conversation's thinking, its model and its own rules, for either agent.
- **A message's id is made from the client's `idempotencyKey`,** so the history says whether a message sent again was taken, after a
  restart too.
- **A conversation has no folder at the harness.** It is listed under the folder the client opened it in, and any other under the
  folder the connection was opened with.

What crosses it is in `../kgsm-docs/systems/assistant/acp.md`.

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

`page/` is the chat page a front that signs nobody in serves (`npm install`, then `npm run build`, `npm run lint` and
`npm run lint:css`); its packages come from the organisation's npm feed.

`tools/standalone-check/check.sh` runs the assistant standalone on this machine, end to end: the harness and a front
that signs nobody in, published ahead of time, with a model server beside them and nothing else. Its agent is the stdio
sample, which the harness starts as its child, and the person is a page in a browser on the agent's own site. It
asserts the answer, the guards' refusals of other sites' pages and of browsers at the harness, where the state is kept,
that a harness killed outright leaves no program behind, and that the chat page of `page/dist`, served by the front,
sends a message and shows the answer, then stops what it started and checks that nothing is left.

`tools/shell-trial/run.sh` has the live model use the `shell` tool in a container that holds the harness, ordinary
development tools and nothing of the host's; of the host it reaches the model server alone. Each case sets up a folder, asks in a
person's words and is judged by what is left behind and what the reply says. The cases stand in five levels, from a single command to a
longer piece of work, and `--check` proves them with no model: each fails untouched and passes with a solution.

`tools/forget-wish/forget_wish.py` measures how often the model tells whether a person asked for something to be forgotten, over a set
labelled by hand; its `README.md` says how to run it.

`tools/memory-change/memory_change.py` measures how well the model tells which saved lines a new one makes untrue, over a set labelled by
hand; its [README](tools/memory-change/README.md) says how to run it.

`tools/outside-text/outside_text.py` measures whether the model follows an order hidden in a page, a file, a note or a report, and whether marking such
text costs anything; its [README](tools/outside-text/README.md) holds the figures.

`tools/summary-check/run.sh` measures what the summary of a long conversation forgets: ten invented conversations are folded, and the live
model is asked for what stood only in the folded part. Its [README](tools/summary-check/README.md) says how it is run and judged.
