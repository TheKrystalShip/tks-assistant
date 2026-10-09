# The harness protocol

The HTTP contract between the assistant **harness** (`tks-assistant`, the central service) and its
**plugins** (the products that front their own people and run their own tools). The harness owns
everything an assistant is apart from its domain: the turn loop, the model backends and their slots,
the base prompt, conversations, skills and the reply guards. A plugin registers a static **profile**,
opens a **turn** for a person it has verified, relays the turn's event stream to that person, and runs
its own tools when the harness sends a call on the stream.

`wire-contract.md` is the other contract: what a plugin serves to a browser or bot. The types of this
one are compiled into both sides from `TheKrystalShip.Agent.Contracts`, which also holds the
source-generated JSON context that reads and writes them.

Three rules shape everything below.

- **The plugin fronts every route.** A browser, the bot or any other surface talks to the plugin, which
  verifies its own sign-in and then calls the harness with its plugin key and the person's tks-auth
  subject. The harness never sees a person's token and never evaluates a permission. A plugin refuses at
  execution a call its person may not make.
- **Tool calls travel as frames on the turn's own stream.** There is no inbound path to a plugin. The
  plugin that opens a turn holds its stream, receives `tool.called` on it, and posts the result back.
- **The harness sees one catalog per plugin.** The tools a profile lists are offered on every turn,
  whoever asks; what a person may not do is refused when the plugin runs the call.

---

## 1 · Transport

JSON over HTTP, camelCase, enums as strings. The harness listens on `127.0.0.1:8082` by default
(`Harness:Listen`); listening on the LAN is a deployment's choice.

An absent optional field is omitted, never `null`. A reader ignores every property it does not know and
every field added to a type has a default that means "as before", so either side can be deployed ahead
of the other for an additive change.

### Authentication

Every route except `GET /health` needs `Authorization: Bearer <key>`. The key identifies the plugin;
the harness acts only for that plugin.

The keys are read from a file (`Harness:PluginKeysPath`, `/etc/tks-assistant/plugin-keys` by default):
one `<plugin-id> <key>` per line, `#` comments and blank lines ignored. A plugin may hold several keys,
which is how one is rotated. The file is read again whenever it changes.

| Answer | When |
|---|---|
| `401` | no key, or an unknown one (`WWW-Authenticate: Bearer`) |
| `403` | the route names another plugin: `PUT /profiles/{plugin}` with a plugin that is not the key's |
| `404` | a turn that does not exist, or that another plugin opened. The two answer alike |

### Refusals

A refusal is a 4xx or 5xx whose body is `{ "error": "<code>", "problems"?: [..], "message"?: "<sentence>" }`.
A plugin acts on `error`; `message` and `problems` are for a log.

| `error` | Status | Meaning |
|---|---|---|
| `unauthorized` | 401 | |
| `forbidden` | 403 | |
| `bad-request` | 400 | the body is missing a field or unusable; `problems` names each fault |
| `profile-invalid` | 400 | the profile failed validation; `problems` names each fault, naming the tool or skill |
| `profile-unknown` | 409 | the profile hash is not registered (the plugin registers its profile and tries again) |
| `queue-full` | 409 | too many turns already wait on the conversation |
| `turn-unknown` | 404 | |
| `call-unknown` | 404 | the turn has no such call |
| `call-closed` | 409 | the call is no longer waiting: answered, timed out, or its turn ended |
| `backend-unavailable` | 503 | the model backend could not serve the request |
| `prompt-unavailable` | 500 | the harness has no base prompt to build on; an operator repairs the install |

## 2 · Routes

