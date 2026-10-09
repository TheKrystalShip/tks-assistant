# The assistant wire contract

**Contract version 3.0.**

The HTTP contract every TheKrystalShip assistant serves to a browser or bot client. Clients consume it
on deploy cadences of their own, so the shapes here are the compatibility boundary: additive changes
are free, anything else is a version bump.

A product serves it as a **plugin** of the assistant harness. `TheKrystalShip.Agent.Plugin` maps the
routes below (`MapAssistant`, under a prefix the product chooses; the paths here are relative to it),
resolves the caller with the product's own sign-in, and relays to the harness for that person. The
harness's frames and routes (`harness-protocol.md`) are the plugin's input and are not exposed: a
client sees only what this document describes. A product's own additions, whether frames, request
fields, routes or the shape of a tool's `result`, are documented by that product beside its code and
are additive to this contract by the rules of §8.

How a caller authenticates is each product's own. Every route here requires a caller the product
accepts and answers `401` without one. The harness never sees a caller's credential.

This document covers the **turn** (`POST /turn`) with its **cancel** and **reattach**, the
**conversations**, **memory**, the **commands** and the **tool catalog**.

---

## 1 · Framing

The turn speaks Server-Sent Events when the caller sends `Accept: text/event-stream`, and plain JSON
otherwise. A streaming caller gets the richer contract; a buffered caller (a CLI, a script) gets one
terminal object.

Every SSE frame carries **both** the SSE `event:` name and an in-band `type` field with the same value,
and an SSE `id:` equal to the in-band `seq`:

```
id: 3
event: text.delta
data: {"type":"text.delta","text":"Checking that for you…","seq":3}
```

Rules that hold for every frame on every stream:

- **An absent optional field is omitted, never `null`.** A client tests presence, not nullity.
- **Unknown frames and unknown fields are ignored, never fatal.** This is what makes an additive
  change safe to deploy ahead of its clients.
- **The response commits `200` on the first byte.** A failure after that is an in-band `error` frame,
  never a status code. A failure before it is an ordinary 4xx/5xx with a JSON body (§7).
- **A line beginning `:` is a keep-alive comment** carrying no data. Standard SSE parsers drop it.
- **`seq` is the frame's position in its turn.** It ascends but is not contiguous: the plugin shows a
  client fewer frames than the turn has. A client keeps the `seq` of the last frame it received and
  reattaches from it (§3).
- Frames and bodies are camelCase.

---

## 2 · The turn: `POST /turn`

Request body:

| Field | Meaning |
|---|---|
| `prompt` | required |
| `conversationId` | the caller's own id for the conversation; absent is `default`. At most 200 characters, and no `/`. It carries no identity: a conversation is always the caller's, so two people who use one id have two conversations |
| `messageId` | optional; makes the request idempotent. A message id the caller already used does not start a second turn: the response is the first turn's stream, replayed from the start |
| `style` | how the reply will be delivered: `"voice"` for one about to be read aloud, absent for the full written answer |

**`style` describes the surface, not the person**: one assistant serves both, and a bot sends `"voice"`
from a voice channel and nothing from a text channel under the same identity. It fails open: an
unrecognised value reads as the written answer, and a misspelt style is never a `400`. It reaches the
system prompt only; the tools offered and the caller's authority are identical in every style.

**Thinking is not a turn field.** It is a switch the conversation carries, set by the `think` command
(§6) and read when the turn runs, so two surfaces looking at one conversation cannot disagree about
what it is set to.

A conversation runs **one turn at a time**. A second prompt waits behind the first: its stream shows
`turn.started` and nothing more until its turn comes. Past the queue's bound the answer is
`409 queue-full`.

### Frames

| Frame | Payload | Meaning |
|---|---|---|
| `turn.started` | `{ turnId, conversationId }` | the first frame; `turnId` addresses the turn's other routes (§3) |
| `text.delta` | `{ text }` | one slice of the reply |
| `thinking.delta` | `{ text }` | one slice of the model's reasoning; sent only when the conversation's thinking switch is on |
| `context.compacting` | `{ stage }` | the context is being reduced to fit the model's window; `stage` is `clearing` or `summarizing`, the latter sent before a model call that can take seconds. A client shows it as a wait and treats it as optional |
| `tool.start` | `{ id, tool, arguments }` | one of the plugin's tools is about to run |
| `progress` | `{ id, tool, label, status }` | a step inside a still-running tool; `status` is always `active` |
| `tool.result` | `{ id, tool, summary, result?, durationMs, isError, refused? }` | a tool finished |
| `log.gap` | `{ firstSeq }` | a reattach asked for frames that are no longer held (§3); it has no `seq` and no `id` |
| `error` | `{ code, message }` | terminal failure |
| `done` | `{ text, completedAt, usage?, turnId }` | terminal success |

