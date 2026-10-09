# The assistant wire contract

**Contract version 2.1.**

The public HTTP contract every TheKrystalShip assistant serves to a browser or bot client. Clients
consume it on deploy cadences of their own, so the shapes here are the compatibility boundary:
additive changes are free, anything else is a version bump.

This document covers what every assistant serves: the **turn stream** (`POST /turn`), the **confirm
channel** (`POST /confirm`), the **command surface** (`GET /commands`, `POST /commands/{name}`,
`GET /tools`), **memory** (`/memories`), **confirmation notifications** (`/push/*`), the
**conversation event stream** (`GET /events`) with the conversation routes, and the **speech surface**
(`GET /speech`, `POST /transcribe`). A plugin serves them, each to its own people, so a client reads
the same shapes from every product; what a turn says and what a confirmation does are the plugin's
own. The turn engine behind a plugin's turn stream is the assistant harness, which a plugin reaches
over the protocol in `harness-protocol.md`: the harness's frames (`turn.admitted`, `tool.called`,
`turn.final`) are the plugin's input, and the frames below are what it relays to a browser.

A deployment's own additions — frames, request fields, verbs and routes that only one product has — are
documented by that product, beside its code, and are additive to this contract by the rules of §9.
How a caller authenticates is each deployment's own; every route here except a notification's button
(§6) requires a caller the deployment accepts and answers `401` without one. The harness never sees a
caller's credential.

---

## 1 · Framing

The turn stream and the confirm channel speak Server-Sent Events when the caller sends
`Accept: text/event-stream`, and plain JSON otherwise. A streaming caller gets the richer contract; a
buffered caller (a CLI, a script) gets one terminal object.

Every SSE frame carries **both** the SSE `event:` name and an in-band `type` field with the same
value. A client keys on either:

```
event: text.delta
data: {"type":"text.delta","text":"Checking that for you…"}
```

Rules that hold for every frame on every stream:

- **An absent optional field is omitted, never `null`.** A client tests presence, not nullity.
- **Unknown frames and unknown fields are ignored, never fatal.** This is what makes an additive
  change safe to deploy ahead of its clients.
- **The response commits `200` on the first frame.** Any failure after that is an in-band `error`
  frame, never a status code. A failure *before* the first frame is an ordinary 4xx/5xx with a
  JSON body.
- **A line beginning `:` is a keep-alive comment** carrying no data. Standard SSE parsers drop it
  for free.
- Frames are serialized camelCase, enums as camelCase strings.

The JSON routes (§4–§6) answer camelCase bodies, and a refusal is a 4xx whose body is
`{ "error": "<sentence>" }` — a sentence written for the person reading it, which a client shows as
given.

---

## 2 · The turn stream — `POST /turn`

Request body:

| Field | Meaning |
|---|---|
| `prompt` | required |
| `tools` | restrict the offered tool set |
| `conversationId` | partitions this caller's own history into separate context windows. It carries no identity — a conversation is always keyed by the caller the assistant resolved |
| `style` | how the reply will be delivered: `"voice"` for one about to be read aloud by a synthesiser, absent for the full written answer |
| `speak` | `true` to have the reply read aloud as it is written (§ `audio.delta`) |

**`style` describes the surface, not the person**, which is why it is a turn field rather than
something an assistant is configured with: one assistant serves both, and a bot sends `"voice"` from a
voice channel and nothing from a text channel under the same identity.

It **fails open**: an unrecognised value, a typo, or a style a newer client knows about and this
build does not all read as the written answer, which is legible on every surface. A misspelt style is
never a `400`, and never a guess at what was meant.

It is **presentation, and reaches the system prompt only**. The tools offered, the caller's authority
and the propose-then-confirm rule are identical in every style; a reply can get shorter and can never
get less complete about a staged action.

**Thinking is not a turn field.** It is a switch the *conversation* carries, set by the `/think`
command (§4) and read by the assistant when the turn runs — so two surfaces looking at one
conversation cannot disagree about what it is set to, and a client cannot ask for behaviour the stored
preference contradicts. A switch nothing has set falls to the assistant's configured default, never to
`false`. A deployment may carry further switches the same way.

Switches are **read back**: `GET /conversations` carries each on every row, and
`GET /conversations/{id}` carries them for the one — already resolved against that default, so what a
client shows is what the next turn will run on. A surface displaying the switches states what it read,
never what it last remembered, since any other surface may have moved them since. A move made while
it is watching arrives on the event stream (§7), so it need not wait to be asked.

