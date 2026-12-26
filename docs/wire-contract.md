# The assistant wire contract

**Contract version 5.0.**

The HTTP contract the assistant's front service serves to a browser or bot client. Clients consume it
on deploy cadences of their own, so the shapes here are the compatibility boundary: additive changes
are free, anything else is a version bump.

The **front** (`tks-assistant-front`, `src/Front`) is the one service every person's chat talks to, at one
address of its own; the paths here are relative to it. It signs the caller in, opens the one agent the caller's
site belongs to, and relays to the harness for that person (`harness-protocol.md`). **The frames are the
harness's own**: a turn's stream and a person's event stream carry the frames `harness-protocol.md` writes in §5,
"The stream", and §9.1, under the same names with the same fields, so a surface reads the same frames
whichever transport carries them. A product's own additions to a tool's card are documented by that product
beside its code and are additive to this contract by the rules of §13.

**How a caller authenticates.** Every route here, except `GET /health` and the anonymous `POST /push/actions/{handle}`
(§8), takes `Authorization: Bearer <token>`, the access token the person already holds for the product's site, and
answers `401 unauthorized` without a valid one. The front exchanges it at the identity provider for an `assistant`
token of the same person (RFC 8693), remembers the answer until it expires, and opens the agent whose audience the
provider says the site's token carried: **a site's token opens its own agent and no other**, whatever the page sends.
A caller never names an agent, and an agent header or query it sends is not read. The harness never sees the site's
token. The first time the front sees a person, and again when their grant has ended or gone unused, it starts the
standing grant it holds for them from their `assistant` token: the agents act under it when the person is not there.
A person who does not hold the agent's product's `assistant.use` is `403 not-entitled`.

**A front that signs nobody in.** A front configured with no identity provider takes no bearer token: every request is
its one configured person's, and opens the agent whose site its `Origin` is. A page the front serves itself
(`Front:PageDirectory`) is same-origin, and a browser sends its reads with no `Origin`: a request marked
`Sec-Fetch-Site: same-origin` opens the agent whose site is the front's own address. A request with neither, from a
program, opens the front's only agent (`400 agent-unknown` at a front with several). It answers this machine alone: a request naming a host that is not
a loopback name, from an origin that is no agent's, or from another site's page with no `Origin` (`Sec-Fetch-Site`
other than `same-origin` or `none`) is `403 not-local`, on every route.

A browser client names the person's time zone on every call as `X-Time-Zone`, an IANA id
(`Europe/Madrid`), absent where the browser names none. A zone the front does not know is no zone.

**CORS.** Each product site's origin is configured at the front and is the only origin allowed, with the request
headers `Authorization`, `Content-Type`, `X-Time-Zone`, `X-Assistant-Origin`, `Last-Event-ID` and `Accept`, on every
route. A bearer token is the only credential: no cookie is read, and no credentialed request is allowed.

`GET /health` takes no credential and answers `{ status, registered, agents }`: `registered` is true while the
harness holds the definition of every configured agent (of one, with `?agent=<id>`), and `agents` maps each agent's id
to the hash of the profile the harness runs it under, absent while it holds none.

`GET /agent` answers `{ id, name, profileHash?, readAt?, memory?, pastConversations? }`: the harness's `AgentInfo` of the agent
the caller's token reaches, and nothing of any other, with `problem` (why the harness's last read of the definition
failed) left out. `memory` is written only as `false`, for an agent whose definition turns the person's memory off: a
chat offers no memory page for it, or one with the switch of §5.3 alone. `pastConversations` is written only as `false`, where the assistant
searches no past conversations and there is no such switch. While the harness serves no such agent it answers `503`.

This document covers the **turn** (`POST /turn`) with its **attachments**, **cancel** and **reattach**, the
**conversations**, **memory**, the person's **profile**, the **commands**, what a person does when the assistant
asks before it acts (**answering an ask**, `/turns/{turnId}/permissions/{requestId}`, and the **saved approvals**,
`/permissions`) and about a change it made (**keeping or undoing it**, `POST /confirm`), **notifications** (`/notifications`, `/push/*`) and
the **event stream** that keeps a person's surfaces in step (`GET /events`), and **speech**: a reply
read aloud, a recording heard, a window scanned, a line said (`/speech/*`), and **review**: reading
conversations across people, for the people whose site token allows it (`/review/*`, §12).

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
- **The response commits `200` on the first byte.** A failure after that is an in-band `turn.error` frame,
  never a status code. A failure before it is an ordinary 4xx/5xx with a JSON body (§11).
- **A line beginning `:` is a keep-alive comment** carrying no data. Standard SSE parsers drop it. The
  harness's `heartbeat` frame is the same thing and travels as one: the front writes it as a comment line.
- **`seq` is the frame's position in its turn.** It ascends but is not contiguous: the front shows a
  client fewer frames than the turn has (heartbeats and an in-process host's `tool.called` are not shown). A client keeps the `seq` of the last frame it received and
  reattaches from it (§3).
- **What a surface is not shown, it never receives.** A change's `payload`, the agent's own record of how
  to reverse it, is removed from `tool.confirmation` and `confirmation.pending`.
- Frames and bodies are camelCase.

---

## 2 · The turn: `POST /turn`

Request body:

| Field | Meaning |
|---|---|
| `prompt` | required unless `answers` or `attachments` is given |
| `answers` | the person's answers to the questions the previous turn asked (§2.1): one entry per question, each `{ header?, question, labels, text? }`. A turn with none of `prompt`, `answers` and `attachments` is `400` |
| `attachments` | the ids of the caller's uploads the message carries (§2.2), in the order they were attached |
| `conversationId` | the caller's own id for the conversation; absent is `default`. At most 200 characters, and no `/`. It carries no identity: a conversation is always the caller's, so two people who use one id have two conversations |
| `messageId` | optional; makes the request idempotent. A message id the caller already used does not start a second turn: the response is the first turn's stream, replayed from the start |
| `style` | how the reply will be delivered: `"voice"` for one about to be read aloud, absent for the full written answer |
| `speak` | `true` to have the reply read aloud as it is written: the stream carries `audio.delta` frames (§10). Honoured only for a caller reading the stream; a buffered request is never read to |
| `speechFormat` | `"wav"` (the default; a browser decodes it as it is) or `"pcm"` (24 kHz mono signed 16-bit, for a voice channel). Any other value reads as `"wav"` |
| `delivery` | `"queue"` (the default) or `"steer"`: how the message reaches a conversation a turn runs on, below. Any other value, or one on a resume or a continuation, is `400` |
| `rewindThrough` | takes the conversation back to one of its turns before this turn starts (§4.3): the `recordId` of the last turn it keeps, or `0` to keep none. A value that names no turn the conversation shows is `400 rewind-unknown`; a negative one, or one on a resume or a continuation, is `400 bad-request`. A rewind's message is never held in a running turn's inbox: the turns running on the conversation are stopped and this one begins |

**`style` describes the surface, not the person**: one assistant serves both, and a bot sends `"voice"`
from a voice channel and nothing from a text channel under the same identity. It fails open: an
unrecognised value reads as the written answer, and a misspelt style is never a `400`. It reaches the
system prompt only; the tools offered and the caller's authority are identical in every style.

**Thinking is not a turn field.** It is a switch the conversation carries, set by the `think` command
(§6) and read when the turn runs, so two surfaces looking at one conversation cannot disagree about
what it is set to.

**Whether the person may draw is the front's to say.** The front tells the harness per turn, from the
`assistant` token's `assistant:images` action, and the model is offered `generate_image` only when it is set.
A body field naming a profile, context blocks, rules or switches is not read.

A conversation runs **one turn at a time**, and every message reaches it through its inbox
(`harness-protocol.md` §5.7). A message sent while a turn runs there, or while reports of its sub-agents wait to be told
(§4.2), is held: the answer is one `input.held` frame
(`inputId`, `delivery`, `conversationId`, `turnId`) and nothing more, or `202` with that object for a buffered caller.
A **steer** reaches the running turn before its next step, shown on that turn's stream as `input.delivered` at that
point, and the turn's reply answers it; a **queued** message waits for the turn to end and the harness then starts a
turn of its own for it, as the person, announced by `turn.started` like any other. A message with attachments or
answers is queued whatever `delivery` says. Past what the inbox holds the answer is `409 queue-full`.

### Frames

The turn's stream carries the harness's frames as they are, from `turn.admitted` to the one `turn.final` or
`turn.error` that ends it: `harness-protocol.md` §5 ("The stream") lists them with their fields. The ones a
surface draws are `turn.admitted`, `text.delta`, `text.reset`, `audio.delta`, `thinking.delta`,
`context.compacting`, `step.ended`, `tool.started`, `tool.progress`, `tool.success`, `tool.failed`,
`tool.confirmation`, `permission.asked`, `permission.replied`, `question`, `input.delivered`, `turn.gated`,
`turn.resumed`, `turn.preparing` (the model is on its way back: "Getting ready"), the `image.*` frames and `log.gap`. A surface ignores a frame it does not draw.

A turn ends with exactly one `turn.final` or one `turn.error`; no frame follows it. If the front loses its
connection to the harness mid-turn the stream ends with a `turn.error` whose `code` is `assistant_failed`.
`seq` is the harness's; the frame the front writes itself for that loss takes the next one.

A turn that opens while another is still ending on its conversation shows `turn.admitted` with `queuedBehind` and
`ahead`, and nothing more until that one ends.

A client that leaves a stream ends nothing: the turn runs on and can be reattached to.

### A tool's frames

`callId` pairs a call's frames. `tool.started` carries `arguments`, the JSON object the model sent, untouched.
Every call has one, then a `tool.success` or a `tool.failed`: the assistant's own tools (`remember`, `forget`,
`webfetch`, `web_search`, `question`, `read`, `write`, `edit`, `grep`, `glob`, `todowrite`, `skill`,
`tool_search`) start like any other. A step a running tool reports is a `tool.progress`
with the step's words in `text`, announced when it begins; there is no per-step completion frame, and the
tool's own `tool.success` or `tool.failed` ends the series.

`title` is the call as a person reads it: the tool's own title pattern filled from `arguments`
(`Console of DeepCave, run 0`, `Web search "core keeper datapath"`, `Skill troubleshoot`). It is absent
when the tool declares no title, or when an argument the title needs is missing; a client then names the
call from `tool`. `class` is the tool's class,
`read`, `search`, `fetch`, `write` or `reversible`, which a client counts calls by.

`text` is always present on `tool.success` and `tool.failed`: what the model was given. `tool.failed` means
the call failed, was refused, or was not answered in time; `text` then says why, and `refused` is true on a call
that was refused on a rule and did not fail. `outcome`, when present, is
one line the tool wrote for a person on what came of the call (`212 lines`, `stopped since 14:02`, `5
results`); the model never read it, and a client shows it beside the title, with `text` behind it.