A turn ends with exactly one `done` or one `error`; no frame follows it. If the plugin loses its
connection to the assistant mid-turn the stream ends with `error` `assistant_failed`.

A client that leaves a stream ends nothing: the turn runs on and can be reattached to.

### `tool.start` / `tool.result`

`id` pairs the two. `arguments` is the JSON object the model sent, untouched. `tool.start` carries no
display label: a client derives a name from `tool`, or from the description it has from `GET /tools`
(§6).

**A `tool.result` can arrive with no `tool.start`.** The assistant's own tools (`remember`, `recall`,
`fetch_url`, `use_skill`) finish with a result and never start one the plugin runs, and a call turned
away before it ran (`refused: true` when the product's per-message limits did it, `isError` in both
cases) has no start either. A client renders a result from the frame alone.

`summary` is always present: the text the model was given. `isError` is true when the call failed, was
refused, or was not answered in time; `summary` then says why.

`result` is present **only when the tool has a structured source**, and is omitted otherwise. This is
the never-fabricate rule at the wire: a tool whose output is plain text is summary-only, and a tool
whose read failed or came back empty stays summary-only rather than emitting a hollow card. `result` is
opaque JSON whose shape belongs to the product and its tool; a client keys on `tool` to pick a renderer
and **falls back to `summary` for a tool it does not recognise**. That fallback is load-bearing: it is
what lets a product light a card on a new tool without waiting for any client to ship.

### `progress`

Reported by a long-running tool while it is still executing, so a client renders a live stepper
instead of a dead spinner. `label` is the step in the product's words. A step is announced when it
begins; there is no per-step completion frame, and the tool's own `tool.result` ends the series.

### `done` and `error`

`done` carries the assembled reply, `completedAt`, optional `usage`
(`{ promptTokens, cachedTokens?, responseTokens, usedTokens, contextWindow, remainingTokens }`) and
`turnId`. `turnId` is the `recordId` the turn was recorded under in its conversation, so a client can
rate it (§4) without inferring which turn was the last; it is not the `turnId` of `turn.started`, which
addresses the live turn; it is **`0` when the turn could not be recorded**, which a client reads as "not
addressable" and offers no action on. `text` is empty when the turn ended on a tool result that asked
to end it and wrote nothing.

`error.code` is a coarse closed bucket; `message` carries the detail:

| Code | Meaning |
|---|---|
| `assistant_failed` | the loop or the model failed, or the connection to the assistant was lost |
| `cancelled` | the turn was cancelled (§3) |

A code is never narrowed to something that overstates what is known. A client that meets an
unrecognised code renders `message`.

### The buffered form

Without `Accept: text/event-stream` the answer is one object once the turn ends:

```json
{ "text": "Terraria is running.", "completedAt": "2026-10-09T14:03:00Z", "usage": { }, "turnId": 412 }
```

A turn that fails is `502` with `{ "error": "<message>", "code": "assistant_failed" }`, and one that was
cancelled is `409` with code `cancelled`. A buffered caller that goes away cancels its turn: nobody is
left to read it.

---

## 3 · Reattach and cancel

A turn is addressed by the `turnId` of its `turn.started` frame, and only the person who opened it can
reach it: another person's turn answers exactly as an unknown one does.

```
GET    /turns/{turnId}/events?after=<seq>     → the turn's stream, from the frames after <seq>
DELETE /turns/{turnId}                        → 204
```

**Reattach** answers the same stream as `POST /turn`, beginning with the frames whose `seq` is greater
than `after`, then following the turn until it ends. `after` absent or `0` replays everything; a
`Last-Event-ID` header is read as `after` when the query has none, so a standard `EventSource`
reconnect resumes where it stopped. A reader keeps the `seq` of the last frame it received.

The turn's frames are kept in a bounded log, and for a while after the turn ends. When `after` is older
than the oldest frame still held, the stream opens with `log.gap { firstSeq }` and continues from
`firstSeq`: the reader has missed the frames between and takes the `done` text as the whole reply. A
turn past its retention is `404 turn-unknown`.