### A conversation is named by the assistant

`title` on a `GET /conversations` row is **never null**. It is the conversation's first prompt on one
line, capped at 80 characters with an ellipsis; a conversation that holds no turn yet is called
**`New chat`**.

Naming is the assistant's, not a client's, because a null is a word each surface has to invent and
they invent different ones. A client therefore renders `title` as given and shortens nothing: a
surface applying its own cap shows a different name for a long first prompt than a surface that does
not.

The one conversation a client may hold that this does not cover is one it has minted an id for and
the assistant has not authored yet — the moment between pressing New chat and `/new` answering. `New
chat` is the name for that moment too, which is why the string is stated here rather than left to
each surface: both sides say it, so the name does not change when the assistant takes the
conversation over.

`GET /conversations/{id}` also carries **`pending`**: the proposals still awaiting this caller in that
conversation, each shaped exactly as the `command.proposed` frame that first announced it, with the
handle that redeems it. A proposal is state the endpoint owns, not an event — the frame reaches only
the surfaces attached when it was staged, and the surface that most needs it is the one arriving
afterwards: a reload, a second device, or a tap on the notification announcing it. A client renders
these through the same path as a live frame. Expired and already-approved proposals are absent, so
what is listed is what a button can still act on.

### Frames

| Frame | Payload | Meaning |
|---|---|---|
| `text.delta` | `{ text }` | one slice of the reply |
| `thinking.delta` | `{ text }` | one slice of model reasoning; emitted only when the conversation's thinking switch is on |
| `context.compacting` | `{ stage }` | the context is being reduced to fit the model's window; `stage` is `clearing` or `summarizing`, the latter sent before a model call that can take seconds. A client shows it as a wait and treats it as optional |
| `tool.start` | `{ id, tool, arguments }` | a tool is about to run |
| `tool.result` | `{ id, tool, summary, result? }` | that tool finished |
| `progress` | `{ tool, key, label, status, id? }` | a step *inside* a still-running tool |
| `audio.delta` | `{ seq, mime, data }` | one sentence of the reply, spoken — only when the turn asked to be |
| `command.proposed` | `{ id, verb, subject, confirm, token, … }` | an action staged for human confirmation |
| `error` | `{ code, message }` | terminal failure |
| `done` | `{ text, completedAt, usage?, turnId }` | terminal success |

A turn ends with exactly one `done` **or** one `error`.

### `audio.delta`

A turn that sets **`speak: true`** is read aloud as it is written, and each sentence arrives as an
`audio.delta` **interleaved with the text it belongs to** — not after it. That ordering is the whole
point: the first sentence is synthesised while the model is still writing the third, so a listener
hears the answer beginning at about the time a reader starts reading it.

- **`data` is the audio, base64.** It rides the frame rather than a URL because this stream is
  already authenticated, already ordered against the text, and already relayed verbatim by whatever
  proxies it — a URL would need its own auth, its own lifetime and a round trip per sentence.
- **`mime` says what it is.** It is stated per frame rather than assumed, so a smaller format can be
  introduced without a client having to be told first.
- **`seq` counts the sentences from zero.** They are emitted in order, so it is a consistency check
  rather than a sort key: a client that sees a gap has dropped a sentence.

**Silence is the default and the fallback.** A turn that does not ask is never spoken, and an
assistant on a host with no speech engine emits no `audio.delta` however the turn asked. A client
therefore treats audio as something that may never arrive, exactly as it treats `thinking.delta`.

**What is spoken is the reply with its markup dropped, never a rewrite.** Nothing is summarised and
nothing is cut short — the audio says what the text says, minus the characters that only mean
something on a screen.

**Frames are produced once and broadcast**, so every surface attached to a spoken turn receives its
audio. Whether to play is the client's decision, and a client that is not in the foreground should
generally not.

### `tool.start` / `tool.result`

`id` pairs the two. It is the model server's own tool-call id where it gives one and is otherwise
synthesised (`tc_<n>`); without it a renderer cannot pair two calls to the *same* tool. `arguments` is
the JSON object the model sent, untouched.

`tool.start` carries **no display label**. A client derives a display name from `tool`, or from the
description it already has from `GET /tools` (§4).

`summary` is always present: the model-facing grounding text.