`card` is present **only when the tool has a structured source**, and is omitted otherwise. This is
the never-fabricate rule at the wire: a tool whose output is plain text is text-only, and a tool
whose read failed or came back empty stays text-only rather than emitting a hollow card. `card` is
opaque JSON whose shape belongs to the product and its tool, except the memory card the assistant's own
`remember` and `forget` carry (§5); a client keys on `tool` to pick a renderer
and **falls back to `text` for a tool it does not recognise**. That fallback is load-bearing: it is
what lets a product light a card on a new tool without waiting for any client to ship.

### 2.1 Questions: `question` and `answers`

The assistant asks when the person must choose between real alternatives: a preference, a survey a
skill runs. The turn **ends** after asking: no turn is held open while the person thinks, and the
answer is their next `POST /turn`.

```
event: question
data: {"type":"question","seq":4,"callId":"tc_0","questions":[
  {"question":"Which kind of film tonight?","header":"Genre","multiple":false,"custom":true,
   "options":[{"label":"Thriller (Recommended)","description":"Tense, short."},{"label":"Comedy"}]}]}
```

| Field | Meaning |
|---|---|
| `callId` | the `question` call, or the agent tool's call, that asked; it also has a `tool.success`. The person's answers to a tool's question go to that tool, not through the model |
| `questions` | one to four, in the order to show them |
| `question` | the question's text |
| `header` | a short label (at most 30 characters) for a tab or chip; absent when there is none |
| `options` | two to six `{ label, description? }`, or none for a question answered in the person's own words; the recommended one is first, its label ending `(Recommended)` |
| `multiple` | `true` when the person may pick more than one; always present |
| `custom` | `true` when the person may answer in their own words, in place of or as well as picking; always present, and `true` for a question without options. A client offers a free-text field and adds no `Other` option of its own |

A client draws each question with its options, if any, as tappable choices (a single choice for `multiple:
false`, toggles for `true`), a text field when `custom` is true, and a way to send once every question
has an answer. It sends them as the next turn, in the same conversation, with an empty or absent
`prompt`:

```json
{ "conversationId": "c1", "answers": [
  { "header": "Genre", "question": "Which kind of film tonight?", "labels": ["Thriller (Recommended)"], "text": "nothing gory" } ] }
```

`labels` are the options picked, exactly as sent in the frame and in the order shown; `text` is what
they wrote and is absent when they wrote nothing. Each entry names its question by `question`, and by
`header` when the question had one. An entry with neither a label nor text, or more than four entries,
is `400`. A person who types a message instead of answering sends a plain `prompt`, and the questions
are left unanswered. Both may be sent together: the `prompt` leads the message.

The `question` frame appears only on a stream. A buffered caller (no `Accept: text/event-stream`) gets
the turn's `text`, which is empty.

### 2.2 Attachments

A person attaches pictures, text files and PDFs to a message. Each file is uploaded first, and the turn names
the ids the uploads answered.

| Route | Takes → answers |
|---|---|
| `GET /attachments/limits` | → `{ images, imageTypes, maxImages, maxImageBytes, maxImagePixels, imageTokens, maxTextTokens, maxTextBytes, documentTypes, maxDocumentBytes }` |
| `POST /attachments?name=<file name>` | the file itself as the body → `{ id, kind, name, mimeType, size }` |
| `GET /conversations/{id}/attachments/{attachmentId}` | → the attachment's bytes, of its `mimeType` |

**The limits say what a message may carry, now.** `images` is whether the model reads pictures at all;
without them `maxImages` is 0 and `imageTypes` empty, and a client offers text files only. `imageTypes`
are the picture formats an upload is taken as (`image/png`, `image/jpeg`): a client converts any other
picture first. A picture may be up to `maxImageBytes` and `maxImagePixels` (width times height), and a
message carries at most `maxImages`. Each takes `imageTokens` of the model's window, whatever its size.
**A client shrinks every picture to 2048 pixels on its longer side** before it uploads it, with the
browser's high-quality resampling, and never refuses a picture for its size. The model reads every
picture at a fixed budget, and its server's own downscaling of a larger one loses small text that a
picture shrunk first keeps (`tools/vision-check`: dense screenshots at twice the pixel density read 85%
of their values sent whole, 93% shrunk to 2048 first). A shrunk picture is a PNG or a JPEG, whichever is
smaller, and comes to a megabyte or so. A text file may be up to `maxTextBytes`, and the text files of one message
come to at most `maxTextTokens` together. A PDF (`documentTypes`, `application/pdf`) may be up to
`maxDocumentBytes`, and is never refused for its length. A client checks a file against them as it is attached, to
say so at once; the assistant checks again, and its check is the rule.

**An upload is taken as what its bytes are**, never its name or its content type: a PNG or JPEG
picture, a PDF, or UTF-8 text with no NUL byte (`kind` is `image`, `document` or `text`). A picture keeps its pixels, and
what a camera or editor wrote beside them (location, device, software, comments) is removed. Anything
else, a picture too large, a PDF that is damaged or locked with a password, or a text file too long, is
`400 attachment-refused` whose `error` is written
for the person and names the file; a text file too long says how to trim it. A body larger than any
upload is `413 attachment-refused`. `name` is the file's name as the person's device gave it, and is
what the model and the transcript call it.

**A turn names its uploads.** An upload is the caller's alone, and once a turn names it, it belongs to
that turn's conversation. A turn of a branch (§4.1) may name an upload of a conversation it is made from,
which stays tied to that conversation. A turn that names an id that is not the caller's upload, one of
another conversation, or one twice is `400 bad-request`; one whose files together are more than a message
carries is `400 attachment-refused`. Nothing is taken from a refused turn, so its uploads can be sent
again. A message may be its attachments alone. An upload no turn names is removed after an hour.

The model reads a text file as part of the message and each picture beside it. It reads a PDF as its text, the
way it reads a text file, page by page: its first pages while they fit in what the message's text files leave of
`maxTextTokens`, with a line saying how many of how many it was shown when that is not all of them. A PDF with no
text in it, a scan, is named to the model as one whose pages it cannot read. A picture of an earlier
turn stays in view while the conversation's context holds it; past that, the model is told it was
attached and is no longer shown, so it asks for it again rather than describing it.

**Reading one back.** The history lists each turn's attachments (§4), and the route above reads one for
the caller in the conversation a turn of which carried it, or in a branch made from that conversation;
anything else is `404 not-found`. The answer
never changes under its address and is cached as `private, immutable`; a text file is
`text/plain; charset=utf-8`. The route takes the caller's credential like any other, so a browser
fetches it and shows the result, rather than pointing an `<img>` at it.

### 2.3 Pictures

The assistant draws, when the host has an image daemon and the person's `assistant` token lists
`assistant:images`. A picture belongs to the conversation it was drawn for, as an attachment does, and is the person's
to keep or discard.

| Route | Takes → answers |
|---|---|
| `GET /images/presets` | → `{ available, presets, limits, undecidedDays }` |
| `POST /images` | `{ conversationId, job }` → `202 { imageId }` |
| `DELETE /images/{imageId}` | → `204`; withdraws a job that has not drawn its picture |
| `GET /conversations/{id}/images` | → `{ images }`, the pictures the conversation holds and those of the conversations it is branched from, oldest first |
| `GET /conversations/{id}/images/{imageId}` | → the picture's bytes, `image/png` |
| `POST /conversations/{id}/images/{imageId}/keep` | → `204` |
| `POST /conversations/{id}/images/{imageId}/discard` | → `204` |