**Cancel** ends the turn: the stream finishes with `error` `cancelled`, and any tool the turn is running
is cancelled. It is a call rather than a disconnect, because a surface that is only watching holds no
connection to abort. Cancelling a finished turn is `204`; an unknown turn, or another person's, is
`404 turn-unknown`. A stopped turn is recorded with the text it had already streamed, so a surface that
watched it and one that reads the conversation back describe it the same way.

---

## 4 · Conversations

A conversation belongs to the product and the person. An id in a path reaches only the caller's own; an
id the caller has no history under reads as an empty one, never as somebody else's.

| Route | Body → answer |
|---|---|
| `GET /conversations` | → `{ conversations: [ConversationInfo] }`, most recently active first |
| `POST /conversations` | `{ conversationId? }` → `ConversationInfo`; `201` when created, `200` when the caller already had it. Without an id one is minted |
| `GET /conversations/{id}` | → `{ id, think, entries: [..] }`, oldest first |
| `DELETE /conversations/{id}` | → `204`. Hides the conversation from the list; every turn stays recorded, and a later turn in it brings it back |
| `POST /conversations/{id}/turns/{recordId}/feedback` | `{ rating?: "up"\|"down", note? }` → `204`. No rating withdraws a verdict; a note is kept on `down` only. `404 not-found` when the turn is not in that conversation |
| `POST /conversations/{id}/compact` | → `{ compacted, messagesCompacted, summary }`. Summarises the conversation in place to free context. A conversation with too little history is `compacted: false`; a model that fails is `503` and the history is untouched |

`ConversationInfo` is `{ id, title, createdAt, lastActivityAt, turnCount, think }`. `think` is the
switch the next turn would use, already resolved against the assistant's default, so what a client
shows is what the next turn will run on. A surface displaying it states what it read, never what it
last remembered, since any other surface may have moved it since.

**`title` is never null.** It is the conversation's first prompt on one line, shortened, and a
conversation that holds no turn yet is called **`New chat`**. Naming is the assistant's, not a client's,
because a null is a word each surface has to invent and they invent different ones. A client renders
`title` as given and shortens nothing.

A history entry is `{ kind, createdAt, startedAt?, recordId, turn?, checkpointSummary?, feedback? }`:

- `kind` is `turn` or `checkpoint` (a compaction wrote it). `recordId` is the id a `done` frame reports
  as its `turnId`, and what the feedback route names; it is `0` on a checkpoint.
- A turn is `{ prompt, final?, think, thinking?, tools: [{ tool, arguments, summary, card?, isError, durationMs }], usage?, outcome }`.
  A tool carries the field names of the live frames, with the product's `result` as `card`. `outcome` is
  `ok`, `error`, `capHit`, `cancelled` or `empty`.
- `feedback` is `{ rating, note?, at }`.

---

## 5 · Memory: `/memories`

What the assistant has written down about a person, which its model writes and reads with its memory
tools and the person reads, corrects and deletes here. **Memory is one set per person, shared by every
product**: a memory a person's other assistants wrote is listed here, tagged with the product that made
it.

| Route | Answers |
|---|---|
| `GET /memories` | `{ memories: [{ key, summary, body, writtenAt, source, plugin }] }`, newest first |
| `GET /memories/limits` | `{ maxPerPerson, maxSummaryLength, maxBodyLength }` |
| `PUT /memories/{key}` | takes `{ summary, body? }`; answers the memory as written |
| `DELETE /memories/{key}` | `204`, whether or not there was one |

- **`key` is the whole update mechanism.** Writing an existing key rewrites it; a surface offering a
  rename is offering a write plus a delete. A key is lower-cased and reduced to letters, digits and
  single hyphens, so a key read out of the listing addresses the row it was shown, and one typed in a
  person's own spelling lands on the same one.
- **`summary` is the line every later turn reads**; `body` is detail read on demand. A missing summary,
  and either one over its limit, is a `400` naming the limit.
- **`source`** is `person` for a memory a person wrote or rewrote by hand and `conversation` for one the
  assistant drew out of a chat. `plugin` is the product that wrote it.
- **The cap counts memories, not writes.** A new one past `maxPerPerson` is `409 memory-full`;
  rewriting one at the cap is accepted, so somebody full can still correct a memory that is wrong.