`result` is present **only when the tool has a structured source**, and is omitted entirely
otherwise. This is the never-fabricate rule at the wire: a tool whose output is an opaque string is
summary-only, and a tool whose read failed or came back empty stays summary-only rather than emitting
a hollow card.

When present, `result` is a card:

```json
{ "tool": "<tool name>",
  "confidence": "confirmed",
  "subject": { "resource": "<kind>", "id": "<id>", "section": null },
  "data": { },
  "links": null }
```

`data` is **shaped per tool** — its schema belongs to that tool, not to this contract. A client
keys on `result.tool` to pick a renderer and **falls back to `summary` for a tool it does not
recognise**. That fallback is load-bearing: it is what lets an assistant light a card on a new tool
without waiting for any client to ship.

### `progress`

Reported by a long-running tool *while it is still executing*, so a client renders a live stepper
instead of a dead spinner. It is never terminal on its own — the tool's own
`tool.start` / `tool.result` pair still follows.

`status` is always `active`: a step is announced when it begins, and there is no per-step
completion frame. `id` is present only when the reporting path knows the tool-call id; a step
otherwise correlates by `tool` and by arrival order.

### `command.proposed`

An assistant **stages** every action that changes something outside the conversation and executes
none of them inside a turn. One frame per staged action.

| Field | Meaning |
|---|---|
| `id` | `cmd_<n>`, turn-stable. A display correlation handle — **not** security-bearing |
| `verb` | what the action does, from the deployment's own vocabulary |
| `subject` | `{ resource, id }` — what the action is about |
| `confirm` | a human prompt composed from the staged action |
| `token` | the opaque, security-bearing handle onto the staged action. This is what `POST /confirm` takes |

A deployment adds the fields its verbs need to be shown before they are confirmed, and documents them
with its verbs.

The handle is 32 characters whatever the action, so it fits inside every surface's identifier
limits, a Discord button's 100-character id included. The action itself is held by the assistant:
what would be done never leaves it.

### `done` and `error`

`done` carries the assembled reply, `completedAt`, optional `usage`
(`{ promptTokens, responseTokens, usedTokens, contextWindow, remainingTokens }`), and `turnId`.
`turnId` names the turn just recorded so a client can rate it without inferring which turn was the
last; it is **`0` when the turn could not be persisted**, which a client reads as "not addressable"
and offers no action on.

`error.code` is a coarse closed bucket; `message` carries the detail. The codes this contract
emits are:

| Code | Channel |
|---|---|
| `assistant_failed` | turn stream |
| `confirm_failed` | confirm channel |

A code is never narrowed to something that overstates what is known. A client that meets an
unrecognised code renders `message`.

### Not in this contract

**`command.verified` is emitted by no backend stream.** A client that renders a post-action
verification block composes it from the outcome it received for the action it ran. It is named here
only so its absence is not read as an omission.

---

## 3 · The confirm channel — `POST /confirm`

Takes `{ token }`. `token` is the one carried by a `command.proposed` frame.

Authority is **re-derived at confirm time**, never read off the token. A handle is single-use, and
one staged by a different person is refused with the same message as an unknown, already-redeemed or
expired one, so the response is not an oracle for which case occurred. A refused handle is not
consumed: someone else's guess cannot cancel an action its owner is about to approve. Confirming in
the chat voids the buttons of any notification announcing the same action (§6).

### Buffered form

The answer is `{ text, success, … }`:

- `text` — the outcome, human-readable.
- `success` — whether the action may be presented as having succeeded. True only when what the action
  was meant to bring about was **observed**, or when the action reported success and has nothing
  further to observe.

A deployment adds what its actions report beyond that, and documents it with its verbs. A client
renders those fields rather than parsing `text`, which is the one field here free to be reworded.

### Streamed form

**Every confirmation streams** when asked to, because an action can be slow and silent, and buffered
into one response that silence is what an idle-connection reaper on a remote path drops, leaving the
caller's card spinning with no terminal result.

| Frame | Meaning |
|---|---|
| `progress` | a step of the work, same shape as the turn stream's |
| `: keepalive` | a comment every 15s, so no idle reaper drops the socket |
| `result` | terminal — carries the whole buffered response object |
| `error` | terminal failure after the status committed |

`result` is the confirm channel's terminal frame and is distinct from the turn stream's `done`: a
confirm's outcome is a verdict, not assembled text.

Token, authority and the staged payload are all resolved **before** the stream opens, so a stale
token is a plain JSON 4xx and never a 200 whose only failure signal is buried in a frame.