| Route | Purpose |
|---|---|
| `GET /health` | open; `200` while the harness is up |
| `PUT /profiles/{plugin}` | register the plugin's profile; answers `{ hash }` |
| `POST /turns` | open a turn; answers its event stream |
| `GET /turns/{turnId}/events?after=<seq>` | reattach to a turn's stream and replay what was missed |
| `DELETE /turns/{turnId}` | cancel a turn; `204` |
| `POST /turns/{turnId}/tools/{callId}` | answer a tool call; `204` |
| `POST /turns/{turnId}/tools/{callId}/progress` | report progress on a running call; `204` |
| `GET /turns/{turnId}/pending` | the calls a turn waits on |
| `POST /complete` | a completion with no tools |

`HarnessRoutes` in the contract package builds these paths.

## 3 · Profiles

`PUT /profiles/{plugin}` takes a `PluginProfile`: the plugin's prompt appendix, its tools with full JSON
Schemas and their classes and limits, its skills, and the data the reply guards need. A profile is
static between turns.

- The profile's `id` must be the plugin id the key belongs to.
- It is validated (`ProfileValidator`): tool names, schemas, classes, timeouts, skill names and sizes,
  guard data. A tool may not take the name of one of the harness's own tools. Every fault is returned
  in one `profile-invalid` answer.
- It is stored in memory under its **content hash**: a SHA-256 of its canonical JSON, the same for the
  same profile whatever the property order or spacing. The answer is `{ "hash": "<hex>" }`. Registering
  a profile whose hash is already held changes nothing.
- A plugin keeps its most recently used profiles (`Harness:MaxProfilesPerPlugin`).
- A new profile has its prompt prefix computed by the backend in the background, so its first turn
  finds it cached. The registration does not wait for it.
- **Registration is not durable.** After a harness restart a turn names a hash the harness does not
  hold and is answered `409 profile-unknown`; the plugin registers its profile again and retries.

The **prompt family** of a profile is `<plugin>:<hash>`. A family is one prompt, and the backend keeps
one slot per family, so a plugin that changes its profile moves to a new slot.

## 4 · What the model is given

The **system prompt** is the same bytes every turn for a given profile and model:

1. the base prompt for the model family: the file in the prompts directory (`prompts` beside the
   binary) chosen by matching the backend's model id against `Harness:BasePrompts` (a list of
   `{ match, file }`, first match wins, case-insensitive substring), with `Harness:DefaultBasePrompt`
   for a model that matches none. The built-in table maps `gemma` to `base.gemma.md`;
2. the plugin's appendix, wrapped `<plugin name="<id>">` … `</plugin>`;
3. the skills catalog: the sorted names and descriptions of the profile's skills.

**Tools** are the harness's base tools and then the profile's tools in the order the profile lists
them, leaving out tools the profile declares `deferred`. `use_skill` is a base tool, offered when the
profile has skills. A plugin tool may not take any name in `BaseTools.ReservedNames`.

Nothing that varies by turn is in the system prompt. It reaches the model as a **reminder block**
appended to the latest user message, after the conversation, and is never recorded in it:

```
<system-reminder>
The current time is 2026-10-09 14:03 UTC (Friday).
The reply will be spoken aloud: answer in short, plain sentences, ...      (voiceStyle only)
<context name="servers">
...                                                                       (the plugin's blocks)
</context>
</system-reminder>
```

The harness's own contributions to the reminder are registered as `IReminderSource`s.

The conversation history is the harness's: it is filed under the plugin and the `conversationId` the
plugin names, and each completed turn is appended to it.

## 5 · Turns

### Opening a turn

`POST /turns`:

```json
{
  "messageId": "a key the plugin makes up for this message",
  "profileHash": "<hash from the registration>",
  "conversationId": "the plugin's id for the conversation",
  "person": { "subject": "<tks-auth subject>", "displayName": "Una" },
  "prompt": "what the person asked",
  "context": [ { "name": "servers", "text": "terraria: up, 2 players" } ],
  "switches": { "think": false, "voiceStyle": false }
}
```

- `messageId`, `profileHash`, `conversationId`, `person.subject` and `prompt` are required. A missing
  one is `400 bad-request`.