- **The limits describe the assistant**, so an editor reads its counters from here rather than
  restating them.

---

## 6 · Commands and tools: `GET /commands`, `POST /commands/{name}`, `GET /tools`

The commands a person can type at the assistant. A name that appears in `GET /commands` is a name
`POST /commands/{name}` will honour.

`GET /commands` answers `{ commands: [{ name, description, mutates, options }] }` in the order a surface
shows them. An option carries `name`, `description`, `type`, `required`, `autocomplete`, and `values`
when it offers a fixed set rather than free text.

| Command | What it does |
|---|---|
| `help` | answers the catalog the listing does |
| `new` | starts a fresh conversation (below) |
| `compact` | summarises the conversation in place to free up context |
| `memory` | lists what the assistant remembers about the person (§5) |
| `think` | the thinking switch |

`POST /commands/{name}` takes `{ conversationId?, argument? }` and answers a result whose `command` and
`message` are always present, `message` being the one line a surface puts in the transcript, plus
whichever of these the command produced:

| Field | From |
|---|---|
| `conversationId` | `new`: the conversation that now stands |
| `conversation` | `new`: that conversation's listing row, so a client adopts it rather than composing one |
| `state` | `think`: the state the switch now stands at |
| `compaction` | `compact`: `{ compacted, messagesCompacted, summary }` |
| `commands` | `help`: the catalog |
| `memories` | `memory`: the memories, shaped as `GET /memories` answers them |

A switch given no `argument` **toggles**; `on` or `off` names a state. Anything else is a `400` rather
than a guess. An unknown command name is `404 not-found`: this route is not a second way to ask a
question, so a client's typo surfaces as one instead of reaching the model.

**`new` answers which conversation now stands, and a client follows it there.** The offered
`conversationId` is taken up only while it holds nothing: a surface that minted an id and is asking for
it to be brought into being. Sent from a conversation that has been spoken in, the assistant starts a
different one and names it, because "start a fresh conversation" cannot mean the one it was typed in.
The answer comes back as the whole listing row, including its **name**, so the surface that started it
shows what every other surface will read.

`GET /tools` answers `{ tools: [{ name, description, class, deferred?, parameters: [{ name, description?, required, type, allowedValues? }] }] }`:
the product's tool catalog, which is the same for every person. A person who may not run a tool is
refused when the model calls it, with a `tool.result` that names what they lack; the catalog itself
never varies by person.

---

## 7 · Refusals

A refusal before the first byte of a stream is a 4xx or 5xx whose body is
`{ "error": "<sentence>", "code": "<code>" }`: `error` is written for the person reading it, which a
client shows as given, and `code` is what a client acts on.

| Code | Status | Meaning |
|---|---|---|
| `unauthorized` | 401 | nobody is signed in |
| `bad-request` | 400 | the body is missing a field or holds an unusable one; `error` names what |
| `not-found` | 404 | the conversation, turn record or command does not exist for this caller |
| `turn-unknown` | 404 | no such turn for this caller, or it is past its retention |
| `queue-full` | 409 | too many turns already wait on the conversation |
| `memory-full` | 409 | the person holds the most memories allowed and the key is a new one |
| `cancelled` | 409 | the buffered form of a turn that was cancelled |
| `assistant-unavailable` | 503 | the assistant cannot be used now: it is down, unreachable, or has no model to answer with |
| `assistant_failed` | 502 | the buffered form of a turn that failed |

A client that meets an unrecognised code shows `error`.

---

## 8 · Compatibility

The contract version at the top of this document changes when a client must change with it.

**Additive, no version change:** a new frame type; a new optional field; a new route; a new command; a
new `error` code; a card lit on a tool that had none; a new shape under an existing `result`. All of
these are safe because clients ignore what they do not recognise and fall back to `summary`. A
product's own additions are additive by the same rule.

**Breaking, requires a version change:** removing or renaming a frame, a field or a route; changing
the type of an existing field; making an optional field required; changing what an existing `code`
means; rewording a refusal a client matches on.

Two rules are load-bearing enough to call out separately, because breaking either produces a client
that looks fine against a stale assistant and fails against a current one:

- **`id` on the tool frames is a correlation handle**, meaningful only within its own turn. Nothing
  persists it or treats it as a resource identifier.
- **`seq` is a cursor, not a count.** A client resumes from the last one it saw and never infers a
  missing frame from a gap in the numbers.