**A streamed turn is a shared session, not this request's work.** The response is its first consumer;
other surfaces attach over `GET /events` (§7) and receive the very same frames. The caller going away
does not end it, and `DELETE /turns/{turnId}` from any of that person's surfaces does. A **buffered**
caller — no `Accept: text/event-stream` — runs outside that model: one whole answer, not attachable,
not stoppable from elsewhere, not queued.

---

## 4 · The command surface — `GET /commands`, `POST /commands/{name}`, `GET /tools`

The commands a person can type at the assistant. **The assistant runs every command it lists**, so a
client treats the catalog as authoritative rather than advisory: a name that appears in
`GET /commands` is a name `POST /commands/{name}` will honour.

`GET /commands` answers the catalog **filtered to the actions the caller holds** — a command they may
not run is absent, never listed and then refused — in the order a surface shows it. Each entry carries
`name`, `description`, `action`, `mutates`, and `options`; an option carries `name`, `description`,
`type`, `required`, `autocomplete`, and `values` when it offers a fixed set rather than free text.

Every assistant offers the baseline commands, needing the action that admits somebody to the
conversation at all; a deployment adds its own beside them and may leave any of them out.

| Command | What it does |
|---|---|
| `help` | answers the same catalog the listing does |
| `tools` | answers the same tools `GET /tools` does |
| `compact` | summarises the conversation in place to free up context |
| `new` | starts a fresh conversation (below) |
| `memory` | lists what the assistant remembers in this conversation (§5) |
| `think` | the thinking switch |

`POST /commands/{name}` takes `{ conversationId?, argument? }` and answers a result whose `command`
and `message` are always present — `message` being the one line a surface puts in the transcript —
plus whichever of these the command produced:

| Field | From |
|---|---|
| `conversationId` | `/new` — the conversation that now stands |
| `conversation` | `/new` — that conversation's listing row, so a client adopts it rather than composing one |
| `state` | a switch — the state it now stands at |
| `compaction` | `/compact` — `{ compacted, messagesCompacted, summary }` |
| `commands` | `/help` — the same catalog the listing answers |
| `tools` | `/tools` — the same tools `GET /tools` answers |
| `memories` | `/memory` — the memories, shaped as `GET /memories` answers them |

A switch given no `argument` **toggles**; `on`/`off` names a state. Anything else is a `400` rather
than a guess, for every command. An unknown command name is a `404` — this route is not a second way
to ask a question, so a client's typo surfaces as one instead of reaching the model. A command whose
action the caller lacks is a `403` naming the action. A listed command with nothing behind it is a
`501`, a fault in the deployment rather than a command that does not exist.

The command applies to the conversation the next turn with that `conversationId` would continue,
resolved the same way; a caller speaking into a conversation several people share acts on that one.

**`/new` answers which conversation now stands, and a client follows it there.** The offered
`conversationId` is required, and taken up only while it holds nothing — a surface that minted an id
and is asking for it to be brought into being. Sent from a conversation that has been spoken in, the
assistant starts a different one and names it, because "start a fresh conversation" cannot mean the
one it was typed in. Either way the answer is the conversation the next turn should carry, and it
comes back as the whole listing row (`conversation`) rather than only an id — including its **name**,
so the surface that started it shows what every other surface will read. In a conversation several
people share there is no other one to move to: `/new` clears it, which needs the deployment's action
for clearing a shared conversation as well.

The gate is re-checked at the POST rather than trusted from the listing: a client can post any name,
and the listing is a convenience, never the authorization.

`GET /tools` answers the tools a turn for this caller would be offered:
`[{ name, description, parameters: [{ name, description, required, type, allowedValues? }] }]`. It
takes no input — what is offered is the assistant's decision.

---

## 5 · Memory — `/memories`

What the assistant has written down about a person, which its model writes and reads with its memory
tools and the person reads, corrects and deletes here. A memory belongs to the **conversation's
owner**, never to one conversation: a person's chats share theirs, and a conversation several people
share owns its own. Which one a request addresses is resolved exactly as a turn resolves it, so a
caller can only ever reach their own — or, speaking into a shared conversation, that one's. A
deployment may give a conversation no memory at all: there `/memory` answers that nothing is
remembered, with an empty list, and every route here is a `409`, `Nothing is remembered in this
conversation.`