**A job** is `{ preset?, prompt, aspect?, width?, height?, seed?, steps?, cfg? }`: the form's fields, and what the
model's call carries too. `presets` is `[{ id, label, square, landscape, portrait, maxPixels, defaultSteps,
defaultCfg }]` with each size as `{ width, height }`, the first the default; `limits` is `{ maxPromptLength, minSteps,
maxSteps, minCfg, maxCfg, minSide, maxSide, sideMultiple, maxSeed, maxJobs }`. `available` is false, and `presets` empty, when
the host draws no pictures now. A client builds its form from these and sends nothing the limits refuse; the assistant
checks again, and its check is the rule: a job that breaks a bound is `400 bad-request` whose `error` names each field.

**The person is `403 forbidden` on `GET /images/presets` and `POST /images` when their `assistant` token does not list
`assistant:images`**, and the client then offers no form. Reading, keeping and discarding the pictures they have is open to every
signed-in person. A host without a daemon answers `503 images-unavailable`, and too many of the person's jobs at once is
`409 queue-full`.

**A picture** is `{ id, conversationId, state, createdAt, expiresAt?, job, mimeType, size }`, where `job` is the job as it
ran (`{ preset, prompt, width, height, seed, steps, cfg }`, the seed included) and `state` is `undecided` or `kept`. An
undecided picture has an `expiresAt` and is removed then; a kept one lasts as long as the conversation. Discarding
deletes it at once. `conversationId` is the picture's home conversation, which a branch's picture routes are
addressed to. The bytes never change under their address and are cached `private, immutable`; a client fetches them
with the caller's credential, as it does an attachment.

**In the thread**, a call of the assistant's `generate_image` tool carries the picture as its `card` (on the live
`tool.success` and in the history), and so does a job the person submitted, which is recorded as a turn whose one call is
`generate_image`. The card names the job; whether its picture still exists is what `GET /conversations/{id}/images`
answers, and a picture that is not there is shown as the job with a placeholder. `image.kept` and `image.discarded` on
the event stream (§9) keep every surface of the person in step.

### `turn.final` and `turn.error`

`turn.final` carries the assembled reply in `text`, optional `usage`
(`{ promptTokens, cachedTokens?, responseTokens, usedTokens, contextWindow, remainingTokens }`) and
`recordId`. `recordId` is the id the turn was recorded under in its conversation, so a client can
rate it (§4) without inferring which turn was the last; it is not the `turnId` of `turn.admitted`, which
addresses the live turn; it is **`0` when the turn could not be recorded**, which a client reads as "not
addressable" and offers no action on. `text` is empty when the turn ended on a tool result that asked
to end it and wrote nothing. `outcome` is `ok`, `capHit` when the turn stopped itself (the loop guard or its step
limit ended it, and `text` says why) or `empty` when the model wrote nothing. `past` lists the turns of past conversations the reply
drew on, at most three and one for a conversation, each a `PastTurn` (§5.3) a chat shows a card for under the reply; it is empty when
the reply drew on none.

`turn.error.code` is a coarse closed bucket; `message` carries the detail:

| Code | Meaning |
|---|---|
| `assistant_failed` | the loop or the model failed, or the connection to the assistant was lost |
| `cancelled` | the turn was cancelled (§3) |

A code is never narrowed to something that overstates what is known. A client that meets an
unrecognised code renders `message`.

### A reply that was reviewed

The harness checks a reply before the turn ends: a promise or an offer to look something up instead
of looking, an offer to act instead of acting, and a run of four or more digits that appears nowhere in what the
turn was given. A reply that fails is written again, at most twice a turn:

- the rejected attempt's `text.delta` frames have been sent, followed by a line in italics that says it is
  being checked again (`*(Correction — that reply named something no tool returned. Checking again.)*`),
  then a `text.reset` frame, whose `hook` names the check that asked (`title` is for the person). A client clears the reply it has drawn, and the next attempt's text follows,
  often after tool frames of its own. `turn.final`'s `text` and the conversation's record hold only the last attempt,
  so a client that does not know `text.reset` still ends on it when it draws `turn.final`'s `text`;
- when the second attempt has the same fault the reply ends with a bold `**Correction — ...**` paragraph
  naming what was unsupported (`**Correction — not from any tool result in this turn: 2024.**
  Treat those as unverified.`), drawn as ordinary text.

A reply read aloud has already spoken the sentences of the first attempt it completed; the sentence it
was still writing is dropped.

### The buffered form

Without `Accept: text/event-stream` the answer is one object once the turn ends:

```json
{ "text": "Terraria is running.", "completedAt": "2026-10-09T14:03:00Z", "usage": { }, "turnId": 412 }
```

A turn that fails is `502` with `{ "error": "<message>", "code": "assistant_failed" }`, and one that was
cancelled is `409` with code `cancelled`. A buffered caller that goes away leaves its turn running.

---

## 3 · Reattach and cancel

A turn is addressed by the `turnId` of its `turn.admitted` frame, and only the person who opened it can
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
`firstSeq`: the reader has missed the frames between and takes the `turn.final` text as the whole reply. A
turn past its retention is `404 turn-unknown`.

**Cancel** ends the turn: the stream finishes with a `turn.error` whose `code` is `cancelled`, and any tool the turn is running
is cancelled. It is a call rather than a disconnect, because a surface that is only watching holds no
connection to abort. Cancelling a finished turn is `204`; an unknown turn, or another person's, is
`404 turn-unknown`. A stopped turn is recorded with the text it had already streamed, so a surface that
watched it and one that reads the conversation back describe it the same way.

### 3.1 A turn running on another surface

A person can have the assistant open in several places, and a turn opened in one is visible in the rest.

- The **event stream** (§9) carries `turn.started` and `turn.ended`. A surface that sees a `turn.started` it
  did not open (its `turnId` is not one of its own) shows the conversation busy, with the prompt and who
  sent it, and follows the turn by its `turnId` as below. `turn.ended` clears it.
- A surface that opens after the turn began lists what has not ended with `GET /turns`: `{ turns: [{
  turnId, conversationId, prompt, startedBy, startedAt, state, queuedBehind? }] }`, oldest first, `state`
  being `running` or `queued`.
- **Following** is `GET /turns/{turnId}/events?after=<seq>`, the same stream the opening surface reads,
  replayed from `after` (0 for all of it), so the second surface draws the reply frame by frame from
  wherever it joined. It works for a turn opened before the front restarted, too. `DELETE /turns/{turnId}`
  cancels it from any surface. Both are the person's own turns only; another person's answers `404
  turn-unknown`.
- A message sent to a conversation that is already answering a turn **is held in its inbox**, and every surface
  sees it there: the event stream carries `inbox.updated` with the whole inbox whenever it changes, and
  `GET /conversations/{id}/inbox` answers `{ inputs: [{ inputId, delivery, text, messageId, attachments, createdAt }] }`,
  oldest first. `PATCH /conversations/{id}/inbox/{inputId}` with `{ delivery }` switches one between steer and queue
  (one with attachments or answers stays queued), and `DELETE` cancels it; both answer `204`, and cancelling what is
  no longer held changes nothing. A row with a `source` of kind `subagent-report` is a sub-agent's report that waits for the
  others (§4.2), which both leave as it is: a surface offers neither for it. Stopping the running turn leaves the inbox as it is. A delivered steer is in the
  turn's record as `steers` (§4), drawn as the person's message within the answer it reached.

---

## 4 · Conversations

A conversation belongs to the agent and the person. An id in a path reaches only the caller's own; an
id the caller has no history under reads as an empty one, never as somebody else's.

The routes of §4 to §6 are relayed to the harness for the signed-in person alone. An address that is not a
route of this contract is `404 not-found`, whoever asks.

| Route | Body → answer |
|---|---|
| `GET /conversations` | → `{ conversations: [ConversationInfo] }`, most recently active first |
| `POST /conversations` | `{ conversationId? }` → `ConversationInfo`; `201` when created, `200` when the caller already had it. Without an id one is minted |
| `GET /conversations/{id}` | → `{ id, think, entries: [..], branchedFrom?, branches: [..], subagent?, subagents: [..] }`, oldest first (§4.2) |
| `POST /conversations/{id}/branches` | `{ conversationId?, throughRecordId? }` → `ConversationInfo` of the branch; `201` when created, `200` when the id already is that branch cut at the same turn. Without an id one is minted. `400` when `throughRecordId` is not a turn the conversation holds, or the id names another conversation; `404 not-found` for an unknown conversation |
| `PATCH /conversations/{id}` | `{ title }` → `204`: names it. The name stands as its title until a blank one takes it back. `404 not-found` for an unknown conversation |
| `DELETE /conversations/{id}` | → `204`. Ends what the conversation has going, its monitors included, and takes it from the list, with what was told of it in the notifications. For an agent whose host erases what is deleted it is gone, with its files, its sub-agents and its monitors; for any other every turn stays recorded, and a later turn in it brings it back |
| `POST /conversations/{id}/turns/{recordId}/feedback` | `{ rating?: "up"\|"down", note? }` → `204`. No rating withdraws a verdict; a note is kept on `down` only. `404 not-found` when the turn is not in that conversation or one it inherits (§4.1) |
| `GET /conversations/{id}/context` | → `{ countAvailable, lines: [{ key, tokens, count? }], tokens?, windowTokens, reserveTokens, freeTokens?, running, measured? }`. What is in the conversation's context window now, itemized. `lines` holds every key, in this order: `system-prompt`, `product-instructions`, `base-tools`, `product-tools` (the deferred ones included), `skills` (the catalog and the skills loaded), `memory`, `summary`, `messages`, `replies`, `tool-calls` (every tool round trip but a skill's, calls and results) and `images` (`count` is how many). Every line is counted by the model's own tokenizer over the prompt its chat template renders, template wrapping included, so the lines add up to `tokens`, the size of the request the model reads, which is what the context fitter decides from; the images are the backend's per-image cost. A backend that cannot count (`countAvailable` false) gives `lines` empty and no `tokens` or `freeTokens`. `running` says the figures are those of the request the conversation's running turn is working on, its tool results so far included; otherwise they are the request its next turn would open with, before that turn's own prompt. `reserveTokens` is the window's share kept for the reply, and `freeTokens` is the window less the reserve less `tokens`, never below 0. `measured` is the backend's own count of the latest request (`TurnUsage`), absent when it has counted none. `503 agent-unavailable` when the agent has served no definition yet |
| `POST /conversations/{id}/compact` | `{}` → `{ compacted, messagesCompacted, summary }`. Summarises the conversation in place to free context, under the agent's current profile. A conversation with too little history is `compacted: false`; a model that fails is `503` and the history is untouched |

`ConversationInfo` is `{ id, title, createdAt, lastActivityAt, turnCount, think, branchedFrom?, subagent?, subagentsWorking, subagentAsking }` (the last three are §4.2's). `think` is the
switch the next turn would use, already resolved against the assistant's default, so what a client
shows is what the next turn will run on. A surface displaying it states what it read, never what it
last remembered, since any other surface may have moved it since.

**`title` is never null.** It is the conversation's first prompt on one line, shortened, and a
conversation that holds no turn yet is called **`New chat`**. Naming is the assistant's, not a client's,
because a null is a word each surface has to invent and they invent different ones. A client renders
`title` as given and shortens nothing.

A history entry is `{ kind, createdAt, startedAt?, recordId, conversationId?, turn?, edited?, checkpointSummary?, review?, rule?, feedback? }`:

- `kind` is `turn`, `checkpoint` (a compaction wrote it), `review` (what a memory review of the
  conversation remembered and forgot, §5) or `rule` (a change of the conversation's own rules, §7.1). `recordId` is the id a `turn.final`
  frame reports as its `turnId`, and what the feedback route names; it is `0` on a checkpoint, a review and a rule.
- A `rule` entry carries `rule: { permission, title, allowed }`: the permission the conversation allowed here (`allowed` true) or took
  back, `title` as it was offered (empty with `permission` `*`, every ask). `createdAt` is when it changed. A surface draws one
  among the turns as an event line ("Allowed here: restarts · 8:20 PM", "No longer allowed here: restarts · 8:21 PM"). Every change is
  an entry.
- A `review` entry carries `review: { remembered: [ReviewedLine], forgotten: [ReviewedLine] }`, a `ReviewedLine` being `{ key, text, from? }`, `key` the memory's key
  and `from` the memory source `{ kind, at, recordId?, messageId?, title? }` (§5). `createdAt` is when the review ended. A review that wrote
  nothing leaves no entry. A surface draws one as an event line ("Remembered 3 things and forgot 1") that opens the lines with their sources.
- A turn is `{ prompt, attachments, final?, think, thinking?, tools: [{ tool, arguments, title?, class?, summary, outcome?, card?, isError, refused, durationMs, confirmation?, permission?, questions? }], usage?, outcome, unattended?, source?, silent?, memories, pastFound: [PastTurn], past: [PastTurn], steers: [{ text, messageId?, at, after, replyAt? }], gates: [{ gate, open, after, at }], resumes: [{ after, at }] }`, where `steers` lists the messages the person steered into the turn while it ran (§2), `after` being how many of `tools` had answered when each reached it and `replyAt`, on one taken while the reply was written, how many characters of `final` stood before it; `gates` the times a stop gate sent the reply back (`gate` is `todo`, `open` the todo items still open), and `resumes` the times the turn picked up after a restart.
  `pastFound` is what the turn's `past.found` frame carried and `past` what its `turn.final` did (§5.3), as the conversations they name stand now.
  `attachments` is the files the message carried, `[{ id, kind, name, mimeType, size }]` in the order
  attached and empty when there were none; each reads back by its `id` (§2.2).
  A tool carries the field names of the live frames, with the tool's `result` as `card`. A tool that
  made a change carries `confirmation`, the change's `{ handle, kind, verb, subject, target, summary, expiresAt, edits? }`
  and, once it ended, `resolution: { status, result?, at }` (§7). A tool that asked the person carries
  `permission`, `{ request: { requestId, permission, patterns, title, summary?, edits? }, reply, message? }`, so a
  transcript shows what was asked and how it was answered. A tool that put questions to the person in place of a result
  carries them as `questions`, `[{ question, header?, options: [{ label, description? }], multiple, custom }]`, as its
  `question` frame carried them (§2.1), so a reloaded conversation draws the question card again. A record may hold a `confirmation` of another `kind`,
  which a client shows as ended. `outcome` is `ok`, `error`, `capHit`, `cancelled`, `empty`, `interrupted` (cut off after it wrote steps,
  and ended when the next message arrived) or `unfinished`. `unattended` is `true` on a turn nobody started, `source` is
  what started it (`{ kind, id, title }`), and `silent` is `true` on an unattended turn whose whole reply was `[SILENT]`,
  which a surface folds into one quiet line.
- `feedback` is `{ rating, note?, at }`.
- `edited` is `true` on the first turn after a rewind that took turns back (§4.3) when its prompt or attachments differ from
  the first turn the rewind took back, and absent otherwise (a retry sends the message unchanged); a surface marks that
  message Edited.
- `conversationId` is present on an entry a branch inherits (§4.1): the conversation that holds it, which
  feedback and a decision on the entry's changes are addressed to.

### 4.1 Branches

A branch is a conversation made from another, holding the original's turns through a **cut** and
continuing from there. A person who forks a conversation at a message branches it there and sends what
they send next to the branch as an ordinary turn (`POST /turn` with the branch's `conversationId`). The
original stays exactly as it was.

- `throughRecordId` is the `recordId` of the last turn the branch keeps, one the conversation holds, its
  own or inherited. Absent keeps nothing.
- `branchedFrom` is `{ conversationId, title, deleted, throughRecordId? }`: the conversation the branch came
  from, what it is called and the cut. When that conversation is deleted `conversationId` and `title` are
  empty and `deleted` is `true`. It is absent on a conversation that is not a branch.
- `branches` on a conversation's history is `[{ conversationId, title, throughRecordId? }]`: its own
  branches that are not deleted, oldest first. A surface places a branch's marker under the message that
  follows its cut.
- A branch's history is the original's entries through the cut, then its own. The assistant answers a
  branch as if what came after the cut had never been said, but the world is not rewound: what the
  original changed after the cut and that still holds (a change not undone) is told to the assistant on the
  branch's first turn. A surface that warns before it sends
  computes the same from the history it holds.
- A branch lists once it holds a turn of its own, under its own first prompt.
- A verdict on an inherited answer and a decision on an inherited change are the original's: they read
  the same from every conversation that holds them.

### 4.3 Rewinds

An edit or a retry takes the conversation itself back to a message and sends again, with no second conversation:
`POST /turn` with `rewindThrough` (§2). The assistant stops the turns running on the conversation, then records the
rewind as the new turn begins, and the turn is the first after it.

- What came after the cut leaves the history, the replay and the model's context, as a branch's reads stop at its cut;
  a checkpoint after the cut stops applying. Rewinds compose. The turns stay recorded: a verdict on one, the stats and
  the review across people keep them, and the memory review counts only the turns the conversation shows.
- The turn after a rewind that took turns back is `edited: true` in the history when it differs from the message it
  replaces, and unmarked when it sends that message again. The conversation's title is the first
  prompt of the first turn it shows.
- The world is not rewound: a change a taken-back turn made or kept, a proposal it confirmed, and the monitors
  and sub-agents it made keep standing, each with its own Stop. The assistant is told on the first
  turn after the rewind, and a branch that was taken back is told both what holds from its original and what holds from the
  rewind, each under its own lead line. A surface that warns before it sends computes the list from the history it holds: a call's
  `confirmation`, and the card of a call that made a monitor or a sub-agent, on the `tools` of the turns
  after the cut.
- `conversation.updated` with `change: "rewound"` tells the person's other surfaces to read the conversation again.

---

### 4.2 Sub-agents

The assistant hands part of its work to a sub-agent: a conversation of the same assistant, started by a `subagent` tool call
of its parent, with the parent's rules, one level deep and at most ten working at once. The call returns at once; each
time the sub-agent goes idle its parent is sent its whole last answer as a report. Reports wait in the parent's inbox until
none of its sub-agents works any more, ten minutes at the most, and then start one turn that answers them all. A message
the person sends meanwhile has that turn start at once and is held behind it: its answer is `input.held`, though no turn ran
when it was sent, with that turn's `turnId`. A sub-agent is a conversation like any other: the person opens it, messages it and stops it
(`DELETE /turns/{turnId}`); stopping its parent's turn stops it too.

A sub-agent is a `SubagentInfo`:

```
{ id, parentId, parentTitle?, description, prompt?, state, step?, maxSteps?, followUp?, turnId?, ask?, reason?, limit?, steps?,
  createdAt, reportedAt?, stoppedAt?, parentTold?, unattended?, asked? }