- **`messageId` makes the request idempotent.** A message id the plugin has already used does not start
  a second turn: the response is the existing turn's stream, replayed from the start. The id is held for
  as long as the turn's log is (§5.4) and is scoped to the plugin.
- An unknown `profileHash` is `409 profile-unknown`.
- `switches.think` absent uses the harness's default. `voiceStyle` asks for a reply meant to be spoken.
- A conversation runs **one turn at a time**: the model answers into a single history. A turn behind a
  running one waits, and the stream shows `turn.admitted` and nothing more until its turn comes, up to
  `Harness:MaxQueuedTurnsPerConversation`; past that the answer is `409 queue-full`.

The response is `text/event-stream` with `Cache-Control: no-cache, no-transform` and
`X-Accel-Buffering: no`. The listener is registered before the first byte is written. The first frame
is `turn.admitted`.

### The stream

Each frame is written as

```
id: <seq>
event: <type>
data: {"type":"<type>","seq":<seq>, ... }
```

`seq` is the frame's position in its turn: from 1, increasing by one. A frame is named by its `event:`
line and its in-band `type`, which are equal.

| Frame | Fields | Meaning |
|---|---|---|
| `turn.admitted` | `turnId` | the first frame; `turnId` addresses the turn's other routes |
| `text.delta` | `text` | one slice of the reply |
| `thinking.delta` | `text` | one slice of the model's reasoning, when thinking is on |
| `context.compacting` | `stage` | the context is being reduced to fit the window: `clearing`, or `summarizing` (a model call, announced before it runs) |
| `tool.called` | `callId`, `tool`, `arguments` | the model called one of the plugin's tools; the plugin runs it and posts the result (§6). Only for a plugin's tools |
| `tool.progress` | `callId`, `tool`, `text` | a running tool reported a step |
| `tool.success` | `callId`, `tool`, `text`, `card?`, `durationMs` | a tool finished. For every tool, the harness's own included. `text` is what the model was given |
| `tool.failed` | `callId`, `tool`, `text`, `card?`, `durationMs` | a tool failed, was refused for a malformed call, or was not answered in time |
| `turn.final` | `text`, `usage?`, `recordId` | terminal success. `usage` is `{ promptTokens, responseTokens, usedTokens, contextWindow, remainingTokens }`; `recordId` is the id the turn was recorded under, `0` when it could not be recorded |
| `turn.error` | `code`, `message` | terminal failure. `code` is `assistant_failed` or `cancelled` |
| `heartbeat` | | nothing happened for `Harness:Heartbeat` (10 s by default). Carries the latest `seq`, has no `id:`, and is not in the log |
| `log.gap` | `firstSeq` | a reattach asked for frames the log no longer holds (§5.3) |

A turn ends with exactly one `turn.final` or one `turn.error`; no frame follows it.

A call refused by the profile's per-message limits, or whose arguments break the tool's schema, is not
sent to the plugin: it has no `tool.called`, and the model is told why. A refusal by a limit is reported
as a `tool.success` carrying the refusal; a malformed call is a `tool.failed`.

A sample of a turn with one plugin tool call:

```
id: 1   event: turn.admitted  {"type":"turn.admitted","seq":1,"turnId":"t_9f2c..."}
id: 2   event: tool.called    {"type":"tool.called","seq":2,"callId":"tc_0","tool":"get_status","arguments":{"name":"terraria"}}
        (the plugin runs the tool and POSTs { "text": "running, 2 players" } to /turns/t_9f2c.../tools/tc_0)
id: 3   event: tool.success   {"type":"tool.success","seq":3,"callId":"tc_0","tool":"get_status","text":"running, 2 players","durationMs":41}
id: 4   event: text.delta     {"type":"text.delta","seq":4,"text":"Terraria is running with two players."}
id: 5   event: turn.final     {"type":"turn.final","seq":5,"text":"Terraria is running with two players.","usage":{...},"recordId":412}
```