| Route | Answers |
|---|---|
| `GET /memories` | `[{ key, summary, body, writtenAt, source }]`, newest first |
| `GET /memories/limits` | `{ maxPerOwner, maxSummaryLength, maxBodyLength }` |
| `PUT /memories/{key}` | takes `{ summary, body? }`; answers the memory as written |
| `DELETE /memories/{key}` | `204`, whether or not there was one |

- **`key` is the whole update mechanism.** Writing an existing key rewrites it; a surface offering a
  rename is offering a write plus a delete. A key is sanitised the same way everywhere — letters and
  digits lower-cased, every other run of characters one hyphen — so a key read out of the listing
  addresses the row it was shown, and one typed in a person's own spelling lands on the same one. A
  key that sanitises to nothing is a `400`.
- **`summary` is the line every later turn reads**; `body` is detail read on demand. A missing
  summary, and either one over its limit, is a `400` naming the limit and what to do about it, in the
  same words the memory tools refuse the model with.
- **`source`** is `you` for a memory a person wrote or rewrote by hand and `conversation` for one the
  assistant drew out of a chat. Writing one by hand makes it the person's, correction included.
- **The cap counts memories, not writes.** A new one past `maxPerOwner` is a `409`; rewriting one at
  the cap is accepted, so somebody full can still correct a memory that is wrong.
- **The limits describe the host**, so an editor reads its counters from here rather than restating
  them.

---

## 6 · Confirmation notifications — `/push/*`

An action waiting on a person reaches their phone as a Web Push with Confirm and Cancel buttons once
they have walked away from every surface, and the outcome of one approved from the notification comes
back as a second push to the same device.

| Route | Takes | Answers |
|---|---|---|
| `GET /push/key` | — | `{ publicKey, enabled }` |
| `POST /push/subscribe` | `{ endpoint, p256dh, auth }` — `PushSubscription.toJSON()`'s shape | `204` |
| `DELETE /push/subscribe` | `{ endpoint }` | `204`, whether or not it was registered |
| `GET /push/devices` | — | `{ endpoints: [...] }`, this caller's registered browsers |
| `POST /push/actions/{handle}` | — | `{ ok, message }` — **anonymous** |

- **`publicKey` is the application server key** a browser subscribes against, fixed for the life of
  the host: a subscription is bound to it at creation. `enabled` is whether this host would send
  anything at all, so a settings screen can say the operator has it off rather than offering a toggle
  that achieves nothing.
- **A subscription is registered to its caller**, keyed by endpoint: a browser signed into a second
  account belongs to whoever registered it last. An endpoint that is not an absolute `https` URL, or a
  subscription missing a key, is a `400`. Unsubscribing reaches only the caller's own browsers.
- **`/push/devices`** answers only endpoints, which is all a browser can match its own subscription
  against.

### What a notification carries

The payload is encrypted to the browser (RFC 8291), so the push service routing it cannot read it:

```json
{ "kind": "confirmation", "title": "Restart factorio?",
  "body": "The assistant staged this and is waiting on you — you have about 5 minutes to decide.",
  "expiresAt": "…", "tag": "<deployment>-confirmation:<handle>",
  "confirm": "<button handle>", "cancel": "<button handle>" }
```

and, once an action approved from it has run:

```json
{ "kind": "outcome", "title": "Restart factorio — done", "body": "…", "tag": "<the same tag>" }
```

The outcome carries no handles, which is what a service worker draws it without buttons by, and its
tag is the question's, so the answer replaces the question on the shade. The tag's prefix is the
deployment's. A notification never carries the action's payload — nothing a host holds belongs in a
push service or an OS's notification shade.

### The buttons

`POST /push/actions/{handle}` is the one anonymous route: a service worker wakes on a push with no
page, no bearer and nothing it could sign with, so each button carries a handle of its own — one per
device per button, single-use, and dead with the action it points at. Taking one button voids the
other. It is **not** a way to act without authority: the person is re-resolved from what was recorded
when the action was staged, and what they may do is asked at the tap and again when the action runs.

It always answers `200`; every outcome is said in the body, because the caller is a service worker
with no user in front of it and no retry that could help:

| `ok` | `message` |
|---|---|
| `false` | `That notification is no longer valid.` — unknown, used or expired; a caller never learns which |
| `false` | `You are no longer allowed to run that action.` |
| `false` | `That action has already been handled or has expired.` |
| `false` | the deployment's own sentence, when its actions cannot be carried out from a notification |
| `true` | `Cancelled.` |
| `true` | `Confirmed — running the <verb> now. I'll let you know how it goes.` |