```

- `id` is its conversation id. `description` is its label and, in the list, its `title`; `prompt` and `parentTitle` are
  present on its own history only, for "From the assistant in <parent>" and its quoted task.
- `state` is `working` (`step` of up to `maxSteps`; `followUp` while it works again after a report or a stop), `waiting`
  (`ask` is the permission request of a call of its run; it is answered with `turnId` and `ask.requestId` on the route of
  an ask, §7.1, from the parent's chat or the sub-agent's own, and either answer ends it in both), `reported`
  (`reportedAt`), `partial` (`reportedAt`; a limit ended its run before the work was done, and `limit` is which: `steps`, the
  most steps a run may take, with how many it took in `steps`, or `loop-guard`, the guard against a run that repeats itself), `failed` (`reason`) or `stopped`
  (`stoppedAt`; `parentTold` when the person stopped it alone, so its thread reads "Stopped by you; the parent is told").
- The call's tool card in the parent's turn is the sub-agent as it stood then; a follow-up's card carries `asked`, what the
  assistant asked it again. A call refused at the cap, or a `sessionID` that is no child of the conversation, is a failed
  tool call whose `summary` is the reason. The card's live state is the entry of `subagents` with the same `id`, kept in step
  by `subagents.updated`.
- Reports are the parent's next turn, with `source: { kind: "subagent-report", title, attended?, reports }`, `title` being the
  reports' titles joined by commas. `reports` is a list for one report as for many, oldest first, each
  `{ id, title, state?, limit?, steps?, text?, reason?, told? }`: `id` and `title` are the sub-agent's and its description, `state` is
  `reported`, `partial` (with `limit`, and `steps` as above), `failed` (with `reason`) or `stopped`, `text` is the sub-agent's whole last answer or
  what it had written when it failed (absent on one that was stopped, or failed before it wrote anything), and `told` is what the person
  wrote to the sub-agent since its last report, each message as they wrote it. An inbox row carries the same `source` with its
  one report; the `source` of `turn.admitted`, `turn.started` and the history turn holds every report the turn was started by.
- The end of background commands is a turn with `source: { kind: "shell", title, attended?, reports }`, each report being
  `{ id, title, text }`: the command's id, the command on one line, and how it ended with its output.
- A sub-agent's own turns carry `source: { kind: "subagent", id, title, text }`, `id` being the parent's conversation id and
  `text` the prompt it was given.
- The list nests each sub-agent under `subagent.parentId`. A parent's row carries `subagentsWorking`, the sub-agents working
  or waiting on the person, and `subagentAsking`, true while one has an ask waiting.

## 5 · Memory: `/memories`

What the assistant knows of a person because it was told, saved or handed something: the lines its model writes with
its memory tools, and the entries the person writes, shares, corrects and deletes here. **Memory is one set per person
and agent**: an agent reads and writes only the entries its own id wrote, and this route lists those. The person's
core profile (§5.1) is the one thing the agents share.

| Route | Answers |
|---|---|
| `GET /memories` | `{ memories: [{ key, summary, body, until?, expired, always, files, read, proposedDay?, writtenAt, source, plugin, from?, conversation?, pastMayHold?, private }] }`, newest first |
| `GET /memories/{key}/files/{fileId}` | the file's bytes with their type |
| `GET /memories/limits` | `{ maxSummaryLength }` |
| `PUT /memories/{key}` | takes `{ summary, body?, until?, always?, attachments?, private?, sealedBody?, sealedFiles? }`; answers the memory as written |
| `DELETE /memories/{key}` | `204`, whether or not there was one |

- **`key` is the whole update mechanism.** Writing an existing key rewrites it; a surface offering a
  rename is offering a write plus a delete. A key is lower-cased and reduced to letters, digits and
  single hyphens, so a key read out of the listing addresses the row it was shown, and one typed in a
  person's own spelling lands on the same one.
- **`summary` is the entry's one line**, what the memory block shows and a search lists; `body` is the whole of what
  is kept, of any length, read on demand. A missing summary, or one over its limit, is a `400` naming the limit.
- **`always`** says every later turn reads the entry; left out, it does. What a person shares is written with
  `always: false`, and the assistant finds it with `recall` when a request needs it.
- **`until`** is the entry's last day, `yyyy-MM-dd`. Past it the entry is `expired`: kept, out of the block, and read as
  expired. A day that is not one is a `400`.
- **`proposedDay`** is a day a reading of the entry's pictures found, waiting on the person's answer
  (`docs/harness-protocol.md` §10). Answering it, and telling the reminder an accepted day makes, belong to a surface that
  reads pictures into entries; this front does neither.
- **`source`** is `person` for a memory a person wrote or rewrote by hand and `conversation` for one the
  assistant drew out of a chat. `plugin` is the id of the agent that wrote it.
- **`from`** is where a line the assistant saved came from, `{ kind, at, recordId?, messageId?, title? }`: `kind` is `message`
  (a message of the person) or `result` (the result of a tool call, `title` naming the call), `at` is when it was sent or
  written, `recordId` is the history entry that holds it (§4, absent while that turn is still running) and `messageId` the id the
  message was sent with. A surface draws it as "From your message at 8:04 PM" or "From the result of <title> at 8:04 PM".
  It is absent on a line written by hand, on one a turn nobody started saved, and on one saved before lines named a source.
- **The memory review.** After every tenth turn the person started in a conversation (one that ended with a reply; a turn
  nobody started neither counts nor is reviewed), once its answer is delivered, the harness asks the model in the background what the
  conversation shows that is worth remembering, on the conversation's own prompt (the same system prompt, tools and
  history) with at most 16 requests, and nothing it says is written to the conversation. It may call only `remember` and
  `forget`; every other call is refused. There both name a short exact `quote` from a message of the person or a tool result
  in the conversation, and the line records the entry that holds it as its `from`; a quote the conversation does not hold is
  refused. In a turn the person is talking to, `quote` is left out and a line records the turn's own message. The review never writes the
  person's profile. A review that remembered or forgot something leaves one `review` entry in the conversation's history (§4)
  and a `conversation.updated` event with `change: "reviewed"`; the review count starts again from every review, whether it wrote
  or not. A host may withhold a conversation from review.
- **Nothing caps the memory.** A person holds as many entries as they write or share, each as long as it is.
- **`attachments`** names the person's uploads (§2.2) to keep with the entry as its `files`, in place of any it had;
  left out, its files stay. A file is read back by its id. A PDF's text is put into the entry's `body`, after the body
  the write gave, each page under a line `--- Page <n> ---`; a scan adds nothing, and the entry keeps its file.
- **The same thing shared again is not kept twice**: a write whose body and files match an entry's moves that entry
  to the top and answers it, under its own key.
- **Forgetting erases.** What a forgotten key said leaves the harness's store with its files, and the assistant's
  results that showed it read that it was forgotten; where it stood beside a message, it leaves. Only that it was forgotten
  stays. The turns that hold it leave the search of the past conversations (§5.3). `pastMayHold` is true on an entry whose turns
  the harness does not all know: a surface says "A past conversation may still hold it." before the person confirms.
- **The hosted harness keeps no private entry.** A private entry's text and files are sealed by the person's device with
  a key only it holds, and a key the server held would protect nothing from the server, so a write with `private: true`
  is a `400` saying private entries are kept only where the device seals them. No entry this route lists is private, and
  the assistant never offers to open one. An app that carries the harness keeps them (tks-assistant's
  `docs/native-interface.md`).
- **The limits describe the assistant**, so an editor reads its counters from here rather than
  restating them.
- **A memory the assistant writes or forgets is seen where it happens.** The `tool.success` of a
  `remember` or `forget` that changed the memory carries
  `result: { kind: "memory", action, key, summary }`, `action` being `remembered` or `forgotten` and
  `summary` the memory's line as written or as it stood. The conversation's history keeps it as the
  call's `card`. A call that was refused, and a `forget` whose words no single line holds, carry none.

### 5.1 · The person's profile: `/profile`

What the person set about themselves: the fields of their profile this agent reads, typed (a name, a home, the
people close to them), which every turn reads and the assistant never writes. The core fields (what to call
them, their languages and time zone, how they want answers) are shared by every agent; each agent reads the base
fields of the groups it names and its own fields, which only it reads (the harness protocol, §10.1). The chat
shows and sets them in its settings.

| Route | Answers |
|---|---|
| `GET /profile` | `{ fields: [{ key, label, type, group, question, options?, deviceOnly? }], facts: [{ key, value?, entries?, writtenAt, plugin }] }`, the fields grouped as the harness gives them |
| `PUT /profile/{key}` | takes `{ value }`, or `{ entries }` for a list field; answers the fact as stored |
| `DELETE /profile/{key}` | `204`, whether or not it held something |

- **A value is stored in its type's form**, and one in another form is a `400` naming the form: a date
  `yyyy-MM-dd` (or `MM-dd`), a time `HH:mm`, hours `HH:mm-HH:mm`, a choice one of its `options`.
- **A field the agent does not read is `404`.**

---

### 5.2 · What is kept: `/holdings`

| Route | Answers |
|---|---|
| `GET /holdings` | `{ conversations, attachments, memories, memoryFiles, monitors, bytes, limitBytes? }`: what the assistant keeps of the caller for this agent, and the most their files may take |
| `DELETE /holdings` | erases all of it, for good, and answers the same of what is still there. What they are answered on its way is stopped first. Their profile, their registered devices and their standing sign-in stay, since they serve every agent. It may be sent again, and finds what the first left |

Both are for whoever holds the application's `assistant.use` or its `own.delete`, and deleting asks for `own.delete`, so a person the assistant
was taken from can still take away what it kept. An upload or a memory's file past `limitBytes` is refused `409` `storage-full`.

### 5.3 · Past conversations: `/past-conversations`

The assistant finds what was said in the person's other conversations with it, and shows where. The search is one set per
person and agent, as the memory is. What was forgotten, what was private and what was deleted is not found (the harness protocol, §10.5).

| Route | Answers |
|---|---|
| `GET /past-conversations` | `{ on, conversations, since?, reading? }` |
| `PUT /past-conversations` | takes `{ on }`; answers the same; `409 past-conversations-off` where the assistant searches none |

- **`on`** is the person's switch for this agent, on until they switch it off. Off empties the search; on reads what is stored again.
- **`conversations` and `since`** are what the search holds: how many conversations, and when the oldest of it was said.
- **`reading`** is `{ read, of }` while conversations that were stored before are still read, a little at a time while nobody uses
  the assistant, and absent when all are. A surface that shows it asks again while it stands.
- **A `PastTurn`** is `{ conversationId, recordId?, title, at, said?, deleted? }`, one turn of a past conversation. A chat shows a
  card with the conversation's `title`, the day of `at` and the person's words, `said`, and opens the conversation at the history
  entry `recordId` (§4). With no `recordId` the conversation shows the turn no more: the card opens it as it stands. `said` is absent
  then, for a message that was a file alone, and while the search is off. `deleted` is true when the conversation was deleted since: the card says so and opens nothing. `title` is
  then empty where deleting erases, and also when the message the conversation is called after was forgotten; the card then says "Past
  conversation". A turn that was forgotten since is in no list.
- **`past.found`** (`{ turns: [PastTurn] }`) comes once, before the answer, on a turn whose message past turns answer: a chat shows it as a
  step ("Looked through past conversations"), as it shows a `search_conversations` call.

## 6 · Commands: `GET /commands`, `POST /commands/{name}`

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

`GET /tools` answers the agent's tool catalog, the same for every person: `{ tools: [{ name, description, class,
deferred, parameters }] }`, from the definition the assistant read, a tool the agent hides or an operator switched off
left out. A person who
may not run a tool is refused when the model calls it, with a result that names what they lack. `GET /skills` answers
`{ skills: [{ name, description }] }`, without the skills' instructions. Both are `503 assistant-unavailable` before the
assistant has read the agent's definition.

`GET /tools/switches` answers every tool the agent's model may be offered, the assistant's own and the agent's, with the
operators' switch of each: `{ tools: [{ name, description, group, on, switchable, by?, at?, standing? }] }`
(`harness-protocol.md` §3.0). `PUT /tools/switches/{tool}` with `{ on }` switches one for every person of the agent,
from each conversation's next turn, and answers the list as it stands after. Both take the action `GET /models` takes,
and are `403 forbidden` without it, so a client reads the list to learn whether to draw switches. A switch is written to
the front's journal with who made it.

`GET /hooks` answers the agent's hooks, and `PUT /hooks/{name}`, `POST /hooks`, `PUT /hooks/{name}/text` and `DELETE /hooks/{name}`
switch, write, rewrite and remove one, each answering the list as it stands after (`harness-protocol.md` §3.0). `POST /hooks/try` asks a
hook as it stands in a form about a call or an answer that never happened, and keeps nothing. They take the same action and are journaled alike.

---

## 7 · Asks and changes

An action that changes something reaches the person in one of two ways.

### 7.1 An ask: `POST /turns/{turnId}/permissions/{requestId}`

A call that would act asks first, from inside the turn, as OpenCode's tools do (kgsm-docs decisions 0110 and
0114). The agent's rules for the person, their saved approvals and the agent's defaults decide whether the
call runs without asking, is refused, or asks the person; the turn's stream then carries `permission.asked`
and the call waits, for as long as the turn lasts, until the person answers. The frame's `request` is:

| Field | Meaning |
|---|---|
| `callId` | the call that asks, as in `tool.started` |
| `requestId` | names the ask; what the answer's route takes |
| `tool` | that tool's name |
| `permission` | what is asked for, by convention the tool's name |
| `patterns` | what the call acts on (a server, a file); empty for the tool as a whole |
| `always` | what an `always` answer allows from then on |
| `title` | the action as a person reads it: "Stop Valheim" |
| `summary` | a sentence the person decides on, when the tool gave one |
| `edits` | what the call would edit, `[{ path, before, after, startLine? }]` as a change carries them; a client draws the diff |
| `notification` | whether a push notification's buttons may answer it; when it is `false` the notification offers Reject alone |
| `reasked` | `true` when the ask is put again because what the person was shown changed since they answered it, so a surface says so |
| `rule` | on a command that always asks, which rule it met: `push`, `download`, `source`, `delete`, `disk`, `publish` or `unclear`; `always` is then empty and `summary` is the whole command. A surface says that it always asks, and offers no Always allow |

`POST /turns/{turnId}/permissions/{requestId}` takes `{ reply, message? }` and answers `204`. The front adds where the answer came
from, which a caller does not send (`source`, below):

- `once` lets the call go on, as the person who answered: the harness acts for them under their grant, and the
  agent's server checks what they may do then.
- `always` does the same and saves an allow rule for the ask's `always` patterns, kept for the person under the
  agent until they remove it; another ask of theirs that it now allows goes on too.
- `reject` refuses the call, and every other ask the turn waits on. `message` is feedback the assistant reads in
  place of the call's result, and the turn goes on; without one the turn ends after the round.

**What leaves is shown first.** Each web search and page fetch asks once the assistant has opened a memory entry whole in the conversation. In one the
person gave a file, each search asks, and a page whose address only the assistant wrote; such an address also asks once the assistant read anything from
outside (a page, results, a tool of the agent's). `permission` is `web_search` with the query as its pattern (titled `Search the web for "…"`), or `webfetch` with the
address (titled `Open …`), and `summary` says why. An `always` allows that exact query or address from then on, in any conversation; any other still asks.

Only the person whose turn asked may answer: anybody else, an unknown ask and an answered one are
`404 permission-unknown` (an ask answered a moment before on another surface is the same), and a reply that is not one of the three is `400`. The turn's stream and the person's
event stream carry `permission.replied` whichever surface answered; on the person's stream it also names the
conversation and the turn. An ask still waiting when its turn ends
(it was cancelled, or the harness restarted) is rejected, and its `permission.replied` carries `lapsed: true`.

**Where an answer came from.** The harness records, with each answer, `source` and `repliedAt`: the surface the answer
came from as a person reads it, and when it arrived. The front names the source: the site's name, `Front:Agents:<id>:SiteName` ("Cinema"; none when it is blank),
or `a notification` for a button of a push notification. Both are on the answer's
`permission.replied` frames and on the history tool's `permission`, `{ request, reply, message?, source?, repliedAt? }`, and are absent on
a call the conversation's rules allowed and on an answer recorded before the fields. A surface draws a closed ask as "Allowed once · from
Cinema · 8:20 PM".

`GET /permissions` answers `{ rules, always?, approvals }`: the agent's default rules, `[{ permission, pattern, action }]`
with `action` `allow`, `ask` or `deny`; on a host with a shell the commands that ask every time, `[{ rule, title, folder?, asks }]`; and the person's saved approvals, newest first,
`[{ id, permission, pattern, title, createdAt }]`. `DELETE /permissions/{id}` removes one (`204`; `404` for one
the person does not hold). A rule with a `folder` may be switched off there: `PUT /permissions/always/{rule}` with `{ asks }` answers `204`, and `400` for a rule
that always holds.

`GET /conversations/{id}/rules` answers `{ rules }`, the conversation's own rules: each `{ permission, title, allowed,
changedAt? }`, a permission the agent asks about by default under the title a person reads, then `*`, every ask of
the conversation, with an empty title. `POST` the same route with `{ permission, allowed }` allows one, for every turn
of that conversation alone, or takes it back, and answers the list; another permission is `400`. An ask a rule now
allows goes on. A recorded call the conversation's rules allowed carries `permission.reply` `here`.

`GET /monitors` answers `{ monitors }`, every standing monitor of the person's, soonest first, then those that ended in
the last day; `GET /conversations/{id}/monitors` a conversation's, ended ones included; `DELETE /monitors/{monitorId}`
stops one (`204`; `404` for none standing). A monitor is `{ id, conversationId, description, prompt, source, watches,
target?, arguments?, until?, on?, when?, once, endsAt?, nextAt?, createdAt, endedAt?, endedBecause?, checks,
lastCheck?, runs }` (`harness-protocol.md` §5.8): `source` is `clock`, `poll`, `event` or `work`
(work a tool began, which the harness follows unasked: it has no `target` and no `arguments`, and its `watches` names it); `target` the read tool or
event type and `arguments` its argument values as text; `until` the text it waits for, absent when any change wakes it;
`when` a time's words; `endedBecause` is `woke`, `expired`, `over` (the work ended) or `stopped by the person`, `the assistant` or `the server`;
`lastCheck` `{ at, saw, failed }`. Each change arrives as `monitors.updated`.

`GET /conversations/{id}/shell` answers `{ commands }`, the commands that run in a conversation and those of its background that ended lately;
`GET /conversations/{id}/shell/{commandId}?after=<byte>` answers `{ text, skipped, next, running }`, what one printed from that byte on; `DELETE` of
the same stops it (`204`; `404` when it does not run). A command is `{ id, command, turnId?, callId?, background, startedAt, endedAt?, end?,
exitCode? }` (`harness-protocol.md` §5.11). A surface draws one under the call that `turnId` and `callId` name, asks for its output while it is
looked at, and starts each request at the `next` of the last. A command that went to the background is the `card` of its call. Each start, move and
end arrives as `shell.updated`.

A monitor's wake is a turn nobody started: its `turn.admitted`, `turn.started` and history turn carry `unattended: true`
and `source: { kind: "monitor", id, title, times?, unread? }`, `title` being the monitor's description, `times` how many times
it fired in all when the wake tells more than one, and `unread` how many of those are counted and not in the quote. The first
`<quoted>` block of the wake's text then holds `times - unread` occurrences, oldest first, one empty line between two, and none
has an empty line of its own. Both change while the wake waits, as more joins it (`inbox.updated`). And an inbox row it waits as carries
the same `source`. A wake for followed work carries `source: { kind: "work", id, title }`, and its text quotes how each work
stands as `<quoted source="title">`. `monitor`'s result carries the monitor as its `card`, a monitor as `GET /monitors` lists it. A stored
turn may carry a `source` of a kind this contract does not name, which a surface draws by its `kind` and `title`.

### 7.2 A change: `POST /confirm`

A change is an action with a clean undo that disturbs nobody, done at once (a server started, a list item
added). It reaches the person as a `tool.confirmation` frame whose `confirmation` has `kind: "change"`, and they keep it or undo it, and
undoing it reverses it. **A change never expires.** It waits for the person's decision however long they take,
across conversations, reloads and restarts: what reverses it is a record the agent's tool attached, kept with the
harness's conversation.

The frame is `{ callId, tool, confirmation }`: `callId` is the call that made it, as in `tool.started`, and `tool`
that tool's name. It follows that call's `tool.success`. The `confirmation` is:

| Field | Meaning |
|---|---|
| `kind` | `change` |
| `handle` | names the change: 32 hex characters, minted from a cryptographic source, single-use. This is what `POST /confirm` takes, and it is the whole capability |
| `verb` | what the change did, in the agent's vocabulary: `start`, `add` |
| `subject` | what it is about |
| `target` | what the outcome names |
| `summary` | a sentence saying what was done |
| `expiresAt` | the latest representable time: a change never lapses, and a client ignores the field |
| `edits` | the change's edits, when it edited text: `[{ path, before, after, startLine? }]`. `path` names what was edited (for a game server, the file relative to the server's directory), `before` and `after` are the whole text, and `startLine`, when present, is the number of their first line in a longer text cut to its changed region. A client draws the diff, with line numbers, from them |

`POST /confirm` takes `{ handle, decision, conversationId }`: `keep` or `undo`. `conversationId` is required and names the
conversation whose history holds the change; for a change a branch inherited it is the conversation that made it,
the `conversationId` of the history entry that holds the call (§4.1). Any other decision, or no conversation, is
`400` and consumes nothing. **Only the person it was made for can decide**: a change is looked up under the
signed-in person. The harness runs an undo over MCP as the person who
decides, and the agent's server checks what they may do at that moment:

| Status | Code | Meaning |
|---|---|---|
| 404 | `confirmation-unknown` | no change waits under that handle |
| 403 | `forbidden` | somebody else's; the handle stays standing |
| 409 | `confirmation-handled` | already decided |

`keep` answers `200` with `{ handle, decision: "keep", status: "kept", success: true, text }`, as the stream's one
`result` frame when the caller asks for a stream. `undo` reverses the change **once** and answers its outcome:

```json
{ "handle": "…", "decision": "undo", "status": "undone", "success": true, "text": "Stopped Ketchup." }
```

- `text` is the outcome in words, and what the conversation records.
- `status` is `undone` when it reversed the change, `failed` when it did not: nothing is touched when what the
  change touched was changed since.
- `success` is whether the undo may be presented as having succeeded: true only when what it was meant to bring
  about was **observed**, or when it reported success and has nothing further to observe.

**An undo streams when asked to** (`Accept: text/event-stream`), because it can be slow and silent, and buffered
into one response that silence is what an idle-connection reaper drops.

| Frame | Meaning |
|---|---|
| `: keepalive` | a comment every 15 seconds while the undo runs |
| `result` | terminal: the whole object above |

**An undo runs to its end.** A caller that goes away does not stop it, and the harness records its outcome and
sends it to the person's other surfaces (§9) all the same.

**The model hears what the person decided.** The next turn's reminder lists, under `<since_your_last_reply>`,
the changes the person undid since the model's last reply, so it never goes on believing an undone change holds.

---

## 8 · Notifications: `/notifications` and `/push/*`

A person's notifications are a history kept a year by the front, shown in the chat's Notifications
entry, and pushed to their phone. The front keeps them with `TheKrystalShip.Notifications`, and the
routes it serves (`GET /notifications`, `POST /notifications/read`, `GET /notifications/kinds`,
`GET`/`PUT /notifications/preferences`, `GET /push/key`, `POST`/`DELETE /push/subscribe`,
`GET /push/devices`, and the anonymous `POST /push/actions/{handle}`), their shapes, the `Notification`
object and the push payload are the organisation's one notification contract
(`kgsm-docs/reference/notifications.md`), mapped at the front's root and resolving their caller as every route does
(`401`, `403`, `502`). The history is one per person across agents; a row's `data` names its `agent`. A front with
nowhere to keep them (no `Front:DataDirectory`, or push switched off) says so (`enabled: false`, an empty history)
and takes no subscription.

The push key pair is the file `Front:Push:VapidKeysPath` names (`vapid.json` in `Front:DataDirectory` when blank); a
subscription is bound to it. A subscription is made from a site's page and reaches the front across origins, so the
site's service worker and page are among the origins CORS allows.

**Presence and who is told.** The front follows each signed-in person's event stream at the harness, one per agent,
for as long as it has seen them within `Front:WatchRetention`, and so learns of an ask that waits and of a turn that
ends even when no surface is open. A person is **present** at an agent while any stream the front serves them under
that agent is open (a turn's stream, a reattached turn, the event stream) and for `Front:Push:PresenceGraceSeconds`
after the last one closes.

### The ask kind

The first kind is `proposal` ("Actions waiting on you"; switchable, on by default). **Recording
is strict:** an ask the person was shown and that is still waiting once they have left every surface
becomes one row, whether or not they have a device; a person who switched the kind off has neither the
row nor the push. The trigger is presence at the moment the notice is due. A person is present while any stream of theirs is
open (a turn's stream, the event stream) and for a grace period after the last one closes, and every
stream shows an ask inline. An ask that is due while its person is present was seen: it is recorded told with no row and no
push, and is not pushed later when they leave. It is told once, to the person it is waiting on and nobody else.
Opening the notification opens the conversation at the agent's own path on its product's
site (`Front:Agents:<id>:ConversationPath`).

What is told comes from the harness, which keeps a notice for each ask that waits and each end of a turn that has something
to say, and holds it until it is told or settled (the ask answered or lapsed, the person opening its conversation), and
through the person's quiet hours. The front keeps none: it reads the notices that are due when it starts to follow a person,
when the event stream says `notice.due` or `log.gap`, and every `Front:Push:PollSeconds` for those it could not push or
record. It records each told only after the push; a notice pushed but not recorded (a restart between the two) is pushed again.

The row is keyed `permission:<requestId>`: `text` is the ask's title as a question ("Clear the notebook?"),
`detail` "Waiting on you" and the ask's summary, and `data` is `{ agent, conversationId }`. **It is one row that
changes as the ask settles**, `detail` stating how it ended, and nothing more is pushed:

| Ending | `detail` |
|---|---|
| allowed from the notification | `Allowed from the notification` |
| allowed in the chat | `Allowed` |
| always allowed | `Always allowed` |
| rejected from the notification | `Rejected from the notification` |
| rejected in the chat | `Rejected` |
| the turn ended first | `Ended before you answered` |

The push is encrypted to the browser (RFC 8291), so the push service routing it cannot read it; its
payload is `{ title, body, url?, tag, actions?, data? }` with the title "The assistant", the ask's title
and `detail` as the body, `tag` `permission:<requestId>`, and `actions` Allow once and Reject. A
notification never carries the action's contents beyond its title and summary: nothing a product holds
belongs in a push service or an OS's notification shade.

### The finished kind

The second kind is `finished` ("Work done while you were away"; switchable, on by default). A turn that ends with something to say while
its person is away from the agent, by finishing or failing, becomes one row keyed `turn:<turnId>`: `text` is the
reply's first line (cut at a word to fit a locked phone), `detail` "Done while you were away", and `data`
`{ agent, conversationId }`; a turn that failed reads "The assistant stopped before it finished" with the reason. A
turn the person cancelled, or watched end, tells nothing. A turn is told once.

### The buttons

`POST /push/actions/{handle}` is the one anonymous route: a service worker wakes on a push with no page,
no bearer and nothing it could sign with, so each button carries a handle of its own, one per device per
button, single-use. Taking one button takes both, and an ask answered anywhere else answers a later tap as
already handled. **Two buttons, not three**: a notification carries at most two actions on the platforms the
push reaches, so `always` and feedback are answered in the chat, which tapping the notification opens. The
answer reaches the harness as the person whose turn asked, since a button presents no token. A button's address is
`{Front:PublicBaseUrl}/push/actions/{handle}`; a front with no `PublicBaseUrl` pushes without buttons.

It always answers `200`, because the caller is a service worker with no user in front of it; every
outcome is in the body:

| `ok` | `message` |
|---|---|
| `false` | `That notification is no longer valid.`, for a handle that is unknown or used; a caller never learns which |
| `false` | `That has already been answered, or its turn has ended.` |
| `true` | `Rejected.` |
| `true` | `Allowed — the assistant goes on now.` |

A button's argument names the agent, the turn and the ask, so the front needs no record of what it told, and its answer says
it came from `a notification`. An ask whose action runs only with a credential the answering person presents is pushed without Allow once:
the person answers it in the chat. **Accepted by the push service is not shown on a phone**, and nothing here
claims the second.

---

## 9 · The event stream: `GET /events`

A person can have the assistant open in more than one place at once, and each shows state the others
change: which conversations exist, what they are called, which switches they stand at, what is waiting
on a decision. This stream is how they find out without asking each other.

`Accept: text/event-stream`, the caller's credential, and the stream stays open until the client leaves, or the front or the
harness behind it stops. It then ends cleanly, and the client opens another from the last `id` it has, as after a stream that
broke. It is **person-scoped**:
it carries the caller's own events with the caller's agent and nothing else. Every event has a `seq` and an `id` equal to it,
ascending within the person's log. `GET /events?after=<seq>` (or `Last-Event-ID`) replays the events
after `seq`; a position from a log that no longer holds it, because it is older than the bound or newer
than anything recorded, opens the stream with `log.gap { firstSeq }` and replays from `firstSeq`, and a
client that sees one re-reads the conversation list. The log is bounded and kept in memory, so a client
treats the stream as an optimisation: a surface with none is correct, only slower to notice.

| Frame | Payload | Meaning |
|---|---|---|
| `turn.started` | `{ conversationId, turnId, prompt, startedBy, startedAt, queuedBehind?, unattended?, source? }` | a turn of the person's was opened, from this surface or another (§3.1). `prompt` is the message as the assistant read it, answers to questions included; `queuedBehind` is the turn ahead when this one waits; `unattended` is `true` on a turn nobody started, and `source` (`{ kind, id, title }`) is what started it. The turn's own stream opens with `turn.admitted` |
| `turn.ended` | `{ conversationId, turnId, outcome, silent?, notifyAfter? }` | that turn ended; `outcome` is `ok`, `error`, `cancelled` or `interrupted` (a tool call got no answer on a profile that interrupts, and the turn ends unfinished). `silent` is `true` on a turn nobody started whose whole reply was `[SILENT]`, which tells the person nothing; `notifyAfter` is when a notification of the end may be sent, the end of the person's quiet hours, on a turn nobody started that ended inside them. It comes before the turn behind it begins |
| `inbox.updated` | `{ conversationId, inputs }` | what a conversation's inbox holds changed: a message was held, switched, cancelled or delivered. `inputs` is the whole inbox, as `GET /conversations/{id}/inbox` answers it (§3.1) |
| `conversation.started` | `{ conversationId, branchedFrom? }` | a conversation exists and is listable; a branch carries `branchedFrom` (§4.1) |
| `conversation.updated` | `{ conversationId, change }` | its log grew or changed; `change` is `turn` (a turn was recorded, so the title, count and activity time may have moved), `compacted`, `feedback`, `reviewed` (a memory review wrote something, so the conversation holds a `review` entry), `rewound` (the conversation was taken back to an earlier turn, §4.3) or `named` (the person named it). A client re-reads the conversation |
| `conversation.deleted` | `{ conversationId }` | it was hidden and leaves the list |
| `conversation.switches` | `{ conversationId, think }` | where the switches now stand, resolved as the list resolves them |
| `conversation.rules` | `{ conversationId, rules }` | a conversation's own rules as they now stand |
| `monitors.updated` | `{ conversationId, monitors }` | a conversation's monitors as they now stand, after a change, a look, a wake or an end |
| `shell.updated` | `{ conversationId, commands }` | a conversation's commands as they now stand, and one the assistant waited for once more as it ended |
| `subagents.updated` | `{ conversationId, subagents }` | a conversation's sub-agents as they now stand, after one started, took a step, asked, was answered, went idle or was stopped; `conversationId` is the parent (§4.2) |
| `permission.asked` | `{ request, conversationId, turnId, notifyAfter? }` | a call of one of the person's turns asks them (§7.1); `request` is the ask as on a turn's stream, `reasked` included. A surface not on the turn answers it by `turnId` and `request.requestId`; `notifyAfter` is when a notification of the ask may be sent, the end of the person's quiet hours, for an ask of a turn nobody started that came inside them |
| `permission.replied` | `{ requestId, callId, reply, message?, source?, repliedAt?, lapsed?, conversationId, turnId }` | the ask was answered `once`, `always` or `reject`, or ended with its turn; `message` is what the person wrote with a rejection |
| `confirmation.pending` | `{ conversationId, confirmation }` | a change was made (§7.2); `confirmation` is the change as on a turn's `tool.confirmation`, without its payload |
| `confirmation.running` | `{ conversationId, handle }` | the person undid it and the undo has started. The one frame here the front writes itself, with no `seq`, because only the front sees the undo start |
| `confirmation.resolved` | `{ conversationId, handle, resolution }` | it was decided: `resolution` is `{ status, result?, at }` and `status` is `kept`, `undone` or `failed` |
| `image.queued`, `image.progress`, `image.ready`, `image.failed` | as on a turn's stream | a picture job the person submitted with the form (§2.3) is waiting, drawing, drawn or failed. A job the assistant started in a turn reports on that turn's stream instead |
| `image.kept` | `{ imageId, conversationId }` | the person kept a picture, here or on another surface |
| `image.discarded` | `{ imageId, conversationId }` | a picture was deleted: the person discarded it, or its days ran out |
| `voice.opened` | `{ session }` | the person's voice session opened, or moved here (§10.1) |
| `voice.closed` | `{ sessionId, conversationId, reason }` | it ended: `reason` is `button`, `spoken`, `moved` or `gone` |
| `voice.heard` | `{ sessionId, conversationId, outcome }` | an utterance was heard and what it became, without its `say` |
| `log.gap` | `{ firstSeq }` | see above; no `seq` and no `id` |

A comment line (`: keepalive`) arrives while the stream is quiet. Only the switches, the asks and the
changes travel by value; everything else names a conversation and stops there, since a transcript has one way to
be obtained and a second path for it could drift from the first.

---

## 10 · Speech: `/speech/*`

Speech is an enhancement. A host whose harness has no speech daemon behind it answers every route
here as one that neither hears nor speaks, and a client that wants speech asks `GET /speech` first.

| Route | Request | Answer |
|---|---|---|
| `GET /speech` | | `{ hear, speak, scan, loaded?, voice? }`: what can be done now, answered without loading anything. All three are false, with no `loaded` and no `voice`, when there is nothing to speak or hear with |
| `POST /speech/wake` | | `204`. Says speech is about to be wanted (a microphone opening, a voice channel joined), so the models are loaded ahead of need |
| `POST /speech/transcribe` | the recording: 16 kHz mono signed 16-bit little-endian PCM, at most three minutes, whole samples | `{ text }` |
| `POST /speech/scan` | a window of a voice channel in the same format, at most ten seconds | `{ outcome, text, tokens }` |
| `POST /speech/say` | `{ text, format }`; `format` is `wav` (the default) or `pcm`; the text is at most 4,000 characters | the audio, with the format's media type (`audio/wav`, `audio/pcm;rate=24000;channels=1`) |

- **A transcript is returned, never sent.** What somebody says into a microphone is a draft until they
  look at it.
- **Hearing has three outcomes.** Words are words. An empty `text` is a pass that ran and heard nothing
  recognisable, which a quiet room is. A pass that did not happen is a refusal: `503 speech-unavailable`
  when there is nothing to hear with, `502 speech-failed` when it was tried and failed. A client that
  flattens the last two tells somebody they said nothing when the truth is that nobody listened.
- **The recogniser's vocabulary is the harness's.** A client cannot supply terms of its own.
- **A scan never waits.** `outcome` is `ok` (the `text` and the `tokens`, each `{ text, startMs, endMs }`,
  are what the window held), `busy` (the recogniser was reading something else: offer the window again
  a moment later) or `unavailable`. All three are `200`.
- **A line that cannot be said is `503 speech-unavailable`.**
- A recording over three minutes, a window over ten seconds, no audio, a length that is not whole samples,
  and a line with no text or an unknown format are `400 bad-request`.

---

## 10.1 · Voice: `/voice`

A hands-free session: the person opens it once and talks until they close it. The page owns the microphone, voice
activity, the end of a turn and playback; the harness decides what each utterance means (`docs/harness-protocol.md`
§12.1 is the authority). The front relays these routes for the signed-in person and no other.

| Route | Request | Answer |
|---|---|---|
| `PUT /voice` | `{ conversationId, opener, speak?, speechFormat?, endpointing? }`; `opener` is `button` or `trigger`, and `endpointing` is `harness` or `client-verdict`, who measures the verdict the harness judges the end of a turn by. Whether the person may draw or manage the knowledge, and their name, are set by the front from their tokens, as for a turn; a page cannot grant them | `VoiceSession` `{ sessionId, conversationId, opener, openedAt, speak, speechFormat, commands, endpointing? }`; moves the session when one is open |
| `GET /voice` | | `VoiceSession`, or `404 voice-closed` |
| `POST /voice/alive` | | `204`, or `409 voice-closed`; any call keeps the session, and one nothing reached for 90 seconds ends `gone` |
| `DELETE /voice` | | `204` |
| `POST /voice/utterances` | `Content-Type: audio/L16; rate=16000` (raw 16 kHz mono 16-bit little-endian PCM, with `X-Speech-Vocabulary` as `POST /speech/transcribe` takes it, and `X-Voice-Muted: 1` while the page is muted by voice) or `{ text?, language?, continues?, endOfTurn?, audioMs?, unheard?, muted? }` | `VoiceOutcome` `{ utteranceId, heard, became, turnId?, inputId?, requestId?, command?: { name, args }, say?, provisional? }` |

- `became` is one of `empty`, `close`, `stop`, `repeat`, `cancel`, `mute`, `unmute`, `muted`, `command`, `answer`, `unclear`, `question`, `steer`,
  `turn`, `pending`, `settled`. A `turn`, `question` or `steer` names the turn (`turnId`), which the page follows with
  `GET /turns/{turnId}/events`; `command` carries the agent's command and its arguments (numbers as JSON numbers, texts as
  strings) for the page to carry out; `say` is a short line to say aloud, such as the line that asks again for an
  `unclear` answer.
- `{ unheard: true }`, with nothing else, says the page heard speech and its recogniser returned no words. Where an answer is
  awaited (an ask waits, or the conversation's last turn ended with a question) it is `unclear` and `say` asks the person to
  say it again, at most twice for each ask or question; anywhere else it is `empty`. It leaves an utterance the harness
  holds as it was, and its outcome is never `provisional` (`docs/harness-protocol.md` §12.1).
- On `mute` the page goes on listening and marks what it hears (`X-Voice-Muted: 1`, or `muted: true` beside `text`), until an
  outcome is `unmute` or the person unmutes it by hand. A marked utterance that is not *unmute* is `muted`, with `heard` empty, and
  is told to no other surface. It carries no `continues` (`docs/harness-protocol.md` §12.1).
- A recording with no speech engine is `503 speech-unavailable`: send the text instead. Neither a recording, text,
  `unheard` nor a settle, `unheard` with anything beside it, or a `continues` that names no utterance of the session, is
  `400 bad-request`.
- The session is told on the event stream (§9): `voice.opened`, `voice.closed`, `voice.heard`.

## 11 · Refusals

A refusal before the first byte of a stream is a 4xx or 5xx whose body is
`{ "error": "<sentence>", "code": "<code>" }`: `error` is written for the person reading it, which a
client shows as given, and `code` is what a client acts on.

| Code | Status | Meaning |
|---|---|---|
| `unauthorized` | 401 | nobody is signed in |
| `bad-request` | 400 | the body is missing a field or holds an unusable one; `error` names what |
| `forbidden` | 403 | the caller is known and may not do this: the site's token opens no agent, or the route needs an action their token does not list (drawing, review) |
| `not-entitled` | 403 | the person does not hold the agent's product's `assistant.use` action: every signed-in route refuses them, the notification and push routes included |
| `not-local` | 403 | a front that signs nobody in was asked by a page of a site that is no agent's, or by name of a host beyond this machine |
| `agent-unknown` | 400 | a front that signs nobody in serves several agents, and the request names no site to choose one by |
| `upstream-unavailable` | 502 | the identity provider could not be asked who is calling (checked before a token is judged bad) |
| `not-found` | 404 | the conversation, turn record or command does not exist for this caller, or the address is not a route of the assistant |
| `turn-unknown` | 404 | no such turn for this caller, or it is past its retention |
| `confirmation-unknown` | 404 | no change waits under that handle (§7.2) |
| `confirmation-handled` | 409 | the change was already decided (§7.2) |
| `confirmation-foreign` | 403 | the change is somebody else's to decide (§7.2) |
| `permission-unknown` | 404 | nothing of the caller's waits on that answer: an unknown ask, one answered a moment before on another surface, or another person's (§7.1) |
| `input-unknown` | 404 | the conversation's inbox holds no such message (§3.1) |
| `queue-full` | 409 | too many turns already wait on the conversation |
| `rewind-unknown` | 400 | `rewindThrough` names no turn the conversation shows (§4.3) |
| `turn-running` | 409 | a turn is running on the conversation, so what needs it idle waits for it to end or is cancelled |
| `nothing-to-resume` | 409 | the conversation holds no unfinished turn to resume |
| `nothing-to-continue` | 409 | the conversation's last turn is not an interrupted one to continue |
| `attachment-refused` | 400, 413 | a file cannot be attached, or the files of a message are more than it carries (§2.2) |
| `images-unavailable` | 503 | this host has no image daemon, so there is nothing to draw with (§2.3) |
| `grant-ended` | 409 | the identity provider ended the front's grant for the person: the assistant cannot act for them until they sign in again |
| `cancelled` | 409 | the buffered form of a turn that was cancelled |
| `push-unavailable` | 503 | the front keeps no push subscriptions (§8) |
| `speech-unavailable` | 503 | there is no speech engine, model or card to do what a speech route asked (§10) |
| `speech-failed` | 502 | the speech engine was asked and could not do it (§10) |
| `past-conversations-off` | 409 | this assistant searches no past conversations, so there is nothing to switch (§5.3) |
| `voice-closed` | 409 | no voice session is open: it was closed, moved, ended as gone, or the assistant restarted; open it again (§10.1). `GET /voice` answers `404` |
| `assistant-unavailable` | 503 | the assistant cannot be used now: the harness is down or unreachable, the agent's server has served no definition, or there is no model to answer with |
| `assistant_failed` | 502 | the buffered form of a turn that failed |

A client that meets an unrecognised code shows `error`.

---

## 12 · Review: `/review/*`

Conversation review for the people a product lets read other people's conversations: an administrator
tuning the assistant, an operator following up on a complaint. Read-only routes, relayed from the
harness (`harness-protocol.md` §9.3 describes the shapes in full), for the caller's agent. **The caller's site
token decides**: it must list `<application>:assistant.review` for that agent's product (`galley:assistant.review`
for the Galley agent), so a reviewer of one product never reads another's conversations. Without it the answer is
`403 forbidden`, and a caller nobody signed in is `401` as everywhere.

| Route | Answers |
|---|---|
| `GET /review/people` | who has talked to the assistant: `{ people: [{ subject, displayName?, conversationCount, hiddenCount, turnCount, firstActivityAt, lastActivityAt }] }` |
| `GET /review/conversations` | conversations across people, newest activity first, one page: `{ total, offset, conversations: [...] }`. Query: `person`, `from`, `until`, `deleted` (`include`, `only`, `exclude`), `limit` (1 to 200), `offset` |
| `GET /review/people/{subject}/conversations/{id}` | one transcript in full, in the shape of a person's own history (§4) with the person and the `hidden` flag beside it |
| `GET /review/people/{subject}/conversations/{id}/attachments/{attachmentId}` | an attachment of that transcript, as its owner reads it (§2.2) |
| `GET /review/usage` | turns, people, outcomes, tokens and prefix reuse, verdicts, tools, days and the notes left with thumbs-downs, over `from` to `until` |

A conversation a person hid is listed (`hidden: true`) and read in full: hiding it removed it from their
own list and nothing else. A transcript is a client's to draw with the renderer it draws a person's own
history with. A figure the harness did not measure is absent rather than zero, and a client says so
rather than drawing a zero.

## 12.1 · Knowledge: `/knowledge/*`

The agent's knowledge, an index of directories of documents, and the host's operators' to manage (`harness-protocol.md`
§10.3 and §10.4 describe the routes and records in full; the records are `HarnessKnowledgeWire.cs` of the contract package).
**The caller's `assistant` token decides**: it must list the action of seeing the models, the one `GET /models` takes, and
every route here, reading included, is `403 forbidden` without it. A turn says the same in `mayManageKnowledge`, which
`write_knowledge` needs. The routes are relayed for the caller's agent; each is also served as `/knowledge/agents/{agent}/…`
for the agent a request names, which the front sends to the harness as `/knowledge/…` with that agent, and
`GET /knowledge/agents` lists the host's agents with what each holds.

| Route | Answers |
|---|---|
| `GET /knowledge/agents` | `{ agents: [{ agent, title, sources, documents, drafts }] }` |
| `GET /knowledge` | `{ agent, title, sources: [KnowledgeSource], drafts }`, the agent's folder first |
| `GET /knowledge/browse?path=` | `{ path, parent?, entries: [{ name, path, files?, added }] }`, the machine's directories under `path` |
| `POST /knowledge/directories` | adds a directory (`{ path, subject?, kind?, name? }`) → `KnowledgeSource`; `409` when it overlaps a source |
| `DELETE /knowledge/sources/{source}` | removes an added directory from the knowledge; `204` |
| `POST /knowledge/sources/{source}/read` | reads a source, or one file (`{ path? }`), again; `204` |
| `GET /knowledge/sources/{source}/entries?path=&offset=&limit=` | `{ source, path, folders, documents, removed, more }` |
| `GET /knowledge/sources/{source}/document?path=` | one `KnowledgeDocument` |
| `PUT /knowledge/sources/{source}/labels`, `POST …/remove`, `POST …/put-back`, `PUT` and `DELETE …/description` | labels, taking a file or folder out and putting it back, an operator's description of a file; `204` |
| `POST /knowledge/folder/folders`, `POST` and `PUT /knowledge/folder/documents` | a new folder, a new Markdown document, a Markdown document replaced, in the agent's folder; `409` when the path is taken |
| `POST /knowledge/folder/upload?folder=&name=` | a file's bytes into the agent's folder: `KnowledgeDocumentRow`; `409` when the name is taken, `413` over `KnowledgeUploads.MaxBytes` (32 MiB) |
| `GET /knowledge/drafts`, `PUT /knowledge/drafts/{key}` | the write-ups waiting for confirmation, and a draft rewritten |
| `POST /knowledge/write-ups/{id}/confirm`, `DELETE /knowledge/write-ups/{id}` | confirms a write-up into a folder of the agent's folder (`{ folder }`) → `KnowledgeDocumentRow`, or discards it; a change is written to the front's journal with who made it |

---

## 13 · Compatibility

The contract version at the top of this document changes when a client must change with it.

**Additive, no version change:** a new frame type; a new optional field; a new route; a new command; a
new `error` code; a card lit on a tool that had none; a new shape under an existing `card`. All of
these are safe because clients ignore what they do not recognise and fall back to `text`. A
product's own additions are additive by the same rule.

**Breaking, requires a version change:** removing or renaming a frame, a field or a route; changing
the type of an existing field; making an optional field required; changing what an existing `code`
means; rewording a refusal a client matches on.

Two rules are load-bearing enough to call out separately, because breaking either produces a client
that looks fine against a stale assistant and fails against a current one:

- **`callId` on the tool frames is a correlation handle**, meaningful only within its own turn. Nothing
  persists it or treats it as a resource identifier.
- **`seq` is a cursor, not a count.** A client resumes from the last one it saw and never infers a
  missing frame from a gap in the numbers.