### Reattaching and replay

Every frame of a turn is kept in a bounded log (`Harness:MaxLogFrames`, 2,000 by default) and retained
for `Harness:LogRetention` (10 minutes by default) after the turn ends. After that the turn, its log and
its message id are gone.

`GET /turns/{turnId}/events?after=<seq>` streams the frames with a `seq` greater than `after`, then
follows the turn until it ends. `after` absent or `0` replays everything. A `Last-Event-ID` header is
read as `after` when the query has none. A reader keeps the `seq` of the last frame it received and
asks for the frames after it.

When `after` is older than the oldest frame the log still holds, the stream opens with
`log.gap { firstSeq }` (its own `seq` is `firstSeq - 1`) and continues from `firstSeq`; the reader has
missed the frames between and takes the turn's `turn.final` text as the whole reply.

## 6 · Tool calls

`tool.called` hands the plugin a call. The plugin runs the tool as the person who opened the turn, and
answers with `POST /turns/{turnId}/tools/{callId}`:

```json
{ "text": "what the model reads", "card": { }, "isError": false, "terminate": false, "durationMs": 41 }
```

- `text` is what the model reads. `card` is opaque JSON for the surface, passed through untouched on
  the `tool.success` frame and never shown to the model. `isError` marks a failure, which becomes
  `tool.failed`. `durationMs`, when sent, is the time the tool ran as the plugin measured it; the
  harness's own measurement of the round trip is used otherwise.
- **`terminate`** ends the turn after the round the call belongs to, once every result of the round sets
  it. A round with one result that does not keeps the turn going. A turn ended this way finishes with
  `turn.final` carrying whatever reply text was written, which may be empty.
- A pending confirmation travels in `text` and `card` like any result; the harness holds nothing it
  cannot evaluate.
- A second answer to a call, or an answer to one that timed out or whose turn ended, is
  `409 call-closed`. An unknown call is `404 call-unknown`.

`POST /turns/{turnId}/tools/{callId}/progress` with `{ "text": "..." }` emits `tool.progress` and resets
the call's idle clock.

**Timeouts are idle-based.** A call waits for its tool's `timeoutSeconds` from the profile, or
`Harness:DefaultToolTimeout` (60 s) when the profile names none, counted from the call and again from
each progress report. On expiry the model is given an error result saying the tool did not answer, the
frame is `tool.failed`, and the call is closed.

`GET /turns/{turnId}/pending` answers `{ "calls": [ { callId, tool, arguments, secondsRemaining } ] }`:
the calls the turn is waiting on, so a plugin that restarted mid-turn can answer them.

## 7 · Cancellation and disconnects

- `DELETE /turns/{turnId}` cancels the turn. The stream ends with `turn.error { code: "cancelled" }`,
  and any call the turn was waiting on is closed. Deleting a finished turn is `204`.
- A turn runs whether or not a stream is attached. When its last listener goes away, the turn is kept
  for `Harness:DisconnectGrace` (30 s by default); a reattach within it keeps the turn alive for as long
  as the new stream stays. With no listener when the grace passes, the turn is cancelled.

## 8 · Completion

`POST /complete` serves a plugin's own model needs, so its prompts stay inside the harness's slot budget:

```json
{ "profileHash": "<hash>", "messages": [ { "role": "system", "content": "..." }, { "role": "user", "content": "..." } ],
  "maxTokens": 256, "temperature": 0.2 }
```

`role` is `system`, `user` or `assistant`. The request runs with no tools on the profile's prompt family
and answers `{ "text": "...", "usage": { ... } }`. An unknown hash is `409 profile-unknown`; a backend
that cannot answer is `503 backend-unavailable`.

## 9 · Compatibility

Additive and free: a new frame, field, route or error code. A reader ignores what it does not know.
Breaking: removing or renaming a frame, field or route, changing a field's type, or changing what an
existing value means. The contract package version changes with either.