A deployment whose actions run only with a credential the approving person presents cannot carry one
out from a button, which presents none. Its Confirm answers why and takes nothing, so the action keeps
waiting to be approved where it was staged; its Cancel works as anywhere else.

A confirmed action runs detached from the request, because a service worker is terminated long before
a slow action finishes; what the answer claims is only what is known at the tap — that it was
approved and started. **Accepted by the push service is not shown on a phone**, and nothing here
claims the second.

---

## 7 · The conversation event stream — `GET /events`

A conversation can be open in more than one place at once — a panel in a tab, an installed app on a
phone, a chat bot's thread — and it carries state those surfaces show: which switches it stands at,
whether it exists, what its log holds. This stream is how they find out without asking each other.

`Accept: text/event-stream`, the caller's credential, and the stream stays open. It is
**caller-scoped**: it carries the caller's own conversations and nothing else, resolved the same way
every other read is.

The first frame names the stream:

```
event: hello
data: {"type":"hello","streamId":"3c8075be2cb94f1482dc473810db9a43"}
```

A client sends that id back as **`X-Assistant-Origin`** on the calls it makes. The events those calls
cause come back carrying it as `origin`, so a surface can tell its own echo from a change made
somewhere else and decline to apply what it has already applied. The header is optional everywhere;
a caller that sends none is simply not distinguished, which costs it one redundant re-read.

| Frame | Payload | Meaning |
|---|---|---|
| `conversation.switches` | `{ conversationId, origin, think, … }` | where the switches now stand — **effective**, resolved as the listing resolves them, so applying the frame lands exactly where a re-read would |
| `conversation.started` | `{ conversationId, origin }` | a conversation exists and is listable |
| `conversation.deleted` | `{ conversationId, origin }` | a conversation was soft-deleted and should leave the list |
| `conversation.activity` | `{ conversationId, origin }` | its log grew — a turn, or a compaction checkpoint |
| `conversation.feedback` | `{ conversationId, origin, turnId, rating, note }` | the verdict now standing on one turn; `rating` is `null` when one was withdrawn. Sent only for a write that landed |
| `turn.attach` | the whole state of a turn (below) | a turn started, or this stream is being redrawn |
| `turn.queue` | `{ conversationId, runningTurnId, queued: [{turnId, prompt}] }` | what is running here and what waits behind it |

### Turns are shared, and a stream attaches to one conversation

A turn runs at the assistant with its own lifetime, and every one of that person's surfaces can
attach to it — so the same turn is watched from more than one place, and any of them can end it.

**Turn frames go only to the streams attached to that conversation.** A stream says which one with:

```
POST /events/attach   { conversationId }      → 204
```

using its `X-Assistant-Origin` id to name itself. The state frames above keep going to **every**
stream, because they are about the chat list rather than about one conversation. Attaching answers
**on the stream** — `turn.attach` if something is running there, `turn.queue` naming no running turn
if not — never in the response body, so a surface renders from one source.

`turn.attach` carries everything that happened before this consumer arrived, and is also what a
consumer that fell behind is redrawn with rather than being fed deltas with a hole in them:

```json
{ "turnId": "t_…", "conversationId": "…", "prompt": "…", "state": "running",
  "text": "the reply so far", "thinking": null,
  "tools": [{ "id": "…", "name": "…", "state": "done", "summary": "…", "card": null }],
  "proposals": [ … ], "queued": [ … ], "done": null, "error": null }
```

After it, frames are the **verbatim** §2 vocabulary. A watcher's experience is not a reduced version
of the sender's, and the frames are produced once at the assistant, so two surfaces cannot be shown
different renderings of one turn.

**`POST /turn` with `Accept: text/event-stream` is itself an attach** — its response is the session's
first consumer and receives exactly those frames. Leaving detaches it; the turn keeps running.

```
DELETE /turns/{turnId}    → 204 stopped or cancelled, 404 unknown or not yours
```

Stop is a call rather than a disconnect, because a surface that is only watching holds no connection
to abort. Idempotent, and authoritative for everyone. It ends **that** turn; anything queued behind it
proceeds, and discarding one of those is the same call on its own id.

A conversation runs **one turn at a time**. A second prompt queues, up to three; a fourth is
`409 queue_full`. A queued turn re-derives its authority when it runs, never at enqueue — access
removed while it waited takes effect on it. The queue is in memory and dies with the assistant.

A stopped turn is recorded with the text it had already streamed, `outcome: "cancelled"` — so a
surface that watched it and one that reads it back afterwards describe it the same way.

**Only the switches travel by value.** Everything else names a conversation and stops there: a
transcript has one way to be obtained, and a second streaming path for it could drift from the first.
A client answers `activity` by re-reading the conversation, and `started` by re-reading the listing.

**Nothing is buffered for a stream that is not connected**, and there is no replay, no cursor and no
delivery guarantee — a client that reconnects **re-reads the listing**, which restates every
conversation's switches in one call and closes whatever gap the outage left. That is what lets the
stream be a plain optimisation: a surface with no stream at all is correct, just slower to notice.

A comment frame (`: ping`) every 20 seconds keeps the connection through a proxy's idle timeout, and
is the beat on which the caller's credential is **re-checked** — a stream held open does not outlive
the sign-out that was meant to end it.

---

## 8 · The speech surface — `GET /speech`, `POST /transcribe`

The other direction of `audio.delta`: a person speaking to the assistant rather than being read to. An
assistant has a voice when the harness behind it reaches a speech daemon; one without answers both
routes as an assistant that neither hears nor speaks.

`GET /speech` answers `{ "hear": bool, "speak": bool }` — whether this assistant can transcribe, and
whether it can synthesise. **Ask before offering the control, not after the attempt fails**: a microphone
button on an assistant with no voice is a recording nobody can read. The two are reported separately
because a client acts on them separately, and neither is derived from the other. The answer costs nothing
to produce and starts nothing.

`POST /transcribe` takes **one whole utterance as a raw request body** and answers `{ "text": "…" }`.

- **The body is 16kHz mono signed 16-bit PCM, little-endian** — whisper's native input — sent as
  `application/octet-stream`. Raw rather than a container: the sample rate is the contract, and a header
  restating it is a second place for the two to disagree. A browser has the decoded samples already and
  resamples in one pass over a buffer it holds.
- **The ceiling is three minutes** (5,760,000 bytes). Above it, and on an odd byte count — which is not
  the documented format, and would transcribe half a sample out for the whole run rather than fail — the
  answer is `400`.
- **An empty `text` is a `200` and a real answer**: the pass ran and found nothing recognisable, which is
  what a recording of a quiet room is. `502` is the pass not happening, `503` is an assistant with no
  voice. A client that folds those together tells somebody they said nothing when the truth is that
  nobody listened.
- **The transcript is returned, never sent.** Recognition is wrong often enough that a surface turning a
  voice note straight into a turn would ask the assistant things nobody said — so what comes back is a
  draft for the person to look at, and starting a turn is a separate call they make.
- **The recogniser is primed with the assistant's own names** — its servers, its films — which the
  assistant composes, because a recogniser knows English and not that a
  server is called `Ketchup`. It is not a client input: which names to name is the assistant's answer,
  and a client supplying one could steer a transcript.

---

## 9 · Compatibility

The contract version at the top of this document changes when a client must change with it.

**Additive, no version change:** a new frame type; a new optional field; a new route; a new command;
a new `verb`; a new `error.code`; a card lit on a tool that had none; a new `data` shape under an
existing card. All of these are safe because clients ignore what they do not recognise and fall back
to `summary`. A deployment's own additions are additive by the same rule.

**2.1** added `conversation` to the `/new` result and made `title` on a conversation row always
present (§ *A conversation is named by the assistant*). Neither obliges an existing client to change:
an unknown field is ignored, and a client still carrying its own name for an unnamed conversation
simply stops reaching it. It is recorded as a version because the guarantee runs the other way — a
client that renders `title` as given needs an assistant at 2.1 to have one to render.

**Breaking, requires a version change:** removing or renaming a frame, a field or a route; changing
the type of an existing field; making an optional field required; changing what an existing `verb`
or `error.code` means; rewording a refusal a client matches on.

Two rules are load-bearing enough to call out separately, because breaking either produces a
client that looks fine against a stale assistant and fails against a current one:

- **`token` is opaque.** No client parses, inspects or reconstructs it. It is a handle the assistant
  issued, not an encoding of the action, and only the assistant can say what it means.
- **`id` on `command.proposed` and on the tool frames is a correlation handle**, meaningful only
  within its own turn. Nothing persists it or treats it as a resource identifier.
