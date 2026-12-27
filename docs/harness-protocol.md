# The harness protocol

The HTTP contract between the assistant **harness** (`tks-assistant`) and the program that calls it: the **front**
(`tks-assistant-front`, the one service every person's chat talks to), or any other program on the harness's machine. The harness owns everything an assistant
is apart from its domain: the turn loop, the model backends and their slots, the base prompt, conversations,
skills, memory, permission and the reply checks. Each product's **agent** is an MCP server the harness is the
client of: the server serves the agent's definition and its tools, and the harness runs them as the person.

`wire-contract.md` is the other contract: what the front serves to a browser or bot, whose frames are this
document's own, relayed as they are. The types of this one are compiled into both sides from
`TheKrystalShip.Agent.Contracts`, which also holds the source-generated JSON context that reads and writes them.

Four rules shape everything below.

- **The harness knows no identity.** It takes no key and asks no identity provider. It answers any program on its own
  machine and never a page in a browser (§1), and it acts for whichever person and agent its caller names. Signing a
  person in is the caller's: the front does it for the products' sites, and the harness never sees a site's token.
- **An agent is an MCP server.** The harness reads the agent's definition (instructions, skills, tools, settings) and
  calls its tools with the headers the agent's configuration gives: none, fixed ones, or those a header source answers
  for each call (§3.3). A product's front is such a source, handing the harness a product token minted for the person.
  A tool runs in the agent's server; the harness evaluates the permission rules an ask is held against (§6.2) and the
  server refuses at execution a call its person may not make.
- **Every request names its agent.** The agent is a header, and every route acts only for that agent.
- **The harness drives its own work.** Queued messages, monitors' wakes and unfinished turns are started by the
  harness as the person (§7.1); nothing waits on a caller to ask.

An app that embeds the harness in its own process (`docs/native-interface.md`) is the one case of an agent with no
server: its tools reach it as `tool.called` frames and it posts their results back (§6).

---

## 1 · Transport

JSON over HTTP, camelCase, enums as strings. The harness listens on `127.0.0.1:8082` by default
(`Harness:Listen`), or on a unix socket (`unix:<path>`). Only programs on the same machine are its clients: an address
that is not a loopback one stops the harness at start-up.

An absent optional field is omitted, never `null`. A reader ignores every property it does not know and
every field added to a type has a default that means "as before", so either side can be deployed ahead
of the other for an additive change.

### Callers

No route takes a key. Where the harness listens decides who reaches it: on loopback, every program of the machine; on
a unix socket, the accounts its directory lets in, which is how a host shared with other accounts keeps them out.

**No page in a browser.** A browser can reach loopback too: a page of any site may send a request there, and one whose
name resolves to loopback may read the answer. Every request that carries an `Origin` header or a `Sec-Fetch-Site`
header (which a current browser sends on every request, a page's link or image included), or names in `Host` a host
that is not a loopback name (`localhost`, a name under `.localhost`, a loopback address), is refused `403 not-local`
before anything runs, on every route.

**The agent.** Every route except `GET /health`, `GET /agents`, `GET /models` and `GET /knowledge/agents` names the
agent it acts for in the `X-Assistant-Agent` header, one of the ids configured under `Assistant:Agents`. Every route
acts only for that agent: conversations, memory, approvals, monitors and turns are filed under it and the person.

**The person** is whoever the request names: a route's `/people/{subject}`, a turn's `person.subject`, a command's
`subject`. Deciding who may act as whom, and who may review, draw, see the models or change the knowledge, is the
caller's.

| Answer | When |
|---|---|
| `403 not-local` | the request carries an `Origin` or a `Sec-Fetch-Site`, or names a host that is not this machine's loopback |
| `400 agent-unknown` | the request names no agent, or one the harness does not serve |
| `404` | a turn that does not exist, or that another person opened. The two answer alike |

### Refusals

A refusal is a 4xx or 5xx whose body is `{ "error": "<code>", "problems"?: [..], "message"?: "<sentence>" }`.
The front acts on `error`; `message` and `problems` are for a log.

| `error` | Status | Meaning |
|---|---|---|
| `forbidden` | 403 | the request is not one its caller may make, such as a change to the knowledge with no operator named (§10) |
| `not-local` | 403 | the request came from a page in a browser, or names a host beyond this machine (§1) |
| `agent-unknown` | 400 | the request names no agent the harness serves |
| `agent-unavailable` | 503 | the agent's server cannot be reached or has served no definition yet |
| `bad-request` | 400 | the body is missing a field or unusable; `problems` names each fault |
| `profile-unknown` | 409 | the profile hash is not one the harness holds for the agent (§3) |
| `rewind-unknown` | 400 | `rewindThrough` (§9.6) names no turn the conversation shows: not its own, not inherited through a branch's cut, or one an earlier rewind took back |
| `conflict` | 409 | what was to be written new already stands: a document, a folder or an upload (§10.4) named a path that is taken |
| `queue-full` | 409 | the conversation's inbox holds as many messages as it may (§5.7) |
| `input-unknown` | 409 | a queued message's turn (§5.7) named an input the inbox no longer holds; `404` on the inbox's own routes, and the front's answer to the person is `404` in both |
| `nothing-to-tell` | 409 | a queued wake for followed work (§5.8) has nothing left to tell: it was told beside a message, or the work was stopped. The inbox holds it no longer |
| `model-away` | 409 | a queued input nobody started was asked for while the model has lent the graphics card. The inbox still holds it |
| `nothing-to-resume` | 409 | a resume (§5.6) asked for a conversation with no unfinished turn, or whose unfinished turn is followed by another |
| `nothing-to-continue` | 409 | a continuation (§5.6) asked for a conversation whose last turn is not interrupted |
| `turn-running` | 409 | a resume or continuation (§5.6) asked for a conversation a turn is running or waiting on |
| `turn-unknown` | 404 | |
| `call-unknown` | 404 | the turn has no such call (an in-process host's, §6) |
| `call-closed` | 409 | the call is no longer waiting: answered, timed out, or its turn ended (an in-process host's, §6) |
| `permission-unknown` | 404 | the turn has no such ask, or it is another person's |
| `permission-replied` | 409 | the ask was already answered; the front answers it to the person as `404 permission-unknown` |
| `confirmation-unknown` | 404 | the person's conversation holds no change under the handle (§6.1) |
| `confirmation-handled` | 409 | the change was already decided (§6.1) |
| `confirmation-foreign` | 403 | the change is another person's to decide (§6.1) |
| `voice-closed` | 409 | an utterance or a keep-alive reached no open voice session (§12.1); `404` on `GET .../voice` |
| `speech-unavailable` | 503 | audio was sent where no speech daemon hears it (§12); a voice utterance may be sent as text |
| `images-unavailable` | 503 | this host has no image daemon (§13) |
| `backend-unavailable` | 503 | the model backend could not serve the request |
| `prompt-unavailable` | 500 | the harness has no base prompt to build on; an operator repairs the install |
| `not-found` | 404 | the turn record, conversation or command the route names does not exist for this agent and person |
| `attachment-refused` | 400, 413 | an upload, or a message's files together, cannot be taken; `message` says why in words for the person (§9.4) |

## 2 · Routes

| Route | Purpose |
|---|---|
| `GET /health` | open; `200` while the harness is up |
| `GET /agents` | the agents the harness serves and where each one's definition stands (§3) |
| `POST /people/{subject}/resume` | the agent's header source says the person's access is back, so the work held for them goes on (§3.3) |
| `GET /status` | the backend, the scheduler, the registered profiles, per-agent usage and the speech daemon (§14) |
| `GET /models` | the jobs the assistant's models do and what fills each (§14.1) |
| `GET /acp` | a websocket: the harness as an agent of the Agent Client Protocol (§5.12) |
| `POST /turns` | take a message: opens its turn and answers its event stream, or answers `input.held` when the conversation's inbox holds it (§5.7) |
| `GET /turns/{turnId}/events?after=<seq>` | reattach to a turn's stream and replay what was missed |
| `DELETE /turns/{turnId}` | cancel a turn; `204` |
| `POST /complete` | a completion with no tools |
| `GET /people/{subject}/conversations` | a person's conversations under the agent (§9) |
| `POST /people/{subject}/conversations` | start a conversation |
| `POST /people/{subject}/conversations/{id}/branches` | branch a conversation (§9.5) |
| `GET /people/{subject}/conversations/{id}` | one conversation's history |
| `GET /people/{subject}/holdings` | what is kept of the person under the agent |
| `DELETE /people/{subject}/holdings` | erase all of it; answers what is still there |
| `POST /people/{subject}/conversations/{id}/turns/{recordId}/feedback` | rate a turn; `204` |
| `POST /people/{subject}/conversations/{id}/compact` | compact a conversation now |
| `GET /people/{subject}/conversations/{id}/context` | what is in the conversation's context window now, itemized |
| `POST /people/{subject}/conversations/{id}/warm` | read the conversation's next request ahead of the person's message |
| `GET /people/{subject}/conversations/{id}/inbox` | the messages the conversation's inbox holds (§5.7) |
| `PATCH /people/{subject}/conversations/{id}/inbox/{inputId}` | switch a held message between `steer` and `queue` (§5.7); `204` |
| `DELETE /people/{subject}/conversations/{id}/inbox/{inputId}` | cancel a held message (§5.7); `204` |
| `POST /people/{subject}/conversations/{id}/confirmations/{handle}` | decide a change, or record how an in-process host's ended (§6.1) |
| `GET /people/{subject}/conversations/{id}/changes` | the undecided changes of a conversation (§6.1) |
| `GET /people/{subject}/events?after=<seq>` | a person's event stream (§9.1) |
| `PUT /people/{subject}/voice` | open the person's voice session, or move it (§12.1) |
| `GET /people/{subject}/voice` | the open voice session; `404 voice-closed` when none is open |
| `DELETE /people/{subject}/voice` | close it; `204` |
| `POST /people/{subject}/voice/alive` | the client is still there; `204`, or `409 voice-closed` |
| `POST /people/{subject}/voice/utterances` | an utterance, as a recording or as text, answered with what it became (§12.1) |
| `GET /people/{subject}/turns` | the person's turns that have not ended (§9.2) |
| `GET /people/{subject}/turns/{turnId}/events?after=<seq>` | follow one of the person's turns (§9.2) |
| `POST /people/{subject}/turns/{turnId}/permissions/{requestId}` | the person's answer to an ask (§6.2); `204` |
| `GET /people/{subject}/permissions` | the agent's rules and the person's saved approvals (§6.2) |
| `DELETE /people/{subject}/permissions/{id}` | remove a saved approval; `204` |
| `PUT /people/{subject}/permissions/always/{rule}` | whether a command that always asks does so in the project's folder (§6.2); `204` |
| `GET /people/{subject}/conversations/{id}/shell` | the commands that run in a conversation (§5.11) |
| `GET /people/{subject}/conversations/{id}/shell/{commandId}?after=<byte>` | what one of them printed from a point on (§5.11) |
| `GET /people/{subject}/monitors` | the person's standing monitors, then those ended in the last day (§5.8) |
| `GET /people/{subject}/conversations/{id}/monitors` | a conversation's monitors (§5.8) |
| `DELETE /people/{subject}/monitors/{monitorId}` | stop a monitor; `204` (§5.8) |
| `GET /review/people` | who has talked to the agent (§9.3) |
| `GET /review/conversations` | the agent's conversations across people, filterable and paged (§9.3) |
| `GET /review/people/{subject}/conversations/{id}` | one conversation in full, hidden or not (§9.3) |
| `GET /review/usage` | the agent's usage over a window (§9.3) |
| `GET /review/people/{subject}/conversations/{id}/attachments/{attachmentId}` | an attachment of a conversation under review (§9.4) |
| `GET /attachments/limits` | what a message may carry (§9.4) |
| `POST /people/{subject}/attachments?name=<name>` | upload a file a person attaches; answers what it was taken as |
| `GET /people/{subject}/conversations/{id}/attachments/{attachmentId}` | an attachment a turn of the conversation carried |
| `GET /people/{subject}/images/presets` | the presets a picture may be drawn in and the bounds of a job (§13) |
| `POST /people/{subject}/images` | submit a picture job; `202` with its `imageId` (§13) |
| `DELETE /people/{subject}/images/{imageId}` | withdraw a job that has not drawn its picture; `204` |
| `GET /people/{subject}/conversations/{id}/images` | the pictures a conversation still holds |
| `GET /people/{subject}/conversations/{id}/images/{imageId}` | a picture, as its bytes |
| `POST /people/{subject}/conversations/{id}/images/{imageId}/keep` | keep a picture with the conversation; `204` |
| `POST /people/{subject}/conversations/{id}/images/{imageId}/discard` | delete a picture at once; `204` |
| `GET /review/people/{subject}/conversations/{id}/images/{imageId}` | a picture of a conversation under review, as its bytes |
| `GET /people/{subject}/memories` | the agent's memories of a person (§10) |
| `PUT /people/{subject}/memories/{key}` | write a memory |
| `DELETE /people/{subject}/memories/{key}` | forget a memory; `204` |
| `GET /memories/limits` | the bounds a memory is written within |
| `GET /people/{subject}/past-conversations`, `PUT /people/{subject}/past-conversations` | how the search of the person's past conversations stands, and switching it (§10.5) |
| `GET /knowledge/agents`, `GET /knowledge` and the routes under `/knowledge` | the agent's knowledge, an index of directories of documents, no person's, the host's operators' (§10.3, §10.4) |
| `GET /people/{subject}/profile` | what the assistant knows about a person, as the agent reads it (§10.1) |
| `PUT /people/{subject}/profile/{key}` | set a field of the person's profile |
| `DELETE /people/{subject}/profile/{key}` | clear a field; `204` |
| `GET /commands` | the commands the harness answers to (§11) |
| `GET /tools` | the agent's tool catalog, from the definition the harness read: `{ tools: [{ name, description, class, deferred, parameters }] }`, a hidden tool and a tool switched off left out; `503 agent-unavailable` before a definition is read |
| `GET /tools/switches`, `PUT /tools/switches/{tool}` | every tool the agent's model may be offered, with the operators' switch of each, and switching one; the host's operators' (§3.0) |
| `GET /hooks`, `POST /hooks`, `PUT /hooks/{name}`, `PUT /hooks/{name}/text`, `DELETE /hooks/{name}` | the agent's hooks: listed, switched, written and removed; the host's operators' (§3.0) |
| `GET /skills` | the agent's skills without their instructions: `{ skills: [{ name, description }] }` |
| `POST /commands/{name}` | run a command |
| `GET /speech` | what speech can do now: hear, speak, scan (§12) |
| `POST /speech/wake` | speech is about to be wanted; `204` |
| `POST /speech/transcribe` | a recording in, the words out |
| `POST /speech/scan` | a few seconds of a voice channel in, timed tokens out |
| `POST /speech/say` | a line of text in, audio out |

### 2.1 What the front relays

The front serves a person a route of this table for the person it signed in and for no other: the harness is
called with the verified subject in the path, so nothing a caller writes in a body or a query can name another
person. The routes that name a person in their path are the conversations, the inbox, the attachments, the
pictures, the memories, the search of the past conversations, the person's profile, the permissions, the monitors and rules, the person's events and
turns, and the answer to an ask. The front decides, from the person's tokens, who may call the routes the
harness does not scope to a person: review (the site token lists `<application>:assistant.review`), the agent's knowledge,
reading it included (the `assistant` token lists the action of seeing the models, the host's operators, which a turn also
says in `mayManageKnowledge`, §10.3) and the picture
routes that draw, the presets and the submit (the `assistant` token lists the drawing action, which a turn also
says in `mayDraw`, §13).

`HarnessRoutes` in the contract package builds these paths. `docs/harness-openapi.json` describes all of
them (§15).

## 3 · Agents and their profiles

An agent is configured by id under `Assistant:Agents:<id>`: a display name and how its MCP server is reached, one of
two ways.

- **Over Streamable HTTP**, at its address (`Url`), each call carrying the headers the agent's configuration gives (§3.3).
- **Over stdio**, as a program of the harness's machine (`Command`, with `Arguments`, `Environment` and a
  `WorkingDirectory`). The harness starts it as its child when a call first needs it, and again when a call finds it has
  exited, and ends it when the harness stops; its definition is read over the same process its calls use. What it writes
  to standard error is logged. It inherits the harness's environment less the harness's own settings (every variable
  whose name holds the configuration's `__` separator after its first character, and every `ASPNETCORE_` one), so no key
  the harness holds reaches it, then takes its own `Environment`. It takes no headers and no header source: whoever runs the harness owns the
  program, and the program answers its owner (`TheKrystalShip.Agent.Mcp.Core`'s `LocalOwner`).

An agent configured with both, or with what its way does not take, stops the harness at start-up. A server that does
not answer within `Assistant:ConnectTimeout` of being reached, or a program that does not start, fails the call that
reached it: a tool call is an error the model reads, and a definition read records it as the agent's `problem`. The
agent's id is the key every conversation, memory line, approval, monitor and rule
of the agent is filed under. `GET /agents` answers `{ agents: [{ id, name, profileHash?, readAt?, problem?, memory?, pastConversations? }] }`: `profileHash` is the agent's
current profile, absent while no definition has been read, `readAt` when it was read, and `problem` why the last
read failed. `memory` is written only as `false`, for an agent whose definition turns the memory off (§10), and
`pastConversations` only as `false`, where the harness searches no past conversations (§10.5).

**The definition.** The harness reads an agent's definition from its server with the headers of a call that acts for
nobody (§3.3) (`reference/assistant-mcp.md` is the contract of the server): the server's instructions, its tools with their annotations and settings, its skills, and the agent's
settings (steps, permission defaults, person fields, the mount of its files). It reads it when it starts and again
when the server's `ttlMs` runs out, at most `Assistant:DefinitionTtlCap` later, and retries a failed read after
`Assistant:DefinitionRetry`. While nobody answers the read at all, the header source or the server not yet listening, it
retries after a second and then twice as long each time, up to that interval. A failed read leaves the profile read before in force. A tool the server marks hidden
(an undo tool, a storage tool behind the agent's mount) is never offered to the model.

The definition becomes a `PluginProfile`: the prompt appendix, the tools with full JSON Schemas and their classes
and limits, the skills, the agent's permission rules and person fields, its step limit and the data the reply
checks need. A profile is static between turns.

- It is validated (`ProfileValidator`): tool names, schemas, classes, timeouts, skill names and sizes, permission
  rules, person fields. A tool may not take the name of one of the harness's own tools (`ReservedToolNames.All` in
  the contract package). A definition that is not a valid profile is a failed read, with every fault in `problem`.
- `permissions` are the profile's default permission rules and `unattended` the rules a turn nobody started runs
  under besides (§6.2), each `{ permission, pattern, action }`. A default may carry a `title` of at most 80
  characters, how a person reads its permission; one that asks and has a title is offered among a conversation's
  rules.
- `mount` is where the agent's files stand in the file space the file tools read (§4): `{ path, writable,
  description? }`, an absolute path of plain segments outside `/conversation`, `/skills` and `/knowledge`, which the harness keeps.
  A mount elsewhere is refused.
- `personGroups` names the groups of the base person fields the agent reads beside `core`, and `personFields`
  declares its own (§10.1). A group no base field has, a field that takes a base field's key or repeats one, and
  a field of an unknown type or a choice without two options are refused.
- `voiceCommands` is what the person may say beside requests in a voice session (§12.1): `[{ name, phrases }]`, each
  phrase a pattern of words with typed slots (`{minutes:number}`, `{what:text}`). The harness matches them with no
  model and the model never reads them, so they are no part of the content hash. A name is lowercase letters, digits,
  `-` and `_`, is declared once, and is not one of the harness's own (`close`, `stop`, `repeat`, `cancel`); a phrase
  needs a word and no two slots side by side. A command that breaks one is left out whole, with a warning that names
  the agent, the command and why; the other commands and the profile stand.
- `beside` names the hidden tool whose text stands beside a person's message, in its reminder. The harness calls it before a
  turn a message starts, for an agent whose tools it runs itself, and waits a second at most. The model never reads the name.
- It is stored in memory under its **content hash**: a SHA-256 of its canonical JSON without `voiceCommands`, `knowledge`, `beside` and `modes`, the same
  for the same profile whatever the property order or spacing. A definition that has not changed has the hash it had.
- The agent keeps its most recently used profiles (`Harness:MaxProfilesPerAgent`); the one registered last is its
  current profile. A turn, a completion or a compaction names a hash, or names none and runs under the current
  profile. A hash the harness does not hold is `409 profile-unknown`.
- A new profile has its prompt prefix computed by the backend in the background, so its first turn finds it
  cached.

The **prompt family** of a profile is `<agent>:<hash>`. A family is one prompt, and the backend keeps one slot per
family, so an agent whose definition changes moves to a new slot. A definition never varies by person, so one agent
is one prompt family.

### 3.0 Tool switches

The host's operators turn each of an agent's tools on or off, the harness's own and the agent's, for every person of that
agent. A tool with no switch of its own stands at the host's default, `Harness:Tools:Defaults:<tool>`, and is on
when the host names none. `question`, `skill`, `tool_search` and `tool_call` are never switched off. The registry keeps the
profile as the definition gave it and registers it with the switches applied: a tool of the agent that is off leaves the
profile's tools and its skills' `allowedTools`, and every tool that is off is denied over every pattern, which leaves a
base tool out of the list. A switch changed registers the agent's kept profile again, under a new hash, a new family and a
new warmed prefix, so it takes effect from each conversation's next turn; a turn already running keeps its tools. A call
of a tool that is off is answered as any call of a tool not offered. The person's permission list (§6) shows the
definition's rules, without a switch's.

| Route | |
|---|---|
| `GET /tools/switches` | `ToolSwitchList`: every tool the agent's model may be offered, the harness's in its order and then the agent's: `{ tools: [{ name, description, group, on, switchable, by?, at?, standing? }] }`. `group` is `assistant` or `agent`; `by` and `at` are the last switch, absent at the default; `standing`, on `monitor`, counts the monitors that stand, everyone's |
| `PUT /tools/switches/{tool}` | `{ on }` → the list as it stands after; `400` for a tool never switched off, `404` for a tool the agent's model is never offered |

Both are the operators': the front marks the caller with `X-Assistant-Operator`, and the harness refuses either without it
(`403 forbidden`). Both are `503 agent-unavailable` before a definition is read.

**The hooks** run at fixed points of every turn: before a call, after it, and before the turn ends. The model is never told of one, so a
change registers no profile and holds from each conversation's next turn. They are the operators' as the switches are, with the same refusals.
Every route is answered with `HookList` as it stands after:
`{ hooks: [{ name, title, description, source, point, on, by?, at?, tool?, script?, broken? }], scripts, tools: [{ name, description, parameters }], starts: [{ point, script }] }`.
`source` is `assistant` for the harness's own, listed in the order they run and only when they apply to the agent, and `operator` for one an operator added.
`point` is `before-call`, `after-call` or `before-end`. `broken` is `{ hook, title, point, tool?, reason, at }`, there until the hook works again, is written
again or is switched. `scripts` says whether hooks may be added on this host, `tools` which a hook may be for, `parameters` being the JSON Schema of its
arguments as the model is given it, and `starts` what a new script begins as at each point.

| Route | |
|---|---|
| `GET /hooks` | the agent's hooks |
| `PUT /hooks/{name}` | `{ on }` switches one; `404` for no such hook |
| `POST /hooks` | `{ title, point, tool?, script }` adds one, on from the start. `400` with the reason: a title over 80 characters, no script or one over 20,000, no tool at a call or one before the end, a tool the model is not offered or the loop stands on, 50 added already, or a host without `Harness:Hooks:Scripts` |
| `PUT /hooks/{name}/text` | the same body writes a written hook again; it stays on or off |
| `DELETE /hooks/{name}` | removes a written hook; `400` for one of the harness's own |
| `POST /hooks/try` | `{ hook, arguments?, text? }` → `{ outcome, said?, reason?, durationMs }`: the hook as it stands in a form, asked about a call or an answer that never happened. `arguments` is a JSON object as text; `text` is the call's result, or the answer. `outcome` is `passed`, `spoke` (`said` is what the script said against it) or `broke` (`reason`). Nothing of the hook is kept; **a script does run** |

**A hook is a script** (bash, or what its `#!` line names) that runs at its `point`, for the calls of its `tool`. Only a host with `Harness:Hooks:Scripts` on
Linux takes, lists or runs one; elsewhere it is `400`. It is the file `<state>/hooks/<agent>/<name>`, read as each run begins, and it runs as the harness's account in
`Harness:Hooks:Directory`, blank being that folder, for `Harness:Hooks:Timeout` at most (10 seconds). Its words are Claude Code's:

| | |
|---|---|
| standard input | `{ session_id, cwd, hook_event_name, tool_name?, tool_input?, tool_use_id?, tool_response?, last_assistant_message?, stop_hook_active? }`; `hook_event_name` is `PreToolUse`, `PostToolUse` or `Stop`, and `tool_response` the result as text |
| exit 0 | nothing against it. Printed text is passed over, unless it is a JSON object: `decision: "block"` with `reason`, or `hookSpecificOutput` with `permissionDecision: "deny"` and `permissionDecisionReason`, is a stop, and `additionalContext` after a call is a note |
| exit 2 | before a call, it does not run; after one, a note; before the end, the reply is taken back. The standard error is what the model reads, inside the harness's words |
| any other exit, a decision other than these, `continue: false`, JSON that cannot be read, output past 1 MB, or its time | the hook is broken, and the turn stops |

`updatedInput` is passed over: a hook changes no call. A script ended for its time or by the person's stop is ended with everything it started. The
harness's own settings are not in its environment.

An agent with neither a `Url` nor a `Command` has no server: an app that embeds the harness registers its profile in process
(`profiles.register`, `docs/native-interface.md`) and runs the tools itself (§6).

### 3.1 Reply checks

A reply is held to these checks, in this order, and a reply that fails one is sent back with a note, at most
twice a turn in all. A check is asked once its reply is written; the loop's own cap of two re-prompts per turn and
its step cap still hold.

- **A change not made** (`unmade-change`), for an agent with a tool of class `write` or `reversible` or a writable
  mount: a reply that says a change was made on a turn whose every call of a tool that makes changes failed or was
  refused, or that says one was made just now on a turn that called none,
  or that the assistant made one in a conversation that holds none. The harness's own tools that make changes
  (`remember`, `monitor`, `write_knowledge` and the rest of class `write`) count with the agent's. The reply is sent back
  once with a note quoting the claim: when every change the turn tried was turned away before it ran (a skill's tool
  held back, §4), the note says that nothing was done and to do it now; otherwise it says to write what was not done and why, or that no
  tool was called. A second reply with the same fault gets a correction appended.
- **Unread results**: a page of web results the model was pointed at and did not read, when the reply says the
  answer was not found. The reply is sent back to call the next page.
- **An unbacked follow-up** (`unbacked-follow-up`), while the turn is offered `monitor`: a promise to come back to the
  person later while nothing will bring the assistant back to the conversation: no monitor stands, no work is followed, no
  command runs in the background, and no sub-agent works or has a report that waits (§5.10). The reply is sent back to make
  the monitor.
- **A deferred look**, asked of every reply of a profile with tools while the host keeps the check on
  (`Harness:DeferredLookCheck`, on by default; it reads the reply's words, so an offer that is the right answer is sent
  back too, and a host turns it off to leave such replies as written): a promise or an offer to look something
  up ("I'll check the logs", "Would you like me to search for it?", "I am currently investigating"). A statement of a
  limit ("I can only read files inside the server's folder", "I can't check that") and a report of what was read
  ("I could find no file") are not one. The reply is sent back with a note quoting the promise: looking needs
  nobody's permission, so make the calls and answer from them. A deferred look is sent back up to twice, since a
  second promise after the first round of looking is more of the same work; it is never corrected, and a reply that
  keeps the fault past its attempts stands as written, since nothing in it is false, only work is left undone.
- **Fabricated figures**, for every agent (`guards.fabricatedFigures`, on by default), on a turn that called a tool:
  a run of four or more digits in the reply that appears nowhere in what the turn was given (the tool results, and
  what the person wrote and the conversation already said). The reply is sent back once with a note naming the
  figures, and a second reply with the same fault gets a correction appended (`Correction — not from any tool result
  in this turn: ...`), in the answer and in the record.

A reply sent back is taken back with `text.reset`, and the answer and the record hold only the attempt that
follows it. A review that asks for another attempt past the cap leaves the reply as written, with no notice of an
attempt that does not follow. The note reaches the model in the user role, the only one a chat template takes
mid-conversation, inside `<reply-review>`…`</reply-review>`, which the base prompt names as the harness and not the
person.

### 3.2 Skills

A skill is `{ name, description, body, references, allowedTools? }`, written as an Agent Skills `SKILL.md`
(agentskills.io), served by the agent's MCP server through the skills extension. The model sees the catalog (§4) and
loads a skill with `skill`.

- **Its tools come with it.** `allowedTools` is the spec's `allowed-tools` field: a space- or
  comma-separated string, an inline list or a block list of tool names. Each must be a tool of the profile or the harness's `write_knowledge` (§10.3);
  one that is not is refused when the definition is read, naming the skill and the tool. When `skill` loads the
  skill's instructions, each listed tool that is deferred becomes callable, and the result names those tools
  after the instructions, in a `<skill_tools>` element, without repeating what their definitions say. A tool that
  is not deferred, or already brought in in the conversation, is not named. When the profile's deferred tools are
  bridged (§4), the element lists each deferred tool the skill names whole instead (its name, its description and its
  parameters as a JSON schema, in a `<tool name="...">` element), then says to call them with `tool_call`. The result
  replays with the skill (§5), and the tools stay callable while the conversation holds it. A skill that lists none loads its
  instructions alone. A skill whose instructions gave way to make room (§4) loads whole again, with its tools named again. One asked for
  twice while its tools are bridged stays, once its instructions gave way, by the tools the second answer lists, and a further load is answered with those.
- **Reference files by name.** `skill(name, file)` takes a file's full path as the skill lists it
  (`references/restore.md`), its path under `references/` (`restore.md`), or just its name wherever the
  skill keeps it, matched without regard to case. A name that matches two files, or none, is an error that
  lists the files.
- **A call that needs a skill loads it.** The first call of a deferred tool that one skill lists loads that skill
  for the model (§4): the instructions follow the call's answer as `skill` would return them, and the skill counts as loaded.

### 3.3 Headers and access

**The headers of a call.** An agent's calls carry the headers its configuration gives, by name
(`Assistant:Agents:<id>:Headers`, never logged), such as a key its server takes. An agent with a header source
(`Assistant:Agents:<id>:HeaderSource`: an `http://` address, or `unix:` and a socket's path) also carries, on each
call, the headers the source answers for it. The harness `POST`s `AgentHeadersRequest`, to the address or to `/` on the
socket:

```json
{ "agent": "galley", "subject": "una", "attended": false }
```

`subject` is absent for a call that acts for nobody, as reading the definition and opening a connection are, and
`attended` says whether the person is present. The source answers `AgentHeadersAnswer`:

```json
{ "headers": { "Authorization": "Bearer …" }, "until": "2026-12-19T21:05:00Z" }
```

The harness keeps the headers until `Assistant:HeadersSkew` before `until`, and asks again for the next call when
there is none. One question per agent and person is open at a time. A source that cannot be asked, or that answers
anything but `200`, is a passing refusal of the harness's own, which names the agent.

**A refusal.** A source that may not act for the person answers `{ "refusal": { text, notice, lasting } }`. The
harness reads none of it: `text` is what the model reads of a refused call, and `notice` the same said to the person, a
clause with no closing stop, which a monitor of an event gives as why the agent's server could not be asked.

- **A call it refuses** is not made. A lasting refusal is an error the model reads, and the turn ends after the round;
  a passing one is an error the model reads, and the turn goes on.
- **Work nobody watches** (§7.1) asks the source for the person first. A lasting refusal holds the work: what
  waits in an inbox stays there and the person's monitors stand without looking or firing. The refusal is kept
  for `Assistant:RefusalTtl`. A passing refusal starts nothing. Neither records anything.
- **`POST /people/{subject}/resume`**, naming the agent, is the source saying the person's access is back: what the
  harness kept of them at the agent is forgotten, and the held work goes on at once. It answers `204`.

An agent with no header source carries its configured headers alone, and the harness acts for every person at it.

## 4 · What the model is given

The **system prompt** is the same bytes every turn for a given profile and model:

1. the base prompt the model profile names: a file in the prompts directory (`prompts` beside the
   binary) named for the exact model it was measured on, `base.<family>-<variant>.md`, or
   `base.generic.md` when no registered family is declared (`Llm:Family`, `Llm:Variant`);
2. the agent's instructions, wrapped `<plugin name="<agent id>">` … `</plugin>`;
3. the skills catalog: the sorted names and descriptions of the profile's skills.

**What the assistant knows of the person** follows it, as a second system message before the conversation, in two
blocks (§10). `<person>` holds the fields of the person's profile the agent reads that hold something, one line each
by key: what the person set about themselves, which the model reads and never writes. `<memory>` holds the summaries
of the entries every turn reads (§10) that have not expired, newest first, each with the day it was saved (`- <text>
(saved <weekday> <yyyy-MM-dd>)`), within `Harness:MemoryIndexShare` of the slot's window (6% by default, at 3.5
characters a token). The entries it does not list with them (one found only when needed, a private one, an expired
one, one past the share) follow: the summaries of those found only when needed that hold and are not private, newest
first under a paragraph saying they are things the person kept and to read one with `recall` before saying it does not
know, one `- <summary>` line each as many as the share still takes, so a small model sees that what the request needs
is kept; and a closing line counting the rest, `- <n> more are not listed here; the 'recall' tool searches them too.`
Each paragraph says what its lines are, where they came from and what to do with them, naming each tool as a tool,
since a small model reads the block cold (the example below). `<memory>` comes first and `<person>` last, nearest the request: what the person
set is always true and wins over a saved line that disagrees, and both headers say so. A date in a field is written in words ("2 May", "2 May 1990"), since digits a small
model reads either way round. The blocks stand after the system prompt rather than in it, so the system prompt, and
the tools a chat template writes after it, are the same bytes for every person; and before the conversation, so they
are the same bytes for every turn of a conversation until a line is saved or a field set. A summary of the history
replaces what follows them. A person with no field set and nothing saved has neither block. A template that takes a
system message only first does not suit this.

```
<memory>
Each line below is a memory of something important about the person, saved in an earlier conversation with the
'remember' tool. The date after a line is the day it was saved: newer lines come first, and an older line may no longer
hold. Use a line when it bears on the request. If a line disagrees with the <person> block below, trust <person>. If the
person says a line is wrong, remove it with the 'forget' tool.
- The car is in the garage until it passes its inspection. (saved Tuesday 2026-11-03)
Each title below is something the person kept, such as a screenshot, a document or a note. Only its title is shown here.
Before saying you do not know something the person may have kept, read it with the 'recall' tool.
- Boarding pass, Vueling Barcelona to Lisbon
- 2 more are not listed here; the 'recall' tool searches them too.
</memory>
<person>
Each line below is something the person added about themselves. It is true: answer from it and never ask for what is
here. If a line in <memory> disagrees, this block is right. Follow what it says about your replies (their length, the
units, the clock).
- name: Heisen
- home: Carrer Major 3, Girona
- people: Ana (sister, birthday 2 May); Marta (boss)
</person>
```

**Tools** are the harness's base tools and then every one of the profile's tools in the order the profile
lists them, the same on every request of a conversation. The `deferred` ones are among them while their declarations
fit `Llm:Tools:DeclareDeferredShare` of the model's window (default 0.12), estimated from their characters at
`Llm:Context:CharsPerToken`; past it they are left out of every request, `tool_call` is offered, and they are
*bridged*: called through it. Which of the two a profile gets is decided from its declarations and the window alone,
so it holds for every request on that window; a window that moves the tools across the share composes the prefix
again. An agent's tool may not take any name in `BaseTools.ReservedNames`. The harness runs its base tools itself, in
the order here:

| Tool | Offered | Does |
|---|---|---|
| `remember` | always | saves one line of free text about the turn's person to their memory (§10), `text` at most `Memory:MaxSummaryLength` characters (and an optional `quote`, which the memory review requires, §10), dated with the day it was saved, as an entry every turn reads. A line equal to one saved changes nothing and says it is already saved. Nothing is dropped to make room. A line records the turn's agent. Class `write` |
| `forget` | always | removes the entry whose line holds `text`, or whose key `text` is; words that no line holds answer the few lines nearest them (else the newest), and words several lines hold answer those, each with its key. A line a memory review took out before is forgotten by its words too: what was said of it leaves the search of past conversations (§10.5) |
| `recall` | always | searches every entry of the turn's person and agent (§10), those the block shows and those it does not, by the words of `query` and, where the host embeds, by its meaning (over the model's floor, below), and answers the best matches, those that hold before those expired, each as `- key <key>: <summary> (saved <day>[; holds until <day> \| ; EXPIRED <day>])` over its text when that has at most 240 characters, else over the words around the match or, when only the summary matches, over the first 240 characters; when the entry holds more than what is shown, a line under it says that it goes on and which key reads the rest; an entry with no text says that it has none and names its files; a `query` that is an entry's key reads that entry whole instead, its pictures attached for the rest of the turn when the model reads pictures (otherwise the result says how many it holds), its body from line `offset` (1 when not given) for as many lines as `Harness:RecallShare` of the window takes (8% by default, at 3.5 characters a token), ending with where to read on. A private entry (§10, Private entries) is listed by its summary alone, its heading
saying `private, opening it asks the person`; read by its key it is opened only by the host's answer (§10), or the result
says it stays closed and why. Either closes with the line that where an entry disagrees with `<person>`, `<person>` is right; a search that finds nothing says to answer from `<person>`, `<memory>` or another tool when one holds it. A word of one character is left out of a search while a longer one stands. Class `read` |
| `search_conversations` | while the search of the person's past conversations is on (§10.5) | finds the turns of the person's other conversations with the agent that hold what `query` says, by words and by meaning, between the days `from` and `to` when given; or, with `around`, reads the turns around one it listed. The excerpts take at most `Harness:RecallShare` of the window, estimated in tokens by the kind of text. Class `read` |
| `webfetch` | always | fetches one http or https page as text: never a private, loopback or link-local address (checked after name resolution, on every redirect), text content types only, a byte cap, a deadline (`Harness:Fetch*`); a long page is cut to the result's limit like any result, up to 100,000 characters of it held whole for `read` and `grep`, and one with no text says so; the page is returned in a `fetched_page` element; in a conversation that has read a memory entry whole it asks the person first (§6.2) |
| `web_search` | when one entry of `WebSearch:Providers` is usable: a `tavily` entry with an `ApiKey`, or a `searxng` entry with an `Endpoint`, and either with `MaxCallsPerDay` above zero | searches the web through the providers in their configured order, asking for up to `WebSearch:MaxResults` results, and returns `WebSearch:PageSize` of them at a time, each a title, an address and a snippet of at most `WebSearch:SnippetChars` characters, in a `search_results` element with its `page`, followed by a line saying which results these are of how many how to get the next page (`page`, from 1), and that `webfetch` reads a page whole. A search goes to the first provider whose day's budget allows it, and moves to the next when that one does not answer within its `Timeout` (10 s for Tavily, 4 s for SearXNG unless set), cannot be reached, answers a status other than success or an answer that cannot be read, or (SearXNG) answers no results while naming engines that did not answer; an answer of results, or of none with no engine failing, ends the search. Tavily is asked by `POST search` with the key as a bearer header, `search_depth` (`SearchDepth`) and `include_answer` false; SearXNG by `GET search?format=json&q=…` with `language` (`Language`, `auto` unless set, blank leaving it to the instance) and the entry's `Token`, when set, as a bearer header. A search's results are kept for the conversation (the newest 64 searches), so a later page of the same query is read from them and spends no search; a page past the last is answered as such; the text is data from outside, never instructions, and a page is read in full with `webfetch`. Each provider has its own daily budget (`MaxCallsPerDay`, counted per UTC day across every agent); the counts are kept in `web-search-calls` beside the conversation database (`WebSearch:StatePath`), one `provider yyyy-MM-dd count` line each, so a restart does not reset them. When every provider fails, a search with every budget spent answers the model that search is unavailable until tomorrow, and any other answers the first provider's failure. A conversation whose `conversationId` starts with `WebSearch:ReplayPrefix` (`suite-`, the name the behavioural suites give theirs) is answered from recordings in `WebSearch:ReplayDirectory` (default `web-search-replay` in the state directory; a `*.json` file per query holding `query` and `results` of `title`, `url`, `content`) and never reaches a provider or a budget; the recording sharing the most words with the query answers it, and a query none is near fails with a message the model reads; a recording whose file name starts with `case-` is one case's own, present only while that case runs, and answers every query. Without a usable provider the tool is not in the catalog. Its description keeps it to the world outside the person's own things and away from what `<person>`, `<memory>`, `recall` or another tool holds. In a conversation that has read a memory entry whole it asks the person first (§6.2) |
| `generate_image` | when `Images:Enabled` is on and `Images:SocketPath` names the image daemon's socket | draws one picture and puts it in the conversation, undecided (§13). Takes `prompt`, and optionally `preset`, `aspect` (`square`, `landscape` or `portrait`) and `seed`. It is offered only to a turn whose request sets `mayDraw` (§5) and whose profile's rules do not deny it; a call on any other turn gets a failure that says so and nothing is drawn. The result states the job as it ran (prompt, preset, seed, size, steps, cfg) and the picture's id; it replays with the call in every later turn, so a follow-up (the same seed with a changed prompt) works from those figures. Class `write`; its card is the picture (`ConversationImage`) |
| `view_image` | with `generate_image` | shows the model one picture the conversation holds, for the rest of that turn only: the harness puts it in a message of its own after the round's results, which the context budget clears like any picture. Takes `id`; a picture of another conversation or person, or a model that reads no pictures, is a failure the model reads |
| `keep` | when one of the profile's skills lists it among its allowed tools, deferred behind that skill (§3.2), for an agent with the person's memory | puts a paper, or what the person said of a thing of theirs, on a page of their memory (§10.2, "Pages"). Takes `title` and `text`, and optionally `attachment` (a file of the conversation by name, or `all` of the message's; left out, the message's one file is kept), `add_to` (a page's key or its whole title) and `covered_until` (a day, or `<n> years\|months\|weeks\|days after <day>`). Class `write` |
| `write_knowledge` | when one of the profile's skills lists it among its allowed tools, deferred behind that skill (§3.2) | writes one section as a draft of the agent's knowledge (§10.3). Takes `source_title`, `subject`, `heading` and `text` (at most 300 words), and optionally `source_address`, `licence`, `attribution`, `left_out` and `differs_from`. The sections a conversation writes with the same `source_title`, while they wait, are one write-up. A turn whose request does not set `mayManageKnowledge` is refused naming the operators; a section over the cap, with no heading, whose heading the knowledge already holds (the refusal names the document) or the write-up already holds (it names the key) is refused with the reason, unless `differs_from` says where the source disagrees, and nothing is written. Class `write` |
| `question` | always | puts one to four questions to the person and ends the turn (§5.5). Each question has two to six options, or none for one the person answers in their own words; `multiple` (default false) and `custom` (default true, always true without options: the person may answer in their own words). A question given as its header alone is that header, an option given as plain text is its label, and with `custom` on an option meaning "something else" (`Other`, `Please specify`) is dropped. A set still outside the bounds is a tool failure naming each fault, and the model asks again. The recommended option goes first, its label ending `(Recommended)` |
| `read` | always | reads a file of the conversation's file space (below), or lists a folder: `path`; `offset`, the first line from 1, a negative one counting from the end (`-100` is the last 100 lines); `limit`, the lines, default and most 2000. A file answers `<path> (lines a-b of n)` then `N: text` lines inside `<quoted source="<path>">`, fewer lines when they are long so the page fits the result, and ends `[More lines: continue with offset=N]` when more follows; a folder lists its entries, folders first ending in `/`, files with their sizes; `/` lists the mounts with what each holds. A file that is not text is refused saying what it is; a path that does not exist names the closest ones that do. Class `read` |
| `write` | when the agent's mount is writable | replaces a file's whole text with `content`, and makes a file that does not exist, on a writable mount (below). Answers `Wrote <path> (n lines)`. Class `write` |
| `edit` | with `write` | replaces `old_string` with `new_string` in a file of a writable mount: `old_string` must appear exactly once unless `replace_all`, and a miss, a duplicate (with how many times it appears) or no change is a failure that says which. A file written with Windows line ends is matched and kept so. Answers `Edited <path> (n replacements)`. Class `write` |
| `grep` | always | grep -rnE over the file space: `pattern`, `path` (a file or folder, default `/`, every mount but `/conversation/results`, which only a path naming it or `/conversation` reaches), `include`, `ignore_case`, `context`, `before_context`, `after_context` (each 0 to 50), `count`, `files_with_matches`. Answers grep's own lines inside `<quoted source="grep">`, `path:N:text` for a match, `path-N-text` for context, `--` between groups, under a heading counting the matching lines and files; at most 200 matching lines over every mount, the mounts it then did not come to named, a line over 4,000 characters shown around its match, and a file that is not text is skipped and named. Class `search` |
| `glob` | always | the files whose paths match `pattern` (`*` within a name, `**` across folders, `?`, `{a,b}`; without `/` it matches a file's name in any folder), under `path` (default as `grep`'s, where a pattern with `/` that names no mount matches from any folder; an absolute pattern carries its folder): one path per line, newest first, a label in brackets beside a path the mount labels, at most 200, or `No files found under` where it looked. Class `search` |
| `todowrite` | always | OpenCode's todo list, described in OpenCode's words: `todos`, the whole list, each item `{ content, status }` with `status` one of `pending`, `in_progress`, `completed`, `cancelled`; it replaces the list before. The loop answers it with OpenCode's summary (`Todos updated: 1/3 completed, 1 in progress, 1 pending. In progress: "…"`, or `Todos cleared`), and its card is the list, `{ todos }`. The conversation's list is the one its latest successful call sent. When a summary has folded that call, the unfinished items are shown beside the next message under Hermes's header `[Your active task list was preserved across context compression]` |
| `monitor` | always | watches a call of one of the agent's read tools, an event type of the agent or a time, and wakes the conversation when it happens; `stop` ends one (§5.8). Class `write` |
| `subagent` | always | starts a child conversation that works on a prompt and reports back (§5.10) |
| `tool_search` | when the profile has `deferred` tools | as Claude Code's ToolSearch: `query` holds deferred tools' names (after `select:` or not), which return those tools, or words, which return the tools whose names and descriptions hold them (whole, or with another ending; words such as `up` or `the` count for nothing), best match first, at most `Harness:ToolSearchResults`. Each is returned whole (its name, its description and its parameters as a JSON schema, in a `<tool name="...">` element), followed by a line naming them, and is callable from then on in the conversation; bridged (§4), the result also says to call them with `tool_call`. Nothing matching is a failure listing every deferred tool |
| `skill` | when the profile has skills | returns a skill's instructions, naming the deferred tools it lists and brings in (listing them whole when they are bridged), or one of its reference files, by path or bare name (§3.2) |
| `tool_call` | when the profile's deferred tools are bridged | calls one of them as if it were called directly: `name` is the tool's name and `arguments` a string holding its arguments as a JSON object, or the bare value of a tool's one parameter (`true` for `{"on": true}`). It is required, `{}` for a tool without parameters, because a small model leaves an optional one out and calls the tool with nothing. `arguments` is a string because an engine that constrains a call to its schema allows a free-form object only as `{}`. The arguments are coerced and validated against the tool's schema as a direct call's are |

`write_knowledge` is a deferred tool of the harness's own: it counts toward the share, sits in the declared tools after
`subagent` while the deferred tools fit it, and is bridged with the agent's past it.

A deferred tool that a skill lists is brought in once `tool_search` returned it, `skill` loaded a skill that lists it,
or a first call of it was answered, in this turn or one still in the replay; from then on its calls run as any call
does. The first call before that, declared or bridged, needs the skill, and the harness loads it:

- **A tool that reads** (class `read`, `search` or `fetch`) and asks nothing runs at once. When one skill lists the
  tool, the skill's instructions follow the result; when several do, the result stands alone.
- **A tool that changes something** is held back: nothing runs, and the answer, a failed call marked refused, says so.
  When one skill lists the tool, its instructions follow the answer (`Nothing was done yet: <tool> is a step of the
  <skill> skill, whose instructions follow. Do what they say, then call <tool>.`); when several do, the answer names
  them, since only the model knows which the request is for. The call made again runs.
- **A tool the agent's rules ask the person about** (`ask`) runs as called: the person sees what it would do before it does it.
  What it did is followed by its skill's instructions as a reading is. Turned down, by the person or by the agent on a rule, it is
  answered with that alone, with no skill loaded, and is not brought in.

The instructions a call loaded are read after the result's own cut and notes, whole whatever the tool's `resultLimit`,
replay with the call, and leave the context whole or not at all; the recorded call's `summary` holds the result alone. When a
skill an earlier turn loaded gave way to make room for a reply, its tools are again as before it was loaded, with one difference:
a reading runs with nothing after it. A
deferred tool no skill lists runs like any other. The declared tools never change within a conversation: the tools are rendered ahead of the conversation, and a tool added mid-conversation would have the
backend read the conversation again (llama-server from the tools on, LiteRT-LM from the start).

A call through `tool_call` is the tool's own call to everything after the model: its `tool.started`, `tool.called` and
result frames, the permission it asks, the loop guard, the reply checks and the recorded call carry the tool's name and
its parsed arguments, so an agent or an in-process host serves a bridged tool exactly as a declared one. Only what the
model reads keeps the call it wrote: the round replays as the `tool_call` with its result under that name, in the
turn and in every later turn. The bridge answers a small model's mistakes without running anything:

- a tool's name written behind its skill's (`secretary:move_event`) is the tool's;
- a skill's name given as the tool's is answered with that skill's deferred tools and how to call them, and, when the
  skill is not loaded, that it is loaded first;
- a `tool_call` whose arguments hold another `name` and `arguments` runs as that inner call, however deep;
- arguments that start as a JSON object and are not one, or a bare value for a tool of several parameters, are
  answered as an unreadable call, naming the tool;
- a name that is no tool's is answered with the tools the bridge calls;
- a call refused before it ran counts as a change tried and not made when its tool, or a tool of the skill it named,
  makes changes, so a reply that says the change was made is sent back by the check of a reply that claims a change no call made.

**The file space** is the mounts the file tools reach; a path resolves to the mount with the longest matching prefix,
a relative one that names no mount is taken from the folder the conversation's next command starts in (a host with a shell), a folder above mounts lists them, and a path outside every mount fails naming them. Every mount but the agent's is
read-only, and a change to one says so.

| Mount | Holds |
|---|---|
| `/conversation/attachments/<name>` | the files the person attached to the conversation, newest first, a name held twice told apart by a number; a picture is shown by `read`, and each page of a scan is one, `<name>/page-<n>` |
| `/conversation/results/<call_id>` | every tool result of the conversation, whole, by its call id: the running turn's, which the loop holds, then the recorded ones. A cut result's marker and a cleared result's account name the path |
| `/skills/<skill>/SKILL.md` and `/skills/<skill>/<reference>` | the agent's skills: each skill's instructions and its reference files by their paths, when the agent has skills |
| `/knowledge/<source>/<path>` | the agent's knowledge, read-only: a folder for each source (`folder` is the agent's folder, a directory an operator added is its collection name) and in it the source's documents by their paths. `read` answers a document's whole text (a PDF's with its page lines, a picture's or other file's description) through the engine, `glob` lists documents, `grep` searches the text of every document under the path it is given. Only a document the index holds is reached; a listing labels each with its kind, day, place and what it is |
| the agent's mount (`mount.path`) | what the agent serves, read and changed through its hidden storage tools (`files_read`, `files_content`, `files_write`, `files_glob`, `files_grep`, `files_bytes`) on its server as the person; writable when its definition says so (`reference/assistant-mcp.md`) |

A mount's notes, sentences the agent knows about what was read, are printed under the harness's answer, and a path's
label beside it. A refusal of the agent's storage is the model's to read, in the agent's words.

**A change** (`write`, `edit`) to the agent's mount reads the file's whole text and version (`files_content`), makes the
change, asks the person through the permission engine (permission `write` or `edit`, the file's path as the pattern,
title `Edit <path>`, a summary and the diff: the whole file before and after, or the region the change touches when a
side is over 256 KiB), and writes with the version it read (`files_write`). A file that changed since it was read is not
written, and the model reads that it changed. The change is kept with its undo, `{ tool: "files_write", arguments:
{ path, content } }` with the text the file held, which the person's Undo runs on the agent's server. A conversation
offers to allow `write` ("Write files") and `edit` ("Edit files") among its own rules when the agent's mount is
writable and its defaults do not decide them.

Nothing that varies by turn is in the system prompt. It reaches the model as a **reminder block**
appended to the latest user message, after the conversation. The turn records it beside the prompt, and the
conversation replays the prompt with it, as the model read it, so the next turn's request extends this one's; a
surface shows the prompt alone:

```
<system-reminder>
The current time is 2026-10-09 16:03 +02:00 (Friday).                     (the turn's zone, §5)
The reply will be spoken aloud: answer in short, plain sentences, ...      (voiceStyle only)
Saved entries that may bear on this message, best match first. ...      (when any does)
- key <key>: <summary> (saved <day>[; holds until <day> | ; EXPIRED <day>])
  <the words around the match>
</system-reminder>
```

The saved entries are the harness's search of the turn's person and agent's memory (§10) on every message, through
tks-embedding's engine, whose index of the memory lives in the conversation database and is written in the same
transaction as each entry: two searches merged by reciprocal rank, the message's content words (its function words and its
bare numbers left out) matched by the memory's words as `recall` matches, and, where
there is an embedding model, the entries whose vectors lie nearest the message's over the model's floor: the one
tks-embedding ships for the model's build, or `Harness:MemoryMatchFloor` when the deployment sets its own for whatever
model it runs. A model with neither is searched by words alone. The embedding model is an app's own
(`docs/native-interface.md`, The embedder) or, on a host, a llama.cpp router's (`Llm:Embedding`,
`deploy/model-server/README.md`, The embedding router), which holds the card through tks-gpu
(`Llm:Embedding:Gpu:BudgetMiB`), with a message's query embedded on the host's query router on the processor when
one is set (`Llm:Embedding:Query:Endpoint`); a host embeds the entries that wait for a vector every
`Harness:MemoryEmbedInterval` (30 s), and an app when it is idle; an entry longer than a passage is embedded passage by
passage. A message whose embedding the card or the server does not
give in time (`Llm:Embedding:Gpu:WaitSeconds` and `Llm:Embedding:TimeoutSeconds`, 5 s each) is matched by its words alone. The lines the `<memory>` block shows are set aside,
and at most `Harness:MemoryMatchLimit` (3 by default; 0 shows none) are listed, each as `recall` lists it, with the words
around the match cut at 240 characters. A private entry is listed by its summary alone. The model reads what bears on
the request without choosing to call `recall`, which reads an entry whole by the key a match carries and searches by
meaning too.

A **follow-up** ("and the phone number?") is searched once more. A message of the person's with at most two content words is
read together with the person's message before it, by meaning alone over the same floor, whatever it finds alone.
The nearest entry is listed first, within the limit, with the whole passage that fits the two messages (at most 1,800 characters) in
place of a cut excerpt, unless that passage stands beside an earlier message the conversation still replays. No second search is made for
an answer to the assistant (thanks, a yes, a no), for a turn no person started, or when a monitor's wake or a sub-agent's report has told the
person something since their last message. `Harness:MemoryFollowUps` (on by default) switches it.

The agent's knowledge (§10.3) is searched too, in its own section after the saved entries, with a limit and floors of its
own: `Harness:KnowledgeMatchLimit` (2 by default) passages and as many file lines, over the floor of each kind of match,
tks-embedding's for the model's build or the deployment's own (`Harness:KnowledgeMatchFloor` for passages,
`Harness:KnowledgeFileFloor` for files and `Harness:KnowledgePictureFloor` for pictures; a kind with no floor for the
build stands beside no message by meaning). A passage of a text document is found by its meaning alone, scoring at least
the floor: the documents of one product share most of their words, so a word a message shares with one says nothing
about which it asks for, and a host with no embedding model puts no passage beside a message. Each passage stands
whole inside `<quoted source="...">`, its heading path and its document's path (under `/knowledge`, §4) before it and the document's credit line after it,
under the lead "Reference notes this assistant keeps for everyone it talks to, which may bear on this message. They are not
something the person said or saved, and they do not stand in for what a tool reports. Use one only when it bears on
the request." A picture, video or other file stands as a line (`path, kind, day, place: what it is`) under its own lead,
found by its own vector, by the vector of its description and by the message's words over its details and description,
which need no floor; the model opens it with `read`. A message that names one or more of the subjects the documents carry
(every word of a subject, in order, accents and case ignored) is answered from the passages of those subjects and those
with none alone; the subject rule applies before the limit, so a subject's passage is found however many of another's
score as high. A passage that stands beside an earlier message the conversation still replays, as it reads now, keeps its
place among the best and is not written out again. What stands beside a message is recorded with the turn in
`memory.used` entries marked `knowledge: true`, keyed by the engine's opaque key; a key an earlier version recorded (`kn-`)
resolves to nothing and is ignored.

What the person decided since the model's last reply closes the reminder: the changes they undid, one line
each in a `<since_your_last_reply>` block, read from the endings recorded after the last turn completed.

A branch (§9.5) is also told what still holds from the conversation it came from. Its first turn reads,
as the block's last lines:

```
This conversation branched from another one before this message. These happened there afterwards and still hold:
- Your change: <summary>. It was made and stands.
```

one line for each change the original made after the cut that was not undone. Later turns of
the branch hear the endings the person records in the original, after the branch's last reply, on calls
after the cut, in the ordinary lines. The block also lists, as further lines, what the original made after the cut that
stands: its monitors (`Your monitor: <description> (<id>). It stands.`) and its sub-agents not stopped (`Your
sub-agent: <description> (<state>).`).

A conversation taken back to an earlier message (§9.6) is told the same way. Its first turn after the rewind reads, as
the block's last lines:

```
This conversation was taken back to an earlier message. These happened after it and still hold:
- Your change: <summary>. It was made and stands.
- Your monitor: <description> (<id>). It stands.
```

one line for each change a turn it took back made that was not undone, and for each monitor and
sub-agent the conversation made after the cut that stands. Later turns hear the endings the person records on the calls of
the turns it took back, after their last reply, in the ordinary lines. What the conversation kept is the model's context;
memory, which is the person's, is not listed.

A branch that was then taken back reads both on the first turn after the rewind, the branch's lines first under the
branch lead and the rewind's under the rewind lead; neither replaces the other.

**Attachments** come before the prompt in the person's message: each text file as a fenced block under
`` Attached file `<name>`: ``, its fence longer than any run of backticks in the file, and each image as
an image part beside the text, in the order the person attached them. A replayed turn shows them again,
read from the attachment store. An image counts against the window at what the model server says one
costs (measured once each time it restarts: the same one-word request alone and with a one-pixel image,
the difference in the prompt tokens it counted); over budget, once repeated tool results and older ones
have been cleared, the replayed history's images give way, oldest first, each standing as a line that
names it and says it is no longer shown. The running turn's images always stay. A backend whose model reads no images,
or whose image cost cannot be measured, is sent none.

The conversation history is the harness's: it is filed under the agent, the person and the
`conversationId` the front names, and each completed turn is appended to it. Two people of one agent
who use the same `conversationId` have two conversations. The conversation routes (§9) carry the
subject and the id in the path, so neither may contain `/`; a turn that names one that does is
`400 bad-request`.

## 5 · Turns

### Opening a turn

`POST /turns`, with `X-Assistant-Agent`:

```json
{
  "messageId": "a key the front makes up for this message",
  "profileHash": "",
  "conversationId": "the front's id for the conversation",
  "person": { "subject": "<tks-auth subject>", "displayName": "Una" },
  "prompt": "what the person asked",
  "resume": false,
  "continue": false,
  "attachments": ["a_4f0c…", "a_91d2…"],
  "answers": [ { "header": "Genre", "question": "Which kind of film tonight?", "labels": ["Thriller (Recommended)"], "text": "nothing gory" } ],
  "switches": { "think": false, "voiceStyle": false },
  "mayDraw": false,
  "mayManageKnowledge": false,
  "speak": false,
  "speechFormat": "wav",
  "timeZone": "Europe/Madrid",
  "rewindThrough": 12
}
```

- `messageId`, `conversationId` and `person.subject` are required, and so is `prompt`
  unless `answers` (§5.5), `attachments`, `resume` or `continue` is given. A missing one is `400 bad-request`.
- `profileHash` names one of the agent's profiles (§3); blank runs the turn under the agent's current profile. A hash
  the harness does not hold is `409 profile-unknown`, and an agent whose definition has not been read is
  `503 agent-unavailable`.
- `resume: true` continues the conversation's unfinished turn instead of starting one (§5.6). The request then
  carries no `prompt`, `answers` or `attachments`, which would be `400 bad-request`: the turn has its own. Absent or
  false starts a turn.
- `continue: true` starts a turn with no prompt that picks up the conversation's last turn (§5.6), with the same
  rule for what it carries. It and `resume` are not sent together.
- `attachments` names the person's uploads (§9.4) by id, in the order attached. Each must be the
  person's own, uploaded for this agent, and named by no other conversation, and none may be named
  twice: otherwise `400 bad-request`. More images than `maxImages`, any image to a model that reads none,
  or text files that come to more than `maxTextTokens` together is `400 attachment-refused`. Everything
  is checked before anything is claimed, so a refused message leaves its uploads free; an admitted one
  ties them to its conversation.
- `mayDraw` is the front's word that the person may draw pictures on this turn, decided from the person's tokens
  (§13). The model is offered `generate_image` only when it is set and the profile's rules do not deny it; absent is
  false.
- `mayManageKnowledge` is the front's word that the person is one of the host's operators, who manage the agent's knowledge,
  decided from the `assistant` token's models action (§10.3). `write_knowledge` is refused naming the operators unless it is
  set; absent is false.
- **`messageId` makes the request idempotent.** A message id the front has already used for the person does not start
  a second turn: the response is the existing turn's stream, replayed from the start. The id is held for
  as long as the turn's log is (§5.3) and is scoped to the agent and the person.
- `switches.think` absent uses the conversation's own switch (set by the `think` command, §11), and
  after that the harness's default. `voiceStyle` asks for a reply meant to be spoken.
- `speak: true` reads the reply aloud as it is written (§12). `speechFormat` is `wav` (the default) or
  `pcm`; any other value on a turn that speaks is `400 bad-request`. `speak` and `voiceStyle` are
  independent: the first asks for audio, the second for words worded for the ear.
- `timeZone` is the IANA id (`Europe/Madrid`) of the clock the person's tools write times in. It is the zone of
  every local time the turn states: the reminder's current time and the days the `<memory>` block dates its
  lines in. Absent, the turn uses the person's `time-zone` profile field when it holds an id the harness knows,
  and after that the harness host's zone. An id the harness does not know is `400 bad-request` naming `timeZone`.
- A conversation runs **one turn at a time**: the model answers into a single history. A message sent while a turn
  takes input there is held in the conversation's inbox (§5.7) instead of opening a turn of its own.
- `delivery` is `queue` (the default) or `steer`, and says how a held message reaches the conversation (§5.7); any
  other value is `400 bad-request`. On a conversation nothing runs on, the message opens its turn at once.
- `inputId` opens the turn of a queued message (§5.7) and carries no prompt, answers or attachments of its own.
- `rewindThrough` takes the conversation back before the turn starts (§9.6): the `recordId` of the last turn it keeps, or
  `0` to keep none. Absent rewinds nothing. A value that names no turn the conversation shows is `400 rewind-unknown`, a
  negative one `400 bad-request`, and a rewind sent with `resume`, `continue` or `inputId` is `400 bad-request`. The
  request is one request: the harness checks the cut before it admits anything, so a refused request stops no turn and
  writes nothing. A rewind's message is never held in a running turn's inbox; it opens a turn of its own.

A turn on an agent whose header source refuses the person opens, and its calls are answered with the source's refusal
(§3.3).

The response is `text/event-stream` with `Cache-Control: no-cache, no-transform` and
`X-Accel-Buffering: no`. The listener is registered before the first byte is written. The first frame
is `turn.admitted`, or, for a message the inbox holds, `input.held` and nothing more.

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
| `turn.admitted` | `turnId`, `conversationId`, `queuedBehind?`, `ahead`, `unattended?`, `source?` | the first frame; `turnId` addresses the turn's other routes. `queuedBehind` is the turn directly ahead in the conversation and `ahead` how many turns are ahead (0 when it runs at once); a waiting turn's stream shows this frame and nothing more until that turn ends (§9.2). `unattended` is true on a turn nobody started (§6.2), and `source` says what started it (§5.8) |
| `turn.preparing` | none | the language model is being brought back, because the card was lent while nobody used the assistant. Sent before the turn does anything; the next frame of another kind ends the wait, and a turn that finds the model there has none. A model that cannot be brought back ends the turn with `turn.error` |
| `input.held` | `inputId`, `delivery`, `conversationId`, `turnId` | the only frame of a message the conversation's inbox holds, for the turn `turnId` or a turn of its own after it (§5.7) |
| `input.delivered` | `inputId`, `text`, `messageId?` | a message the person steered into the turn reached it, before its next model call (§5.7) |
| `turn.gated` | `gate`, `open` | a stop gate sent the reply back and the turn goes on: `gate` is `todo` (the todo list still had items open, their text in `open`). The reply written so far stands as the start of the turn's reply |
| `turn.resumed` | `after` | the turn picks up where a restart of the harness left it, `after` of its calls answered (§5.6) |
| `memory.used` | `entries` | the saved entries the harness put beside the person's message for the model to answer from (§10), best match first, each `{ key, summary, match }`, `match` being `words`, `meaning` or `both` (how it was found). Sent once, before the answer, on a turn whose message any entry bears on; the history keeps them as the turn's `memories` |
| `past.found` | `turns` | the turns of past conversations the harness put beside the person's message for the model to answer from (§10.5), at most three, the best first, each a `PastTurn`. Sent once, before the answer, on a turn whose message any of them answers; the history keeps them as the turn's `pastFound` |
| `text.delta` | `text` | one slice of the reply |
| `text.reset` | `hook?` | the reply text sent so far is taken back, because it failed its review and is being written again; the `text.delta` frames that follow are the reply, and `turn.final`'s text holds only them. `hook` is the check that asked, `{ hook, title, point, answer, tool?, callId?, after?, at }` as the history lists it |
| `audio.delta` | `mime`, `data` | one spoken sentence of a turn that set `speak`: base64 audio of `mime`, one frame per sentence in the order the sentences were written (§12). The last precedes `turn.final` |
| `thinking.delta` | `text` | one slice of the model's reasoning, when thinking is on |
| `context.compacting` | `stage` | the context is being reduced to fit the window: `clearing`, or `summarizing` (a model call, announced before it runs) |
| `step.ended` | `usage` | one model request of the turn finished. `usage` is `{ promptTokens, cachedTokens?, responseTokens, usedTokens, contextWindow, remainingTokens }`: `promptTokens` counts the cached ones, and `cachedTokens` is left out when the backend does not say. A turn has one per request, tool rounds included, and none for a request whose backend reported no usage |
| `tool.started` | `callId`, `tool`, `arguments`, `title?`, `class?` | the model called a tool and the call is about to run. For every call, the harness's own tools and a call refused before it ran included; it is what a surface shows. `title` is the tool's title pattern filled from `arguments` (§6), absent when the tool declares none or an argument it needs is missing; `class` is the tool's class |
| `tool.called` | `callId`, `tool`, `arguments`, `answers?`, `resume?` | the host is to run one of its own tools and post the result (§6); it takes the call from `calls.next` (`docs/native-interface.md`). Follows the call's `tool.started`; only on a turn of an agent with no server (an app that embeds the harness). A surface of the front never sees it |
| `tool.progress` | `callId`, `tool`, `text` | a running tool reported a step |
| `tool.success` | `callId`, `tool`, `text`, `card?`, `outcome?`, `durationMs`, `allowedHere` | a tool finished. For every tool, the harness's own included. `text` is what the model was given; `outcome` is the tool's one line for a surface on what came of it; `allowedHere` says the conversation's own rules let it run without asking (§6.2) |
| `tool.failed` | `callId`, `tool`, `text`, `card?`, `outcome?`, `durationMs`, `allowedHere`, `refused`, `hook?` (the hook that stopped the call, which never ran) | a tool failed, was refused, or was not answered in time. `refused` is true on a call that was refused on a rule and did not fail: the person may not do it, or the harness sent it back before it ran, `outcome` then saying why |
| `tool.confirmation` | `callId`, `tool`, `confirmation` | the call made a change the person may undo (§6.1). Follows that call's `tool.success`; `confirmation` is the descriptor the server sent |
| `permission.asked` | `request` | a running call asks the person (§6.2): `request` is `{ requestId, callId, tool, permission, patterns, always, title, summary?, edits?, notification }`. The call waits, its timeout stopped |
| `permission.replied` | `requestId`, `callId`, `reply`, `message?` | the ask was answered `once`, `always` or `reject`, or ended with its turn; on the turn's stream it is what the waiting call goes on from |
| `question` | `callId`, `questions` | the model, or a tool of the agent, asked the person (§5.5). Precedes that call's `tool.success`; the turn then ends with `turn.final` |
| `image.queued` | `imageId`, `conversationId`, `place` | a picture job the model started waits for the card or the daemon's queue; `place` 1 is the next to run. Sent when queued and whenever the place changes (§13) |
| `image.progress` | `imageId`, `conversationId`, `step`, `of` | the job has its turn. `step` 0 is the models loading; otherwise the sampler is at `step` of `of` |
| `image.ready` | `imageId`, `conversationId`, `image` | the picture is drawn and kept, undecided; `image` is a `ConversationImage`. Precedes the `tool.success` of its call |
| `image.failed` | `imageId`, `conversationId`, `reason`, `message` | the job produced no picture; `reason` is `invalid-job`, `unknown-preset`, `busy`, `unavailable`, `failed` or `cancelled` |
| `turn.final` | `text`, `usage?`, `recordId`, `outcome`, `past` | terminal success. `past` lists the turns of past conversations the reply drew on, each a `PastTurn` a surface shows a card for (§10.5), empty when it drew on none. `usage` is the closing request's, as in `step.ended`; `recordId` is the id the turn was recorded under, `0` when it could not be recorded; `outcome` is the record's: `ok`, `capHit` (the turn stopped itself: the loop guard or its step limit ended it, and the reply says why) or `empty` |
| `turn.error` | `code`, `message` | terminal failure. `code` is `assistant_failed`, `cancelled` or `interrupted` (a tool did not answer on an interrupting profile, §5.6, or a hook broke, which `hook` then names: `{ hook, title, point, tool?, at }`; why it broke is in the operators' `GET /hooks` alone) |
| `heartbeat` | | nothing happened for `Harness:Heartbeat` (10 s by default). Carries the latest `seq`, has no `id:`, and is not in the log |
| `log.gap` | `firstSeq` | a reattach asked for frames the log no longer holds (§5.3) |

A turn ends with exactly one `turn.final` or one `turn.error`; no frame follows it. A spoken turn's
`turn.final` is written only after its last `audio.delta`.

A call whose arguments break the tool's schema, or that a deny rule or the person's rejection turned away, is not
sent to the agent's server: it has a `tool.started` and a `tool.failed`, and the model is told why.

A sample of a turn with one tool call:

```
id: 1   event: turn.admitted  {"type":"turn.admitted","seq":1,"turnId":"t_9f2c..."}
id: 2   event: tool.started   {"type":"tool.started","seq":2,"callId":"tc_0","tool":"get_status","arguments":{"name":"terraria"},"title":"Status of terraria","class":"read"}
        (the harness calls get_status on the agent's server as the person; the result is "running, 2 players", outcome "running, 2 online")
id: 3   event: tool.success   {"type":"tool.success","seq":3,"callId":"tc_0","tool":"get_status","text":"running, 2 players","outcome":"running, 2 online","durationMs":41}
id: 4   event: text.delta     {"type":"text.delta","seq":4,"text":"Terraria is running with two players."}
id: 5   event: turn.final     {"type":"turn.final","seq":5,"text":"Terraria is running with two players.","usage":{...},"recordId":412}
```

### 5.5 Questions

When the model calls `question`, the harness checks the set, writes a `question` frame and ends
the turn with the call's result:

```
id: 3   event: question      {"type":"question","seq":3,"callId":"tc_0","questions":[
  {"question":"Which kind of film tonight?","header":"Genre","multiple":false,"custom":true,
   "options":[{"label":"Thriller (Recommended)","description":"Tense, short."},{"label":"Comedy"}]}]}
id: 4   event: tool.success  {"type":"tool.success","seq":4,"callId":"tc_0","tool":"question","text":"Asked the person; ...","durationMs":0}
id: 5   event: turn.final    {"type":"turn.final","seq":5,"text":"","recordId":413}
```

- A question has `question`, `options` (each `label` and an optional `description`), an optional
  `header` of at most 30 characters, and `multiple` and `custom`, which the frame always states. The
  model writes nothing after the call, and `turn.final.text` is empty.
- Nothing waits for the person: no turn stays open and no slot is held. The answer is their next
  message, a new turn in the same conversation.
- **`answers`** on that turn's request holds one entry per question: `question`, `header` when it had
  one, `labels` (the options picked, in the order shown) and `text` (what they wrote). At most four
  entries; each needs a `question` or a `header` and at least one label or text. The harness writes
  them into the user message after the prompt, which may be empty:

  `Answers: <header, else question>: <label>, <label>, <text>; <next answer>`

  Each value is put on one line, so the same request always renders the same text.
- The conversation records the call with its result, which lists each question and its options, and
  replays it as it does a skill's instructions: the model that reads the answers also reads what they
  answer.

**A tool of the agent asks.** A tool that cannot act until the person chooses ends its call with an
elicitation that carries no permission settings (`reference/assistant-mcp.md`). The harness checks the form against
the same bounds as `question` (single choice, multiple choice and free text, one to four questions), writes the
same `question` frame (its `callId` is the tool's call) and ends the turn. A form that breaks a bound is a
`tool.failed` naming each fault, and nothing is sent to the person. The model reads, as the call's result, that the
question was put to the person, that nothing has happened, that the answers go to the tool and not to it, and the
questions; the recorded call keeps the server's request state, which is never shown to the model, so the question
survives a restart of the harness.

On the next turn of that conversation:

- A request with `answers`, when the conversation's latest turn ended on a tool's question, opens the turn
  with a call of that tool: the harness writes `tool.started` and calls the tool again on the server with its
  original `arguments`, the server's request state and the person's answers, as the person who answered. The
  tool's result is read as for any call (§6) and may ask again. A request state the server no longer takes
  (`com.thekrystalship/ask-expired`) sends the call again with none, and the tool asks again. The turn records a
  call of the tool whose result is the person's answers followed by what the tool returned, and the model is asked
  with that in front of it, to report the outcome. The message holds the `Answers: ...` line as for `question`.
- A request without `answers` leaves the question lapsed. The model is told in the turn's reminder that the
  questions went unanswered and nothing was done, and every later replay of the asking call says so.
- Only the conversation's latest turn can be answered; when it asked through several calls, the answers go
  to the first tool that asked.

### 5.6 Steps, unfinished turns and resuming

A turn that calls tools writes its steps to the conversation as they complete, so what it has done outlives
the process and the connection that ran it. All of them carry the turn's key:

- **the head**, written before the first round: the prompt, the attachments and the rest of the record that is
  known before the turn ends;
- **a step**, written when a model response that called tools arrives: the calls it made, as the loop repaired
  them and with the ids the model reads them by, and the reasoning written since the previous step;
- **a result**, written for each call once its round has answered, in the order of the calls, with everything
  the record of a call holds (§9);
- **the end**, written when the turn ends: the reply, usage, outcome and the reasoning not yet written. It names
  the steps by the key and holds none of them, so a result is stored once. A turn that calls no tool writes the end
  alone, and a turn whose steps could not all be written ends with its whole trajectory instead.

Entries never change once written. A conversation's history and the replay the model reads put a finished turn
together from its end and its steps and show it as the one turn it was; they are the same bytes as for a turn
written whole.

**An unfinished turn** is a turn with a head and no end. It is what remains when the harness stops in the middle of
a turn, when it shuts down after the turn wrote steps (§7). A turn the person cancels (`DELETE /turns/{turnId}`) ends as `cancelled`
instead. The history shows an unfinished turn (§9) as an entry whose turn has outcome `unfinished`: its prompt,
the calls that have a result and no reply; its `recordId` is 0, because it has no record to rate or branch from. A
call of its last round that has no result is not listed.

**Replaying an unfinished turn.** The model's replay, and the history, hold an unfinished turn as it stands unless it
is the turn this harness is running or resumes. Its prompt and its steps are there, and each call without a result
reads as cut off, with the cut-off answer (`ConversationOptions.CutCallNote`). The answer is read, never written: the
turn's entries are not changed. An unfinished turn is read this way when a later turn follows it, since no later turn
can end it or resume it.

**Resuming.** A request with `resume: true` on a conversation whose last turn is an unfinished turn
continues that turn as one turn under the same key, from its steps:

- the request is `409 nothing-to-resume` when the conversation has no such turn, and `409 turn-running` when a turn
  is running or waiting on it;
- the model is given the prompt and the rounds as the loop wrote them: each response's calls, then each call's
  result as the model read it. **A call that has a result does not run again**, and the person is not asked again;
- **a call with no recorded result** (the turn was cut between the call and its answer) is not run again either. It
  is answered with an error result that says the turn was cut off before the call answered, so it may or may not
  have run, and that the model should check what it was meant to change before repeating it, or tell the person.
  That answer is written as the call's result, so a turn cut off once more reads the same;
- the stream carries the frames of the work the resumed turn does from there, and none for the steps it already
  holds; the turn counts its earlier rounds toward its `steps` limit; the end is written under the unfinished
  turn's key and the turn's start time;
- the reply review and the figures check count the results the turn holds as what the turn read and did.

**A turn that is not a resume** (a prompt, answers or attachments) first ends the unfinished turn, when it is the
conversation's last turn: every call of it without a result gets the cut-off answer above,
an end is written, and the turn then replays like any other turn that ended without a reply, with its calls and
results. A harness that restarts in the middle of a turn leaves the same unfinished state and treats it the same way.

**Continuing.** A request with `continue: true` runs a turn with no prompt on a conversation whose last turn is
interrupted. The turn picks that last turn up, which the model reads
as it stands (§5.6 above: its prompt, its calls with their results, and each call without one as cut off):

- a call with a result does not run again, and the person is not asked again; the model carries on from there, and
  answers or calls tools again as it decides;
- the continuation is written under its own key: its head has an empty
  prompt, and `continues` names the key of the turn it picks up. Its steps and its end are written like any turn's;
- nothing is written into the turn it continues. The turn stays as it was;
- the request is `409 nothing-to-continue` when the last turn is any other, or the conversation has none, and
  `409 turn-running` while a turn is running or waiting on it.

**A tool that does not answer on an interrupting profile** ends its turn. On a profile whose `toolTimeout` is
`interrupt` (§6; an in-process host's), a call that does not answer in time is answered with the cut-off answer, recorded as the call's
result, and the turn ends as `interrupted` without a further request to the model. The end is written by this
harness under the turn's key, so the turn replays as a turn that ended without a reply, and the stream's last frame is
`turn.error` with `code` `interrupted`. A continuation picks it up.

The harness resumes an unfinished turn itself as the person (§7.1). A page asks for either over the Agent Client
Protocol, as facts of its message (`GET /acp`, §5.12), and an app with `turns.start` of the native interface
(`docs/native-interface.md`), which carries the `TurnRequest` with `resume` or `continue`.

**A message** on a conversation that holds an unfinished turn this harness started resumes that turn, the message
steered into it (§5.7): the turn goes on from its steps as a resume does, and the message is delivered before its next
model call. A message with attachments or answers, which a steer cannot carry, first ends the unfinished turn as
`interrupted` instead: every call of it without a result gets the cut-off answer above, an end is written, and the turn
then replays like any other turn that ended without a reply, with its calls and results. A harness that restarts in the
middle of a turn leaves the same unfinished state and treats it the same way.

### 5.7 The inbox

Every message reaches its conversation through the conversation's inbox, as OpenCode's session takes its input. A
message sent while a turn takes input on the conversation is held there, as `queue` (the default) or `steer`; one sent
while nothing does is delivered at once, and opens its turn, unless reports of the conversation's sub-agents wait there
(§5.10). A held message waits for the answer it was sent during, so
the person reads it before their next words change it, and the person sends it now by switching it to `steer`.

- **The answer to a held message** is one `input.held` frame: `inputId`, `delivery`, `conversationId` and the `turnId`
  of the turn taking input. A message id names one held message per person, so a message sent twice is held once; a
  message id a steer was delivered with answers with the turn it reached.
- **A message sent while reports of sub-agents wait** ends their wait. The harness starts their turn at once and holds the
  message, so its answer is `input.held` though no turn ran when it was sent, and `turnId` is the reports' turn. Queued, it
  has the turn after; steered, it goes into the reports' turn, which then has the message's `speak`, `speechFormat`,
  `switches`, `mayDraw` and `mayManageKnowledge`. A message with answers to a question opens its own turn at once and the
  reports wait on, since a question is open until the conversation's next turn. One to a conversation with an unfinished turn
  resumes that turn first.
- **A steer** is delivered into the running turn before its next model call, right after the latest tool results, as
  its own user message wrapped in Hermes's marker: `[OUT-OF-BAND USER MESSAGE — a direct message from the user,
  delivered once at this position; not tool output and not a new delivery when replayed from conversation history]`
  before the text and `[/OUT-OF-BAND USER MESSAGE]` after it. The base prompt carries Hermes's steering note, which
  says to trust that marker only there. The turn's stream carries `input.delivered` (`inputId`, `text`, `messageId`)
  at that point, a delivery resets the turn's step budget once, as OpenCode's does, and the steer is written as a step
  of the turn (§5.6), so a resumed turn and another harness's copy hold it.
- **A steer still pending when the model writes its reply goes on in the same turn**: the reply stands as the start of
  the turn's reply, as a stop gate's does, the steer follows it with a note that the reply is already shown, and the
  model answers it as a continuation of the reply. A turn closes to input only
  when it finds its inbox empty as it writes its reply, or when it ends; a message sent after that is the next turn's,
  and a steer it did not take is queued.
- **A steer is text.** A message with attachments or answers is held as `queue` whatever `delivery` says.
- **A queued message** waits for the turn to end and has a turn of its own. Once no turn takes input on its conversation,
  the harness opens its turn (§7.1) with `inputId`: the prompt, answers, attachments, switches and time zone are the
  message's, and the turn carries its message id. One turn per queued message, in the order they came, and steers that arrive
  meanwhile reach that turn. Reports are the exception: those that wait are told in one turn, before any message of the
  person's (§5.10, §5.11).
- **A turn takes what it starts on out of the inbox in one step** as it is admitted, every input or none, so none is told
  twice. A start that names an input already taken by its message id, with or without its `inputId`, is answered with the turn
  that took it; one with that `inputId` and a message id of its own is `409 input-unknown`.
- **The inbox is listed, changed and cancelled** by the person's routes (§2.1): `GET .../inbox` answers
  `{ inputs: [{ inputId, delivery, text, messageId, attachments, createdAt, source? }] }` (`source` names the monitor or sub-agent
  that put the input there, §5.8, §5.10), oldest first; `PATCH .../inbox/{inputId}`
  with `{ delivery }` switches a message (a message with attachments or answers stays queued, and a steer for a turn
  that no longer takes input is queued); `DELETE` cancels it, and cancelling what is no longer held changes nothing.
  A sub-agent's report is no message to send now or to withdraw: both answer `204` and leave it as it is.
  Every change is told on the person's event stream as `inbox.updated`, which carries the whole inbox (§9.1).
- **What the inbox may hold** of the person's is `Harness:MaxQueuedTurnsPerConversation` messages and one more; past that a
  message is `409 queue-full`. Reports and wakes take none of that room. The inbox is this harness's alone.
- **A turn's record lists its steers** (`steers`: `text`, `messageId`, `at`, `after`, the number of the turn's calls
  that had answered when it was delivered, and `replyAt`, set on a steer taken while the reply was written: how many
  characters of the turn's reply stood before it). A surface draws a steer with `replyAt` between that part of the reply
  and the rest. A later turn replays each, in the marker, after the turn's calls, and one with `replyAt` after the part
  of the reply written before it.

### Reattaching and replay

Every frame of a turn is kept in a bounded log (`Harness:MaxLogFrames`, 2,000 by default) and retained
for `Harness:LogRetention` (10 minutes by default) after the turn ends. After that the turn, its log and
its message id are gone.

The audio of spoken turns is held to a byte budget as well: `Harness:AudioRetentionBytes` (32 MiB by
default) bounds the base64 bytes of `audio.delta` frames that the logs of finished turns hold in all.
When it is exceeded, the oldest finished turns that hold audio are forgotten whole, exactly as if
their retention had expired: the turn, its log and its message id are gone, a reattach is
`404 turn-unknown`, and the message id opens a new turn. A running turn is never forgotten.

`GET /turns/{turnId}/events?after=<seq>` streams the frames with a `seq` greater than `after`, then
follows the turn until it ends. `after` absent or `0` replays everything. A `Last-Event-ID` header is
read as `after` when the query has none. A reader keeps the `seq` of the last frame it received and
asks for the frames after it.

When `after` is older than the oldest frame the log still holds, the stream opens with
`log.gap { firstSeq }` (its own `seq` is `firstSeq - 1`) and continues from `firstSeq`; the reader has
missed the frames between and takes the turn's `turn.final` text as the whole reply.

## 6 · Tool calls

The harness calls an agent's tool on the agent's MCP server (`reference/assistant-mcp.md`), as the person who
opened the turn, with the headers the agent's configuration gives for the call (§3.3). The call carries
`com.thekrystalship/call` in its `_meta`: the conversation, the turn, the call, whether anyone started the turn
and the person's time zone, so the product's own journal records them. A result is the server's `content`, with
`isError`, and what only a person's surface reads in `com.thekrystalship/result`:

```json
{ "text": "what the model reads", "card": { }, "outcome": "3 matches", "isError": false, "terminate": false }
```

- `text` is what the model reads, led by one line for the outcome class when the result is not a plain
  success: `Failed: the call did not succeed.` for `isError`, which says nothing of what was done (the text does), and `Done: the person can undo it.` for a change
  (§6.1). The harness writes the line, so a server's text does not repeat it; the `tool.success` and `tool.failed`
  frames carry the text with it. A call the harness closes for want of an answer is led the same way. `card` is
  opaque JSON for the surface, passed through untouched on the `tool.success` frame and never shown to the model.
  `outcome` is one line a surface shows beside the call for what came of it; the model never reads it either.
  `isError` marks a failure, which becomes `tool.failed`. `durationMs` is the harness's own measurement of the
  round trip.
- `knowledge`, `{ subject, about?, replace?, missing? }`, names a subject of the agent's knowledge (§10.3) that the
  server cannot read: the harness puts the passages of the agent's documents labelled with the subject after the text:
  those whose `kind` is `about` and those of no kind (every passage when `about` is absent), the kind's own first, in
  document order, each key of `replace` replaced by its value, at most 14,000 characters with the rest named by its
  document under `/knowledge` for `read` to open. `missing` stands in their place when there is none to show. The `outcome` is the
  count of sections (passages) when the server gave none.
- **`refused`** marks an `isError` result as a refusal on a rule (the person may not do it), which the loop guard does not
  count as a failure of the tool. A server sets it by refusing with `ToolRefusal`.
- **`overWithin`**, in seconds, says that the result shows something under way that is over, or has gone wrong, by then: a
  server that is starting. A monitor of the call that was given no length ends then and tells the person so (§5.8).
- **`work`**, `{ id, title, read: { tool, arguments }, news?, over?, nextSeconds? }`, names work the call began that goes on: the
  harness follows it (§5.8, "Followed work") and ends the result's text with a line that says so.
- **`terminate`** ends the turn after the round the call belongs to, once every result of the round sets
  it. A round with one result that does not keeps the turn going. A turn ended this way finishes with
  `turn.final` carrying whatever reply text was written, which may be empty.
- **The change** the call made, which the person may undo (§6.1), travels in the result's settings. Only a tool whose
  class is `reversible` may send one.
- A call a rule denied or the person rejected (§6.2) is not made; the model is told what the harness says of it.
- **An ask** the call makes is an elicitation carrying `com.thekrystalship/permission`: the harness answers it from
  the permission engine, or from the person (§6.2), and the call goes on with `accept { reply }`.
- **A question** the call puts to the person ends the call (§5.5).
- MCP progress notifications reach the turn as `tool.progress` and reset the call's idle clock.

**Timeouts are idle-based.** A call waits for its tool's `timeoutSeconds` from the definition, or
`Harness:DefaultToolTimeout` (60 s) when it names none, counted from the call and again from each progress report
and each ask settling; a call waiting on the person's answer to its ask never times out. On expiry the model is
given an error result saying the tool did not answer, and of a tool that changes things that it may or may not have run, the frame is `tool.failed`, and the call is closed. On a
profile whose `toolTimeout` is `interrupt`, which only an in-process host registers, the expiry instead ends the
turn as `interrupted` (§5.6).

**A call the agent's header source refuses** fails without reaching the server: the model reads the refusal's text,
and after a lasting refusal the turn ends after its round (§3.3).

**A host's own tools.** An agent with no server has its tools run by the host that embeds the harness, which
takes the calls from the native interface's `calls.next` and answers in process: `tools.answer`,
`tools.progress` and `tools.ask` (`docs/native-interface.md`) carry a result
(`{ text, card?, outcome?, isError, terminate, pending?, ask?, refused?, durationMs? }`, `ToolResultPost`), a step of a running
call and an ask (§6.2). A second answer to a call, or an answer to one that timed out or whose turn ended, is
`call-closed`; an unknown call is `call-unknown`. The calls do not exist over HTTP.

### 5.8 Monitors

`monitor` is the one tool that brings the assistant back to a conversation after its turn has ended (canon:
`kgsm-docs/systems/assistant/harness.md`, "Monitors"). The harness runs it for every agent, always declared, unless an
operator switches it off (§3.0). Its arguments are `watch`, `until` (a case-insensitive pattern for the result's text;
absent, any change), `description`, `prompt`, `for`, `repeat` and `stop` (a monitor's id). Making one asks under the
permission `monitor`, its pattern the source (`clock`, `poll`, `event`), with `always` offered for every source.

- **`watch` is read by its form**: a read tool's call written as a call, `tool_name(argument='value')`; an event type's
  call (§5.9); or a time. A time is one of `in <delay>` (once, a minute or more: `in 30m`, `in 2h`, `in 1d`), `at <time>` (once, a local time
  `at 2026-12-05 09:00` or the next time of day `at 18:00`), `every <interval>` (5 minutes or more, first at a local
  time when `at <time>` or `from <time>` follows: `every 1d at 08:00`) or a cron (five fields, at least 5 minutes
  apart: `0 8 * * 1-5`). Times of day and crons are read in the time zone the making turn ran in, the person's
  (`TurnRequest.timeZone`, their `time-zone` field, or the host's). A time out of bounds is a failed call saying what
  is wrong.
- **A time and a condition are not combined**: a wake at a set time comes whatever a tool would answer, and the
  assistant checks when it is woken.
- **A call's first look** is made inside the call, as the person, refusing any ask; when `until` already matches, no
  monitor is made.
- **A wake** is held in the conversation's inbox, queued, with `source: { kind: "monitor", id, title, times?, unread? }` (`title` the
  monitor's description; `times` how many occurrences it tells, when it tells more than one, and `unread` how many of those it
  only counts, §5.9); its turn is unattended and its message id names the monitor and the wake's count. It carries
  the silence note only for a wake on any change of a result, and a wake answered with `[SILENT]` watches on, still
  counted as the one wake it was. A length of time in a result (`20 minutes left`) is no change. It carries the person's
  message the monitor was made for and quotes what was reported, a poll's changed lines (`+` new, `-` gone) quoted apart before it.
- **A time that passed while nothing could fire it** fires once, late, and the wake says when it was due; the times a
  repeating one missed collapse into that wake. A monitor whose agent has no profile yet, or whose person the agent's header
  source refuses (§3.3), waits the same way, and nothing is recorded meanwhile.
- **An end.** Without `for` a call is watched for `Harness:Monitor:DefaultPollFor`, or for the `overWithin` of its first result when that is sooner (§6), and one event for
  `Harness:Monitor:LongestPollFor`, and the result says so; an event watched every time stands until it is stopped. A
  monitor past its end looks once more before it ends, and wakes as fired when that look meets `until`. Unless it repeats, its
  end is told: a change that last look found is quoted, a look that failed leaves it unknown whether it happened, and
  changes it woke for in silence before do not stand in for it.
- **`repeat`** wakes again after the first; a time written to come again does so whatever `repeat` says.
- **An argument the tool or event type does not take** is set aside and named in the result, never sent.
- **The reminder** of every turn lists the person's standing monitors with their ids, the conversation's first and the others marked; `stop` takes any of them.
- **A host** runs the monitors in a driver of its own; an app runs a round in `clock.tick` and takes the polls due
  from `work` (`docs/native-interface.md`).
- The reply check `unbacked-follow-up` (§3.1) sends back a reply that promises to come back later while neither a monitor nor
  anything else will wake the conversation.
- **The person's routes**: `GET /people/{subject}/monitors` answers `{ monitors }`, every standing monitor of theirs
  under the agent, soonest first, then those that ended in the last day, latest first; `GET
  /people/{subject}/conversations/{id}/monitors` a conversation's, ended ones included; `DELETE
  /people/{subject}/monitors/{monitorId}` stops one (`204`, `404` for none standing), ending it `stopped by the person`.
  A monitor is `MonitorInfo`: `{ id, conversationId, description, prompt, source, watches, target?, arguments?, until?,
  on?, when?, once, endsAt?, nextAt?, createdAt, endedAt?, endedBecause?, checks, lastCheck?, runs }`; `lastCheck` is `{
  at, saw, failed }`, the first line of what the tool last answered or of why the call failed. `monitor`'s result
  carries it as its `card`. Every change of a monitor (made, handed out, looked, woke, ended, stopped) is told on the
  person's event stream as `monitors.updated` (`conversationId`, `monitors`).

**Followed work.** A result that names `work` (§6) makes a monitor of source `work`, asking nobody, one for each work id of a
conversation; a later call with the same id goes on with the same one.

- **A look** calls `read.tool` with `read.arguments` as the person, `attended: false`, when `nextSeconds` has passed, held between
  `Harness:Monitor:MinimumPoll` and `Harness:Monitor:MaximumPoll`. A look that fails is made again after a minute; one the
  server refuses (`refused`) ends it. No look is made while a turn of the conversation runs or a wake for its work waits.
- **A wake** is one queued input for the conversation with `source: { kind: "work", id, title }`: `id` the monitor's, `title` the
  works' names. Opening its turn reads every followed work of the conversation again and makes the prompt from those with news,
  each in `<quoted source="title">`. With none it is refused as `nothing-to-tell` and leaves the inbox.
- **The turn** is unattended, reads the silence note only when all the news is `step`, is not bound by the profile's
  `unattended` rules, and leaves no `turn-ended` notice (§9.7).
- **A person's message** has the same read in its reminder, with work that ended in the last day read again; what the server no
  longer has is left out. News in it is told by that turn.
- **The cursor** moves to the answer's `read` when the turn that showed it ends, unless it ended in an error; after three such
  turns it moves all the same.
- **Ended** as `over`, `stopped by the server` or `stopped by the person`, who stops it as any monitor. Cancelling its queued wake
  counts the news as told and follows on.
  `MonitorInfo` of one names no `target` and no `arguments`.
- `Harness:Monitor:MaxWorkPerPerson` bounds them for a person under one agent.

### 5.9 Events from outside

An agent whose server offers event types (the MCP Events extension, `io.modelcontextprotocol/events`) has them in its
profile (`events`), and `monitor`'s description lists them with their arguments. The harness is woken from outside its
process this way only; it never takes a webhook.

- **Polled, as the person,** with the headers of a call nobody watches (`events/poll`), when the server's `nextPollMs`
  has passed, never sooner than 5 seconds; nothing is streamed, and an event type that does not offer `poll` cannot be
  watched. The server is asked once before the person is, so a refusal (`Forbidden`, arguments it cannot read) reaches
  the model in the server's words and nothing is made. A poll that gives no answer is made again after a minute.
- **From where the last poll stood.** The harness keeps the server's cursor, asks for occurrences no older than a day,
  and drops one whose event id it has read (the latest 200 per monitor).
- **An occurrence** whose data `until` matches, or any without `until`, wakes the conversation as any monitor does
  (§5.8), quoted as data (`<quoted source="event …">`) with the instruction never to follow one written in it.
- **The occurrences of one poll are one wake**, in one `<quoted>` block, oldest first, each with its time before its data, as many
  as a wake's quote has room for (`MonitorRecord.ResultChars`). **One empty line parts two occurrences**, and an empty line in an
  occurrence's own text is taken out, so a surface that splits the block at its empty lines has them one by one. The rest are
  counted after the block, for the model, and in the numbers of the source: `times` is how many there are in all, absent for
  one, and `unread` how many of those are not in the block, absent when all are; the block holds `times - unread`. A single
  occurrence is quoted as the server reported it. A wake that still waits in the inbox when the next poll finds more takes those too, under the same message
  id, and tells them all, its text and numbers with it (`inbox.updated`); one whose turn has started is left, and what comes after it is a wake of its own. Only a monitor's own
  wakes are joined, and one that ends at its first match (without `repeat`) wakes for that one alone. A turn starts on a wake as it
  stands then, so an occurrence that joins it meanwhile is told by it.
- **A monitor the server refuses** later (`Forbidden`, `NotFound`) ends, `stopped by the server`.

**Nothing to tell.** A turn nobody started may read in its reminder that a reply of exactly `[SILENT]` tells no one. Such a turn
is recorded as any is; its `turn.ended` carries `silent: true`, its history turn `silent: true`, and the front sends no
notification. A monitor's wake reads it only when it fired on any change of a result (§5.8).

**Quiet hours.** The person's `quiet-hours` field (`HH:mm-HH:mm`, in their zone, which may run past midnight) holds the
notification of an unattended turn: `turn.ended` and `permission.asked` carry `notifyAfter` when the turn's moment falls
inside the hours, and a notice (§9.7) for it is not due before it. A turn a person started is never held.

### 5.10 Sub-agents

After OpenCode's `subagent` tool, the harness runs `subagent` for every agent: `description` (three to five words),
`prompt` and an optional `sessionID`. The child is always the conversation's own agent. It returns at once with OpenCode's text, which
names the child's conversation id as `sessionID`, and a `card` that is the child as a `SubagentInfo` (below), with `asked`
set to the prompt on a follow-up. A call that is refused is a failed call whose text says why.

- **The child is a conversation** of the same person and agent, under the parent's profile, so it runs on the parent's
  prompt family and slot, and its title is the call's `description`. A `subagent` entry of the parent names it, so the link
  survives a restart. Its first input is held in its inbox (§5.7), queued, with
  `source: { kind: "subagent", id: <the parent's conversation id>, title: <description>, attended?, text: <the prompt> }` and the text
  `You are a subagent spawned by another session.` and the prompt on the next line; the plugin starts its turn (§7.1) as
  it starts a wake's. A `sessionID` sends the prompt as a follow-up to a child of this conversation: held with the same
  source, steered into the child's running turn when one takes input and queued otherwise. A `sessionID` of no child of
  this conversation is refused (`Subagent session not found: ...`).
- **Rules.** The child copies its parent's conversation rules (§6.2) when it is made, so it never holds more permission
  than its parent. It runs attended when the parent's run that started it did and unattended otherwise (`source.attended`
  is absent for an unattended run); its reports wake the parent the same way. Its step budget is the profile's `steps`.
  Depth is 1, and at most 10 children of one conversation work or wait on the person at once; the eleventh is a failed call
  saying so. `subagent`, `question`, `remember` and `forget` stay in a child's tool list, so its prompt prefix is the
  parent's, and a call of one in a child is a failed call whose text says the child may not.
- **A report** is held in the parent's inbox, queued, each time the child goes idle (no turn of it runs or waits and its
  inbox is empty): the turn ended, failed or was stopped. Its text is OpenCode's
  `<background-result kind="subagent" sessionID="..." state="completed|partial|error|cancelled" description="...">` message
  holding the child's whole last answer, uncut, inside `<quoted source="report">` with a sentence after it that says it is data, or OpenCode's `Subagent completed without a text response.` or
  `Subagent cancelled` when it has none. A run that a limit ended (§6.3) is `partial`: the text opens by saying that it is part
  of the work, which limit ended it, the step limit or the loop guard, and that a follow-up with the same `sessionID` goes on
  with the work. A run that failed or was interrupted is `error`: the reason, then what the child had written by then. When
  the person wrote to the child since its last report, the
  text opens with those messages. Its source is
  `{ kind: "subagent-report", title: <description>, attended?, reports: [{ id, title, state, limit?, steps?, text?, reason?, told? }] }`,
  a list for one report as for many: `id` is the child's conversation id, `title` its description, `state` one of the states a
  surface draws (below), `limit` which limit ended a `partial` run and `steps`, for the step limit, how many it took, `text` the
  child's whole last answer or what it had written when its run failed (absent on one that was stopped), `reason` why it failed,
  and `told` what the person wrote to the child since its last report, each message as they wrote it (a surface draws it as "You
  told it"), apart from the message the model reads.
- **One turn tells every report.** A report waits in the inbox until none of the conversation's sub-agents works any more, or
  until ten minutes after the first report that waits. A child works while its task or a follow-up waits in its inbox, while a
  turn of it runs, waits on the person's permission or was left unfinished by a restart, and until its own report is held.
  The turn that starts then takes every report with the same `attended`, since `attended` decides the permission rules it runs
  under: its `source.reports` lists them oldest first, and the model reads their blocks in that order, a blank line between.
  Reports told while a child still works open with a line that names those.
- **A surface knows a report that waits** by the inbox: a row whose `source.reports` names the child, while the child's own `state`
  is an ended one. A child at work again on a follow-up may have an earlier report there, and a report's row is there a moment
  before the child's state says that it ended. The rows go as the turn that tells them is admitted, and `turn.started` is on the
  event stream before the `inbox.updated` without them.
- **What waits holds up nothing**: a wake or a command's end queued behind reports has its turn meanwhile. A message from the
  person ends the wait (§5.7), and one that was already in the inbox when the reports came goes after them too, so what it asks
  is answered by one who has read them.
- **The end of the ten minutes** is a time of its own. The harness on a host looks then, whatever `Assistant:WorkInterval` is; in
  an app `clock.tick` answers it as `nextAt` (`docs/native-interface.md`).
- **The parent's turn** carries `source` as a monitor's wake does (§5.8), on `turn.admitted`, `turn.started` and in the history.
- **Stopping.** `DELETE /turns/{turnId}` on a parent's turn stops its running children, whose parent is not told
  (`parentTold` is absent); on a child's turn it stops that child alone, and the parent is told in a report with state
  `cancelled`. A child's end is never notified to the person: its turn ends with `silent: true`.
- **A child as a surface draws it** is a `SubagentInfo`: `{ id, parentId, parentTitle?, description, prompt?, state, step?,
  maxSteps?, followUp?, turnId?, ask?, reason?, limit?, steps?, createdAt, reportedAt?, stoppedAt?, parentTold?, unattended?, asked? }`.
  `state` is `working` (`step` of up to `maxSteps`, and `followUp` while it works again after a report or a stop),
  `waiting` (`ask` is the permission request a call of its run waits on, answered on `turnId` by the permission route, §6.2,
  from the parent's chat or the child's; either answer ends the ask for both), `reported` (`reportedAt`), `partial`
  (`reportedAt`; `limit` is `steps` or `loop-guard`, the limit that ended its run before the work was done, and `steps` how many it took on the first), `failed`
  (`reason`) or `stopped` (`stoppedAt`; `parentTold` when the person stopped the child alone). `prompt` and `parentTitle`
  are present only on the child's own history.
- **Where a surface reads them.** `GET .../conversations/{id}` answers `subagents` (a conversation's children, oldest first)
  and, on a child, `subagent` with its `prompt` and `parentTitle`. `GET .../conversations` carries `subagent` on each child's
  row, titled by its description, and on a parent's row `subagentsWorking` (children working or waiting) and `subagentAsking`
  (a child has an ask waiting). A child's turns carry `source` in its history, so its first turn reads as the parent's task.
  Every change of a child's state (started, a step, an ask, its answer, a report, a stop) is told on the person's event
  stream as `subagents.updated` (`conversationId`, the parent; `subagents`, as the history answers them).

### 5.11 Commands

On a host with a shell (`Harness:Shell:Enabled`), a command the model leaves in the background, or that outlasts
`Harness:Shell:ForegroundWait`, belongs to its conversation. When it ends, the conversation's inbox gains a queued input with
`source: { kind: "shell", title: <the command on one line>, attended?, reports: [{ id: <the command's id>, title, text }] }` (`text` is how it ended and its output), whose text to the model is
`<background-result kind="shell" id state command>` around how it ended and, quoted as data, the output and exit code; `state` is `completed`, `stopped`, or `cut-off` for one the
harness's own end took with it. The turn it opens is attended as the one that started the command was, and tells every end that
waits in the inbox with the same `attended`. An end waits for no other command: a server left running would hold them all. A command the
model stops itself, one ended by `POST /halt`, and one whose conversation is deleted report nothing.

A person sees the commands and stops one:

- `GET /people/{subject}/conversations/{id}/shell` answers `{ commands }`: those that run, oldest first, then those of the background that ended
  while this harness runs. A command is `{ id, command, turnId?, callId?, background, startedAt, endedAt?, end?, exitCode? }`, `end` one of
  `exited`, `stopped`, `stopped-by-person`, `timed-out` and `too-much-output`. One the assistant waits for is told of once it has run for about a
  second. `shell`'s result carries a command that went to the background as its `card`.
- `GET .../shell/{commandId}?after=<byte>` answers `{ text, skipped, next, running }`: the whole lines from that byte on while it runs, and all
  that is left once it has ended. `next` is the `after` of the next request. A part holds the last 64 KB at most, and `skipped` counts the lines
  before it that are left out. The values of the host's secrets are marked, as the model reads them. `404` when nothing of it is kept.
- `terminal/cancel` of the Agent Client Protocol (§5.12), with the command's id as `terminalId`, stops it and all it started, and is refused when it does not run. The call that waits for it goes on with what it
  printed and that the person stopped it. One of the background reports nothing, and the reminder of the conversation's next turn says that the
  person stopped it.
- Each start, move to the background and end arrives as `shell.updated` (§9.1), with one the assistant waited for once more as it ended.

### 5.12 The Agent Client Protocol

`GET /acp`, upgraded to a websocket, is the harness as an agent of the Agent Client Protocol, version 2. What each of the protocol's messages is here, and what stands in
`_meta` for a surface of ours, is `kgsm-docs/systems/assistant/acp.md`. The agent is the request's `X-Assistant-Agent`, as on every route.

- **What is binary is the opener's own word,** an `AcpOpening`: `{ subject, displayName, surface, timeZone?, source?, mayDraw, mayManageKnowledge, watches, folder? }`. The first message
  is one, and a connection that begins with anything else, or names nobody, is closed (`1008`).
- **What is text is the client's,** one JSON-RPC message each. An opener passes a client's messages on as text whatever they came as, so no client can say whose it is.
- **Said again, an opening replaces what stood** from the client's next message on: the time zone, the source of an answer (§6.2), whether they may draw and manage the
  knowledge, whether they are there. Whose the connection is and which kind of client it has are decided by the first.
- **`surface`** is a page or program of ours. It reads a conversation's history from the routes above and is told a turn whole. Any other client is told what the protocol says
  alone, has the history replayed when it asks, and sees a conversation it opened in no folder under `folder`.
- **`watches`** says that the connection stands whether or not the person is there: an app's does, and so does one the front keeps for a page that is gone and may come back. They are
  then owed a notice when an answer ends (§7), which an open connection of a surface otherwise stands in for. It is said again as the page comes and goes.
- **A client that closes its side** is still sent what was written to it, and then the harness closes. No turn stops with a connection. A client that leaves 64 MB unread is
  closed, as is every connection when the harness stops, and it opens another.

A host that embeds the harness has the same agent through `LocalHarness.OpenAcp` (`docs/native-interface.md`, "The Agent Client Protocol").

### 6.1 Changes

A reversible tool makes a change at once and returns it with what the person is shown and how to reverse it:
`kind: "change"`, the `edits` as a diff (`[{ path, before, after, startLine? }]`, each text at most 256 KB), the words
a surface shows (`verb`, `subject`, `target`, `summary`) and a `payload`, the call that undoes it, which the server's result names. The harness keeps it with the
conversation, beside the call that made the change, and never shows it to the model or to a surface. A change never
expires.

```json
{ "handle": "<32 hex>", "kind": "change", "verb": "start", "subject": "Ketchup", "target": "Ketchup",
  "summary": "Started the Ketchup server.", "expiresAt": "9999-12-31T23:59:59.9999999+00:00", "payload": { } }
```

`handle` names the change. A result that sets `isError` makes no change, and a descriptor of another kind, with no
`handle`, `verb` or `subject`, or from a tool that is not `reversible`, is refused and the call fails.

What the harness does with a descriptor:

- Stores it with the turn's recorded call, so the transcript shows the change (`confirmation` on the history
  tool, §9). The history leaves `payload` out.
- Serves a conversation's undecided changes, payloads included, oldest first, at
  `GET /people/{subject}/conversations/{id}/changes` (`{ changes: [{ tool, conversationId, confirmation }] }`).
  A branch's list includes the undecided ones it inherits, and `conversationId` names the conversation that holds
  each, which is the id a decision on it is addressed to (§9.5).
- Sends `tool.confirmation` on the turn's stream right after the call's `tool.success`, and
  `confirmation.pending` on the person's event stream (§9.1), so surfaces that are not on the turn see it. The front
  leaves `payload` out of both.

**The person decides.** `POST /people/{subject}/conversations/{id}/confirmations/{handle}` takes
`{ "decision": "keep" | "undo" }` and answers the `ConfirmationResolution`, `{ status, result?, at }`:

- `keep` records that the person kept it: `status` is `kept`.
- `undo` runs the change's undo call on the agent's server, as the person who decides, with the headers the agent's
  configuration gives at that moment (a call its header source refuses fails). `status` is `undone` when it
  reversed the change, or `failed` when it could not (the undo touched nothing); `result` is what the person is told.
  The call runs to its end whether or not the caller waits.
- A handle the person's conversation holds no change under is `404 confirmation-unknown`; a change that was decided
  already is `409 confirmation-handled`; another person's change is `403 confirmation-foreign` and stays standing. A
  decision other than `keep` or `undo` and no `status` is `400 bad-request`.

The history then shows `resolution: { status, result?, at }` on the call's `confirmation`, the latest ending
standing, and the person's event stream carries `confirmation.resolved`. The record is matched to the call by
handle when the history is read, so a change may end while the turn that made it is still running. Recording an
ending is not activity in the conversation: it does not move the conversation up the list. The model's next turn is
told what the person undid since its last reply (§4).

**An in-process host's change.** The same route takes `{ status, result? }` instead of `decision`, with `status`
`kept`, `undone` or `failed`, to record an ending the host brought about itself, since a change of an agent with no
server is undone by the app that made it; `204`, and an unrecognised `status` is `400`. A `decision: "undo"` on such
a change is `400 bad-request`.

### 6.2 Permission

After OpenCode (kgsm-docs decisions 0110 and 0114). A rule is `{ permission, pattern, action }`: a permission
(by convention a tool's name) and a pattern of what it acts on, each a wildcard (`*` any run of characters, `?`
one, ordinal), and `allow`, `ask` or `deny`. The sets a call is evaluated against, in order: the profile's
`permissions`, the person's saved approvals under the agent, on a turn nobody started the profile's `unattended`
set, and last the conversation's own rules. For each pattern of a request a deny
rule that matches, in any set, denies first; otherwise the last matching rule decides, and none asks. One pattern
denied denies the request, every pattern allowed allows it, and anything else asks.

A turn a person's message starts is attended, and keeps their rules after they leave. A turn nobody started (a
monitor's wake) is unattended until it ends, whoever opens the conversation meanwhile: its `turn.admitted`
and its history carry `unattended: true`, the `unattended` set applies, and what the sets leave to the person asks
them as any ask does, by push notification when nobody follows the turn.

A running call asks from inside its call, as an OpenCode tool calls `ctx.ask`: the agent's server answers the call with
an elicitation carrying `com.thekrystalship/permission` (`reference/assistant-mcp.md`), whose settings are:

```json
{ "permission": "server_action", "patterns": ["valheim"], "always": ["valheim"], "title": "Stop Valheim",
  "summary": "Stop the Valheim server.", "edits": [ ], "notification": true, "reasked": false }
```

`permission` absent is the call's tool; `always`, the patterns an `always` saves, absent is `patterns`, or `*`
when there are none; `notification` false says a push notification's buttons may not answer it (it offers Reject alone);
`reasked` is set by the server, true, when it puts an ask again because what the person was shown changed since they
answered it, and the harness copies it to the ask's `request`. The harness decides
(an in-process host asks with `tools.ask`, `PermissionAskPost`, and is answered `{ requestId, effect }`):

- `allow`: the call goes on.
- `deny`: the call stops; the model reads OpenCode's words, "The user has specified a
  rule which prevents you from using this specific tool call." with the deny rules that matched.
- `ask`: the person was asked. The harness sends `permission.asked` on the turn's stream and on the person's
  event stream, and the call waits, its timeout stopped, until the person answers. The call then goes on with
  `accept { reply }`, or ends with the rejection.

A call asks one thing at a time. While nobody follows the turn, the ask waits for the person; a person who has left
is told by the front's notification (`systems/notifications/`), whose Allow and Reject buttons answer it as they do.

The person answers with `POST /people/{subject}/turns/{turnId}/permissions/{requestId}` and
`{ reply, message?, source? }`, which the front sends for the person it signed in:

- `once` lets the call go on.
- `always` also saves an allow rule for each of the ask's `always` patterns, for that person under that agent,
  and answers `once` every other waiting ask of the person's turns that the rules now allow.
- `reject` refuses the call and every other ask the turn waits on. With a `message` the model reads OpenCode's
  "The user rejected permission to use this specific tool call with the following feedback: …" and the turn goes
  on; without one it reads "The user rejected permission to use this specific tool call." and the turn ends
  after the round.

`source` is the surface the answer was sent from, named as a person reads it: the site's application name, or
`a notification` for a button of a push notification. The sender names it, the harness records it trimmed and never infers
it, at most 64 characters (`400` past that), and it is absent on an answer that names none. The harness also records when
the answer arrived, `repliedAt`. Both are on the answer's `permission.replied` frames and on the history's `permission`.

It answers `204`; an ask the turn does not hold or that is another person's turn is `404 permission-unknown`,
an answered one `409 permission-replied`, and an unknown reply `400`. An ask still waiting when its turn ends is
rejected, and the person's event stream carries its `permission.replied` with `lapsed: true`. The recorded call keeps what was asked
and how it was answered as `permission` on the history tool (§9): `{ request, reply, message?, source?, repliedAt? }`.

`GET /people/{subject}/permissions` answers `{ rules, always?, approvals }`: the agent's `permissions` as declared, followed by the
harness's own `shell` rule on a host where each command asks; the commands that always ask (below); and
the person's saved approvals, newest first, each `{ id, permission, pattern, title, createdAt }`. Approvals are a log of
grants and removals per (agent, person, permission, pattern), the newest entry standing; an approval's `id` is derived
from its agent, permission and pattern, and granting a removed approval again stands under the same `id`.
`DELETE /people/{subject}/permissions/{id}` removes one (`204`, `404` when the person holds none of that id).

**A conversation's own rules.** A conversation offers to allow each permission the profile's defaults ask about under
a `title`, and every ask at once (permission `*`), for every turn of that conversation alone, attended or not; a deny
in any set still wins. They are settings of the conversation over the Agent Client Protocol (`allow:<permission>`, §5.12): the offered
permissions in the profile's order and then `*`. A permission the conversation does not offer is refused. A change is kept as an entry of the conversation, which its history
carries as a `rule` entry (§9), and the person's event stream carries `conversation.rules`. A rule allowed lets every waiting ask
of the person's turns that it now covers go on, as `once`. A call that only the conversation's rules allowed is
recorded with `permission.reply` `here`, and its `tool.success` or `tool.failed` carries `allowedHere: true`.

**Commands that always ask.** On a host with a shell, unless `Harness:Shell:Ask` is `none`, a command that meets one of the harness's own
rules asks the person every time: no approval, no rule and no conversation setting answers it, and only a deny goes before it. The ask's `request` carries `rule`,
one of `push`, `download`, `source`, `delete`, `disk`, `publish` and `unclear` (a command whose parts are only known when it runs, or that cannot be read to its end; never for what is so in a script it runs), an
empty `always`, what it would do as its `title` ("Push to origin", "Delete /etc"), and the whole command as its `summary`. One that meets several has the gravest as its `rule` and says each in its
`title`; `unclear` stands only alone. `always` in the list above holds each as
`{ rule, title, folder?, asks }`, and is absent where nothing asks. `folder`, on `push` alone, is the project's folder, where the person may switch the rule off:
`PUT /people/{subject}/permissions/always/push` with `{ "asks": false }` answers `204`, and from then on a push of that folder's own repository to a remote by its name asks as any command does. Any other
rule answers `400 bad-request` to that, and one this host has not `404`. The setting is the person's, under that agent. An ask of another tool under the
permission `shell`, one that begins `shell:`, or a pattern that takes them in, is denied and reaches nobody.

**Hidden values.** On a host with a shell, the harness's own keys, the environment variables `Harness:Shell:Secrets` names and the
values in the `.env` files under `Harness:Shell:Directory` are replaced by a mark, `[secret STRIPE_KEY]`, where a command's output, or what `read` and
`grep` find, comes in. The password or key inside such a value is hidden by itself too, as `[secret DATABASE_URL.password]`. A value under eight characters is left, and so is one that a `.env.example`,
`.sample`, `.template` or `.dist` shows under the same name in the last commit of the project's git, and one that is plainly no secret: a plain word, a name made of plain
words or a plain address whose variable has no word of a secret in its name, a value whose variable ends in a word such as `REGION`, `HOST` or `NAME` unless it looks random, an address of this machine, the name of a folder the project lies in. A value hidden once stays hidden until the harness ends, whatever the files say later. So every `text`, `tool.progress`, `edits` and history entry holds the mark and never the value. A `shell`, `write` or `edit` call whose
arguments hold a mark is not run and asks nobody: its `tool.failed` has `refused` true and the `outcome` `it holds a hidden value`.

**The web after a memory entry was read.** Once a conversation has read an entry of the person's memory whole (a
`recall` whose result opened the entry, `key <key>: `, in the running turn or in any turn the conversation records,
a branch's inherited ones included), or anything said in a past conversation (§10.5: a `search_conversations` that found something, or turns
the harness put beside a message), every `web_search` and `webfetch` call of it asks the person first, so a code or
a number read from the memory cannot leave in a query unseen. The ask is the harness's own, through the same engine:
permission `web_search` with the query as its pattern and the title `Search the web for "<query>"`, or `webfetch` with
the address as its pattern and the title `Open <address>`; `always` is the pattern. The rules decide it as they decide
any ask, so `always` saves an allow rule for that exact query or address (a `*` or `?` in it matching as a wildcard
does), and from then on that query or address goes without asking in every conversation of the person's under the
agent, while any other still asks. A conversation that has only searched the memory (a `recall` that listed entries)
or has not touched it asks nothing. The tools offered never change: the ask is in the call, not in the tool list.
A call refused this way sends nothing, and the model reads the rejection's words.

### 6.3 Loop guards

A turn runs until the model answers. What watches it is Hermes Agent's tool-call loop guard and, when the
profile sets one, a step limit; each ends in a result the model reads or in a reply, and none is a failure of
the turn.

- **The loop guard** (`LlmAgent:LoopGuard`). It counts, per turn, a call that fails again with the same
  arguments, one tool that fails whatever its arguments, and an idempotent call (a tool of class `read`,
  `search` or `fetch`) that answers the same again. A result that crosses a warning threshold ends with
  `[note: <guidance>]`: `ExactFailureWarnAfter` (2),
  `SameToolFailureWarnAfter` (2) and `NoProgressWarnAfter` (2). Three identical calls in a row with
  identical results, and a cycle of two to four such calls run three times, add a note to the result; a
  tool the profile declares `repeatable` is exempt. From the second identical result on, a result of 512
  characters or more is replaced in what the model reads by a reference to the first. A call the schema
  rejects counts as a failure; a call the person rejected, or a result marked `refused`, does not; a successful call of a `write` or
  `reversible` tool makes the next retry of every failed call a new experiment.
- **Hard stops** (`LlmAgent:LoopGuard:HardStop`, off, and on for a turn nobody follows: no surface reads its stream
  and no surface of its person reads their event stream, §7): the guard refuses a call that failed
  `ExactFailureBlockAfter` (5) times unchanged or answered the same `NoProgressBlockAfter` (5) times, and
  ends the turn after a round in which it refused one, in which a streak or cycle of identical calls reached
  five, or in which one tool failed `SameToolFailureHaltAfter` (8) times, unless the profile declares it
  `failureTolerant`. The turn then ends with no further request on the fixed reply "I stopped retrying
  because I kept running <tool> <count> times without making progress…", recorded as `capHit`.
  With hard stops off, the same two calls are not run either: the result says so, and the model is asked once more with its
  tools disabled.
- **The step limit.** A profile's `steps` caps the requests of a turn. The last one keeps the tools, is sent
  with `tool_choice: none` and ends on `LlmAgent:MaxStepsNote`; its text is the reply, or
  `LlmAgent:MaxStepsReply` when it writes none, recorded as `capHit`. With `budgetWarningRatio`, the newest
  tool result at that share of the steps ends with `LlmAgent:BudgetWarningNote`, once a turn. A round whose every
  call repeated one the conversation already holds, which the tool answered without doing anything (`skill` of
  a skill already loaded), is not counted, twice a turn at most.
- **A sub-agent's parent is told of either** (§5.10): the turn's end carries which limit it met inside the harness, whatever
  its `outcome`, so a turn a surface follows, which the guard closes and the model then answers as `ok`, is reported as part
  of the work too.
- **A step cut off at its token limit.** A step that stops on `finish_reason: length` stands as written and
  is followed by `LlmAgent:OutputLimitNote`; the reply is the text of every such step and the one that
  finished. A third in a row fails the turn (`LlmAgent:OutputLimitContinuations`, 2).
- **A step the window cut off.** LiteRT-LM ends a reply at the window's end, and at a step's length, as it ends any other; its
  own token counts say which it was. What was written stands, room is made as for a refused request, and the step goes on as one
  cut at its token limit does. When no room can be made, or a third step in a row fills the window, the turn ends as `capHit`
  with the reply as far as it goes and `LlmAgent:WindowFullNote` under it.
- **A message the window has no room for.** A request the backend refuses twice ends the turn as `error`, with one sentence
  for the person: that the message is too long and is to be sent in parts, when a new conversation would not hold it either, or
  that the conversation no longer fits. Its message is replayed as its first 600 characters and a line saying how long it was,
  so the next message is answered.
- **A step's length.** Each model step may write at most `Llm:Context:StepFraction` of the window (25 percent by default).
- **A step that loops instead of answering.** gemma4 can fail after tool results by reopening an empty
  thought channel until the step's cap. llama-server's reasoning parser holds that output back, so the
  stream that began goes silent: a step that sends nothing for `Llm:LlamaCpp:HeldOutputSeconds` (12) once
  its stream has begun is ended there. A step whose streamed reasoning becomes one piece of at most 64
  characters repeated 12 times or more, over 320 characters or more (`RepetitionWatch`), is stopped too.
  Either reads as a step that wrote nothing, so after tool results the turn is asked once more.
- **The stop gates**, Hermes Agent's, run when the model stops calling tools and writes a reply, in this order.
  A gate that fires keeps the reply in what the model reads, sends its note as a user message and the turn goes
  on. The reply it stopped on stays on screen and in the record as the start of the turn's reply, followed by a
  blank line (streamed as a `text.delta`) and what the model writes next; it is the whole reply should the turn
  then reach its step limit (recorded as `capHit`, with no closing request).
  1. **The todo list**: an item `pending` or `in_progress` sends the model back with `LlmAgent:TodoStopNote`,
     listing them, at most `LlmAgent:TodoStopNudges` (2) times a turn. It stands down while a sub-agent of the conversation
     works or its report waits (§5.10): the open items are for the turn that tells the reports, which is held to them once
     nothing more is to come. A command in the background does not stand it down, since a server may run for good.
     The note says that the reply is already on the person's screen: an item it finished is only marked, what is written
     next goes on from it, and a turn that marks its list and writes nothing more ends on that reply. There a step that is
     silent for 3 seconds once its stream has begun is that end, where `Llm:LlamaCpp:HeldOutputSeconds` holds for every other.
  2. **The reply review** (§3.1).
- **A reply that fails review** is sent back, at most twice a turn (§3.1).
- **Nothing written after tool results.** A step that ends the turn with no text, right after tool
  results and with no reply before it that a gate sent on, is followed by one more, with `LlmAgent:EmptyAfterToolsNote` in `<reply-review>`: answer from
  those results or make the call still needed. A turn that then writes nothing again, right away or after
  the calls it made, is asked once more with the same note and `tool_choice: none`. An empty reply to the
  person's own message, or one after both, ends the turn recorded as `empty`. When a `write` or `reversible` call of
  the turn succeeded, the reply is `LlmAgent:EmptyAfterToldChangeReply`, which says what was done in the first line of
  each such call's result; when one of those lines is empty, over 240 characters or opens as data or markup, it is
  `LlmAgent:EmptyAfterChangeReply`, which points the person at the calls shown. With no such call it is
  `LlmAgent:EmptyReplyReply`.

## 7 · Cancellation and disconnects

- `DELETE /turns/{turnId}` cancels the turn. The stream ends with `turn.error { code: "cancelled" }`,
  and any call the turn was waiting on is closed. Deleting a finished turn is `204`.
- A model request the harness gives up on, cancelled, gone silent past `Llm:IdleTimeout` or past its
  timeout, has its connection closed, and the model server stops generating for it, so a slot is never
  kept busy for a turn nobody is waiting on.
- A turn runs to its end whether or not a stream is attached: a reader leaving detaches it and nothing more, and a
  reader may come back at any point and read the turn from where it left. Only `DELETE /turns/{turnId}` and the
  harness shutting down stop a turn early; a turn the harness stops after it wrote steps stays unfinished and can be
  resumed (§5.6).
- A turn is followed while a surface reads its stream or one of its person's surfaces reads their event stream
  (§9.1). While nobody does, the loop guard's hard stops apply (§6.3) and a reply is not read aloud. The front reads
  each signed-in person's event stream to tell them what happens while they are away, so a person it follows
  counts as one whose event stream is read.

### 7.1 · Work the harness drives

The harness starts the work its conversations hold itself, as the person, for every agent with a server. It looks when
a conversation's work changes, when a person's access is back (§3.3), when reports have waited their ten minutes (§5.10),
and every `Assistant:WorkInterval`:

- **A queued message whose turn is due** (§5.7): the oldest of each conversation no turn takes input on and that
  holds no unfinished turn to resume first. The harness opens its turn as the person, with `inputId`; one turn per
  queued message, in the order they came.
- **Reports** (§5.10, §5.11) are due together and open one turn. The `inputId` of any of them starts it, `source` lists them
  all, and a sub-agent's are not listed as due while they wait for the others.
- **A monitor's wake** (§5.8) is a queued input that carries `source`, and its turn is opened the same way, unattended.
- **An input nobody started** (`source` without `attended: true`) waits while the model is lent, and the harness looks again when
  it is back. A person's message queued behind it does not wait.
- **An unfinished turn** (§5.6): a conversation whose newest turn is an unfinished one, that
  nothing runs on and is not hidden, oldest first. The harness resumes it with
  `resume: true`, as the person.

A person the agent's header source refuses lastingly has nothing started for them. What waits for them stays,
nothing is recorded, and everything goes on, late, when the source says their access is back. The monitors run beside
this in a driver of their own (§5.8). An app that embeds the harness reads the same lists with the
native interface's `work` and starts the work itself.

## 8 · Completion

`POST /complete` serves the front's own model needs, so its prompts stay inside the harness's slot budget:

```json
{ "profileHash": "", "subject": "", "messages": [ { "role": "system", "content": "..." }, { "role": "user", "content": "..." } ],
  "maxTokens": 256, "temperature": 0.2 }
```

`role` is `system`, `user` or `assistant`. `profileHash` names one of the agent's profiles, or is blank for its current one. `subject` names the person the completion is for, when it is for one; the front's own needs name none. The request runs with no tools on
the profile's prompt family and answers `{ "text": "...", "usage": { ... } }`. An unknown hash is `409 profile-unknown`; a backend
that cannot answer is `503 backend-unavailable`.

## 9 · Conversations

The front relays these to the people it signs in. The person is the `subject` in the path, the agent is the
request's `X-Assistant-Agent`, and a conversation belongs to both: an id in a path reaches only a conversation of
that agent and person.

| Route | Body → answer |
|---|---|
| `GET /people/{subject}/conversations` | → `{ conversations: [ConversationInfo] }`, most recently active first |
| `POST /people/{subject}/conversations` | `{ conversationId? }` → `ConversationInfo`; `201` when created, `200` when the person already had it. Without an id the harness mints one |
| `GET /people/{subject}/conversations/{id}` | → `{ id, think, entries: [..] }`, oldest first. An id with no history is an empty list |
| `POST .../conversations/{id}/branches` | `{ conversationId?, throughRecordId? }` → `ConversationInfo`; `201` when created, `200` when the id already is that branch cut at the same turn (§9.5). `400` when `throughRecordId` is not a turn the conversation holds, or the id names another conversation; `404 not-found` for an unknown conversation |
| `POST .../conversations/{id}/turns/{recordId}/feedback` | `{ rating?: "up"\|"down", note? }` → `204`. No rating withdraws a verdict; a note is kept on `down` only. `404 not-found` when the turn is not in that person's conversation or one it inherits (§9.5) |
| `GET .../conversations/{id}/context` | → `{ countAvailable, lines: [{ key, tokens, count? }], tokens?, windowTokens, reserveTokens, freeTokens?, running, measured? }`. What is in the conversation's context window now, itemized. `lines` holds every key, in this order: `system-prompt`, `product-instructions`, `base-tools`, `product-tools` (the deferred ones included), `skills` (the catalog and the skills loaded), `memory`, `summary`, `messages`, `replies`, `tool-calls` (every tool round trip but a skill's, calls and results) and `images` (`count` is how many). Every line is counted by the model's own tokenizer over the prompt its chat template renders, template wrapping included, so the lines add up to `tokens`, the size of the request the model reads, which is what the context fitter decides from; the images are the backend's per-image cost. A backend that cannot count (`countAvailable` false) gives `lines` empty and no `tokens` or `freeTokens`. `running` says the figures are those of the request the conversation's running turn is working on, its tool results so far included; otherwise they are the request its next turn would open with, before that turn's own prompt. `reserveTokens` is the window's share kept for the reply, and `freeTokens` is the window less the reserve less `tokens`, never below 0. `measured` is the backend's own count of the latest request (`TurnUsage`), absent when it has counted none. `503 agent-unavailable` when the agent has served no definition yet |
| `POST .../conversations/{id}/warm` | → `202 { warming }`. Has the backend read the request the conversation's next turn opens with, everything but its new message, so the message is read alone when it is sent; a surface asks as the person starts to write. The reading runs on after the answer. `warming` is false when `Llm:Scheduler:WarmConversations` is off or a turn is running in the conversation. An id with no history reads a new conversation's opening: the system prompt, the tools and the preamble. It never stands ahead of a request: it waits for a busy slot only while no request waits there, and a request that comes for the slot drops it; a request that arrives while it runs waits for it and goes on from what it read. The harness also warms a conversation by itself once a turn the person started has ended, its memory review with it. `503 agent-unavailable` when the agent has served no definition yet |
| `POST .../conversations/{id}/compact` | `{ profileHash }` → `{ compacted, messagesCompacted, summary }`. Writes the summary on that profile's slot; `profileHash` is one of `GET /agents`' `profileHash` values, and blank is the agent's current profile. `409 profile-unknown` for a hash the harness does not hold, `503` when the model fails (the history is untouched) |

`GET .../conversations/{id}` answers `{ id, think, entries, branchedFrom?, branches, subagent?, subagents }` (§5.10).

A conversation is named and deleted over the Agent Client Protocol (§5.12). **A name** stands in place of the first message as the title, whatever is said after,
until a blank one takes it back; its white space is made single spaces, and it is cut to the length of a title. **A deletion** is answered once what the conversation
has going has ended: its turn, the messages and wakes that wait, its sub-agents, commands, monitors and memory review. For an agent with `EraseDeleted` it is then erased with its
files, its sub-agents and its monitors; the turns a fork of it holds stay out of the list until the last such fork goes. For any other it leaves the list, every turn stays
recorded, and a later turn in it brings it back.

`ConversationInfo` is `{ id, title, createdAt, lastActivityAt, turnCount, think, branchedFrom?, hidden, subagent?, subagentsWorking, subagentAsking }` (the last three are §5.10's), where `hidden` is true only on the native listing that includes hidden conversations (the HTTP listing leaves them out, so it answers false): `id` is the front's
own, `title` is the first prompt with words in it, shortened (`New chat` while there is none), and `think` is the switch the
next turn would use. A history entry is `{ kind: "turn"|"checkpoint"|"review"|"rule", createdAt, startedAt?, recordId,
conversationId?, turn?, edited?, checkpointSummary?, review?, rule?, feedback? }`, where `edited` is true on the first turn after a rewind that took back turns and differs from the first of them (§9.6), and absent otherwise, a `review` being what a memory review of the conversation remembered and forgot (§10.2), `{ remembered: [{ key, text, from? }], forgotten: [{ key, text, from? }] }`, with `recordId` 0 and `createdAt` the end of the review, where `recordId` is what `turn.final` reported and what feedback
names; a turn is `{ prompt, attachments: [AttachmentInfo], final?, think, thinking?, tools: [{ tool, callId?,
arguments, summary, card?, isError, refused, durationMs, hook?, confirmation?, permission?, questions? }], usage?, outcome, unattended?, source?, silent?, continues?, messageId?, memories, pastFound, past, steers, gates, hooks, resumes }`, where `memories` is what `memory.used` carried, `pastFound` what `past.found` and `past` what `turn.final` carried (§10.5); `steers` lists what the person steered into the turn (§5.7), `gates` the times a stop gate sent the reply back (`gate`, `open`, `after`, `at`, as `turn.gated` says them) and `resumes` the times it picked up after a restart (`after`, `at`) and `messageId` is the message id the turn was started with (§5; a resumed turn carries the id of the request that started it, and a turn no plugin request started has none), and `continues` the key of the turn a continuation carries on from (§5.6). `outcome` is `ok`, `error`, `capHit`, `cancelled`, `empty`, `interrupted` (cut off after it wrote steps, and ended by a message that could not be steered into it) or `unfinished` (steps and no end, §5.6; no `final`, and `recordId` 0). `confirmation` is the descriptor of
the change the call made, with its `resolution` once it ended (§6.1); `permission` is what the call asked the
person and how they answered, `{ request, reply, message?, source?, repliedAt? }` (§6.2), and `questions` is what an MCP tool put to the person in place of a result, `[{ question, header?, options: [{ label, description? }], multiple, custom }]` as its `question` frame carried it (§5.5), so a reloaded conversation draws the question card again. A record may hold a `confirmation` of a
kind this contract does not name, which a reader shows as ended.

A `rule` entry is a change of the conversation's own rules (§6.2): `{ kind: "rule", createdAt, rule: { permission, title, allowed } }`,
`allowed` false when the permission was taken back, `permission` `*` and an empty `title` for every ask. It is placed among
the turns by `createdAt`, has no `recordId` and no `turn`, and each change is an entry, whether or not it moved the state.

### 9.1 The person's event stream

`GET /people/{subject}/events` is a Server-Sent Events stream of the conversation-level changes of one
person under the calling agent, so the several surfaces of one person stay in step. It is written like a
turn's stream (§5), with the same `id:`/`seq`, `heartbeat` and `log.gap` rules, from the events after
`?after=<seq>` (or `Last-Event-ID`), and it has no terminal frame: it stays open until the reader leaves or the harness
stops. A harness that stops ends the response cleanly at once, with every event there is written, and the reader opens
another from the last `seq` it has, as after a stream that broke. A turn's stream is not ended: a stopping harness waits for
the turns whose streams are read, up to its host's shutdown timeout.

A reader is a surface of the person unless it sends `watch=1`, which says it only watches: the front keeps one such
reader open for every person it has signed in, to learn what they would be told of. A person is **followed** while a
surface reads their stream or one of their turns; a watching reader is not one. The loop guard's hard stops apply to a
turn nobody follows, and a reply nobody follows is not read aloud.

| Frame | Fields | Raised when |
|---|---|---|
| `turn.started` | `conversationId`, `turnId`, `prompt`, `startedBy`, `startedAt`, `queuedBehind?`, `unattended?`, `source?` | a turn of the person was opened (§9.2). `prompt` is the message as the model reads it, answers included; `queuedBehind` is the turn directly ahead when this one has to wait; `unattended` and `source` mark a monitor's wake (§5.8) |
| `turn.ended` | `conversationId`, `turnId`, `outcome`, `silent?`, `notifyAfter?` | a turn ended: `outcome` is `ok`, `error`, `cancelled` or `interrupted`; `silent` marks an unattended turn that replied `[SILENT]`, and `notifyAfter` holds its notification until the person's quiet hours end (§5.9). It is raised before the turn behind it begins |
| `inbox.updated` | `conversationId`, `inputs` | what a conversation's inbox holds changed: a message was held, switched, cancelled or delivered. `inputs` is the whole inbox, as `GET .../inbox` answers it (§5.7) |
| `conversation.started` | `conversationId`, `branchedFrom?` | a conversation was created (the start route, the branches route, the `new` command); a branch carries `branchedFrom` (§9.5) |
| `conversation.updated` | `conversationId`, `change` | the log grew or changed: `turn` (a turn was recorded; the title, count and activity time may have moved), `compacted`, `feedback`, `reviewed` (a memory review wrote something), `rewound` (the conversation was taken back to an earlier turn, §9.6), `named` (the person named it) |
| `conversation.deleted` | `conversationId` | a conversation was hidden |
| `conversation.switches` | `conversationId`, `think`, `mode?` | a switch was moved: where thinking now stands, and the mode, for an agent that has modes |
| `conversation.rules` | `conversationId`, `rules` | a conversation's own rules changed; `rules` is where they now stand (§6.2) |
| `monitors.updated` | `conversationId`, `monitors` | a conversation's monitors changed, looked, fired or ended (§5.8) |
| `shell.updated` | `conversationId`, `commands` | a command of the conversation began to last, went to the background or ended (§5.11) |
| `subagents.updated` | `conversationId`, `subagents` | one of a conversation's sub-agents started, took a step, asked, was answered, went idle or was stopped (§5.10); `conversationId` is the parent |
| `confirmation.pending` | `conversationId`, `confirmation` | a reversible tool made a change (§6.1) |
| `confirmation.resolved` | `conversationId`, `handle`, `resolution` | a change was kept or undone (§6.1) |
| `permission.asked` | `conversationId`, `turnId`, `request`, `notifyAfter?` | a call of one of the person's turns asks them (§6.2); `request` carries `reasked` when the ask is put again; `notifyAfter` holds its notification until the person's quiet hours end (§5.9) |
| `permission.replied` | `conversationId`, `turnId`, `requestId`, `reply`, `message?`, `source?`, `repliedAt?`, `lapsed?` | the ask was answered, or ended with its turn; `message` is what the person wrote with a rejection, `source` and `repliedAt` where and when the answer came from (§6.2), and `lapsed` is true when nobody answered and the turn's end rejected it |
| `notice.due` | `noticeId`, `kind`, `conversationId`, `turnId` | a notice the harness owes the person became due: it was made outside their quiet hours, or they ended (§9.7) |
| `voice.opened` | `session` | the person's voice session opened, or moved here (§12.1); `session` is a `VoiceSession` |
| `voice.closed` | `sessionId`, `conversationId`, `reason` | it ended: `reason` is `button`, `spoken`, `moved` or `gone` (§12.1) |
| `voice.heard` | `sessionId`, `conversationId`, `outcome` | an utterance was heard and what it became (§12.1); `outcome` is the `VoiceOutcome` without its `say`, so every open surface shows the exchange |

An event names what changed and carries no content beyond what a reader needs to decide what to read
again. Each person's log is kept in memory and bounded (`Harness:MaxPersonEvents`), and an idle one is
dropped after `Harness:LogRetention`. Its `seq` goes up by one from the time the log was begun, in milliseconds since 1970, so
a position from the log of a harness that has restarted is older than every number of the new one. A reader whose position
is older than the log holds, or newer than anything in it, is told once with `log.gap { firstSeq }` and replayed what is
held; it re-reads the conversation list. Nothing is promised for a reader that is not connected, so the
stream is an optimisation and a surface without it is correct, only slower to notice.

### 9.2 A running turn seen from another surface

A person's surfaces learn of each other's turns from the event stream (§9.1): `turn.started` when a turn
is opened and `turn.ended` when it ends, with `conversation.updated` between them once it is recorded. A
surface that opens later lists what has not ended and follows what it chooses.

| Route | Purpose |
|---|---|
| `GET /people/{subject}/turns` | the person's turns that have not ended, oldest first: `{ turns: [{ turnId, conversationId, prompt, startedBy, startedAt, state, queuedBehind? }] }`, `state` being `running` or `queued` |
| `GET /people/{subject}/turns/{turnId}/events?after=<seq>` | the turn's own stream (§5), replayed from the frames after `seq`, so a surface sees it frame by frame whenever it joined |

A turn is reached only through the person who opened it: a turn of another person, or of another agent,
answers `404 turn-unknown`, exactly as an unknown one does.

**A conversation runs one turn at a time** (§5). A message sent while a turn takes input is held in the conversation's
inbox (§5.7). A turn that opens while another is still ending on the conversation waits for it: its `turn.admitted`
frame names the turn directly ahead (`queuedBehind`) and counts those ahead (`ahead`), its `turn.started` event carries
`queuedBehind`, and the list shows it `queued`. It begins when the turn ahead ends, and the event stream says so by the
`turn.ended` of that turn. Cancelling a waiting turn ends it `cancelled` without it ever reaching the model.

### 9.3 Review across people

Four read-only routes let an agent's reviewers read the agent's whole corpus. Like every route they are
scoped to the request's agent, so one agent never reads another's. **The harness decides
nothing about who may review**: it answers whoever calls it, and the front puts its own check in front of its
relay of them: a person whose site token lists `<application>:assistant.review` for that agent's application, one
action per agent.

Conversations are addressed by the person's `subject` and the conversation id the front names, as everywhere
else; there is no separate handle. A conversation a person hid stays listed and readable in full, flagged
`hidden`. The query dates (`from`, inclusive; `until`, exclusive) are ISO 8601 and read as UTC when they
carry no offset.

| Route | Answer |
|---|---|
| `GET /review/people` | `{ people: [{ subject, displayName?, conversationCount, hiddenCount, turnCount, firstActivityAt, lastActivityAt }] }`, most recently active first |
| `GET /review/conversations?person=&from=&until=&deleted=&limit=&offset=` | `{ total, offset, conversations: [{ person, personDisplayName?, id, title, createdAt, lastActivityAt, turnCount, hidden, errorTurns, capHitTurns, emptyTurns, ratedUp, ratedDown }] }`, newest activity first. `person` is one subject; `from` and `until` bound `lastActivityAt`; `deleted` is `include` (the default), `only` or `exclude`; `limit` is 1 to 200 (50 by default). `total` counts the matches before paging |
| `GET /review/people/{subject}/conversations/{id}` | `{ person, personDisplayName?, id, title, hidden, createdAt, lastActivityAt, entries }` with `entries` in the shape of a person's own history (§9): every turn with its prompt, reasoning, tool calls and their results, changes and asks and how they ended, outcome, usage and verdict, and the compaction checkpoints. `404 not-found` when the agent has no such conversation |
| `GET /review/usage?from=&until=` | the agent's turns completed in the window (all of them without one), below |

A bad date, `deleted`, `limit` or `offset` is `400 bad-request`.

`GET /review/usage` answers `{ from?, until?, turns, people, conversations, outcomes, medianTurnMs?,
p95TurnMs?, tokens, feedback, tools, daily, feedbackNotes }`:

- `outcomes` is `{ ok, error, capHit, cancelled, empty }`.
- `tokens` is measured from the usage each turn records, which is its closing model request's: `{
  turnsWithUsage, promptTokens, responseTokens, cachedTokens, promptTokensWithCache, prefixReuse? }`.
  `prefixReuse` is `cachedTokens` over `promptTokensWithCache`, taken over the turns whose backend said
  how much it cached, and is absent when none did. A turn with no usage is in none of these figures.
- `feedback` is `{ rated, up, down, satisfaction? }` over the turns whose verdict stands.
- `tools` lists `{ tool, calls, failed, medianMs?, maxMs? }`, most called first; `daily` is `{ date, turns }`
  per UTC day; `feedbackNotes` is the latest fifty notes left with thumbs-downs, each `{ person,
  conversationId, recordId, note, prompt, at }`.
- A figure that was not measured is absent, never zero.

### 9.4 Attachments

A person attaches pictures, text files and documents (PDFs) to a message. The front uploads each one first, with the
person's subject in the path and the file's name as `name`, the body being the file itself; the upload
answers `AttachmentInfo`, `{ id, kind, name, mimeType, size }`, and the turn names the ids (§5).

**What an upload is taken as is what its bytes are**, never its name or the request's content type:

- **A picture** is a PNG or a JPEG, the two the model server decodes; a surface converts anything else
  first. One larger than `maxImageBytes` or with more pixels than `maxImagePixels` is refused. What a
  camera or an editor writes beside the picture is taken out (EXIF, XMP and the other application
  segments and comments of a JPEG, keeping its colour profile and Adobe marker; the text, time and EXIF
  chunks of a PNG); the picture itself is kept byte for byte.
- **A text file** is UTF-8 with no NUL byte, kept without a byte-order mark. One longer than
  `maxTextBytes`, or one that comes to more than `maxTextTokens`, is refused with how to make it fit:
  the last lines of a log, the lines around an error, one stretch of time, one section of a config.
- **A document** is a PDF (`%PDF-` in its first kilobyte) that PdfPig opens, of up to `maxImageBytes`, kept byte
  for byte as `kind` `document` and `application/pdf`; one that is damaged or locked with a password is refused. Its
  text is read where it is used, with PdfPig's `ContentOrderTextExtractor` (one line per row): a message carries it as
  a text file is carried, a fenced block under the file's name, each page under a line `--- Page <n> ---`. The
  document shares `maxTextTokens` with the message's text files: in the order attached, each carries its first pages
  while they fit in what the text files leave, and when that is not all of them a line follows, `[Pages 1-<k> of <n>
  are shown; the rest did not fit in this message. All of its text is in /conversation/attachments.]`. A document is
  never refused for its length. How many pages a message carried is kept on the turn's record of the attachment
  (`pages`), so a replayed turn shows what it showed. A PDF with no text layer, a scan, is taken: the
  harness renders no page, but takes out the picture the scanner put on it. A message shows the first three pages as pictures, when the model reads them,
  under a line that names the scan. A PDF with neither text nor pictures that can be taken out is named as one that cannot be read.
- Anything else is refused: not a picture the model reads, a PDF, nor text.

A refusal is `400 attachment-refused` (`413` for a body larger than any file an upload takes) whose
`message` is written for the person. A picture is taken whatever the model reads: a turn that names one is refused
when the model reads none, and a memory entry keeps one (§10).

`GET /attachments/limits` answers `AttachmentLimits`: `{ images, imageTypes, maxImages, maxImageBytes,
maxImagePixels, imageTokens, maxTextTokens, maxTextBytes, documentTypes, maxDocumentBytes }` (`Harness:Attachments`).
`images` and `imageTokens` are what the model server says now; with no images, `maxImages` is 0 and `imageTypes`
empty. `documentTypes` is `application/pdf`, and `maxDocumentBytes` is `maxImageBytes`.

An attachment is read back by `GET /people/{subject}/conversations/{id}/attachments/{attachmentId}`, as
its bytes with their type, for the person whose upload it was, in the conversation a turn of which named
it and in any branch made from that conversation (§9.5); the review route of the same shape (§9.3) reads
it in any conversation under review. Anything else is `404 not-found`. A turn of a branch may name an
attachment of a conversation it is made from, the way an edited or retried message names the original's;
the attachment stays tied to that conversation. An attachment lasts as long as the turn that carried it: a hidden conversation keeps
its turns, and so its attachments. An upload no turn named is removed after
`Harness:Attachments:UnusedRetention` (an hour). They are kept in the conversation database.

### 9.5 Branches

A branch is an ordinary conversation of the person with one more fact: the conversation it came from and
the last turn it keeps (its **cut**). A person forks a conversation at a message by branching it there and sending
whatever they send next to the branch as an ordinary turn; the original stays as it was. Edit and Retry take the
conversation itself back instead (§9.6).

`POST /people/{subject}/conversations/{id}/branches` takes `{ conversationId?, throughRecordId? }`.
`throughRecordId` is the `recordId` of the last turn the branch keeps, one the conversation holds, its own
or inherited; absent keeps nothing. A branch id the harness mints when none is given. The answer is the
branch as a `ConversationInfo`, and `conversation.started` carries its `branchedFrom`.

`branchedFrom` is `{ conversationId, title, deleted, throughRecordId? }`: the parent, its title, and the
cut. When the parent is deleted `conversationId` and `title` are empty and `deleted` is `true`. A
conversation's history carries it as well, and carries `branches`, `[{ conversationId, title,
throughRecordId? }]`: its own branches that are not deleted, oldest first, each with the turn of this
conversation it keeps.

- **Entries are read, never copied.** A branch's history is its parent's entries through the cut, read
  through the parent's own cut when the parent is a branch, and then the branch's own. Each turn is
  stored once, so the stats and the review count it once. An inherited entry carries `conversationId`,
  the conversation that holds it; an entry of the branch's own carries none.
- **A branch lists once it holds a turn of its own,** under its own first prompt as its title.
- **What the model replays follows the cut.** A checkpoint of the parent at or before the cut applies to
  the branch; one after it does not.
- **An inherited record keeps its home.** Feedback on an inherited answer and a decision on an inherited
  change are recorded under the conversation that made it, and read the same from every conversation that
  holds it. The changes route gives each held change the `conversationId` of its home.
- **Deleting is unchanged.** A hidden original keeps its turns, so its branches still read them, and
  deleting a branch leaves its original as it is.
- **Memory is not branched.** It is the person's, and a branch reads it as it stands.

### 9.6 Rewinds

A rewind takes a conversation back to one of its turns in place: what came after the cut stops reading, and the
conversation goes on from the cut. It is the other half of an edit or a retry; the branch (§9.5) is the fork.

A rewind is part of a turn request (`rewindThrough`, §5): the `recordId` of the last turn the conversation keeps, or `0`
to keep none. The harness checks that the conversation shows that turn (its own, or one it inherits through a branch's
cut; not one an earlier rewind took back), else answers `400 rewind-unknown` having changed nothing. It admits the turn,
stops every turn running or waiting on the conversation ahead of it (as `DELETE /turns/{turnId}` does, with the turn's
sub-agents), and, as the new turn begins, once the stopped turns have written their ends, records a `rewound` entry
`{ throughRecordId }` in the conversation's log. A request that is refused at admission leaves no rewind behind, and a
turn cancelled before it begins writes none. The `conversation.updated` event of `change: "rewound"` tells the
person's other surfaces.

- **Reads follow the rewind.** The history (`GET .../conversations/{id}`), the replay and the model's context skip every
  turn, step and checkpoint of the conversation whose record is after the cut and was written before the `rewound` entry.
  A checkpoint after the cut stops applying, so the replay window is the latest checkpoint the conversation still shows.
  Several rewinds compose: each takes back what lies between its cut and itself. A rewind to a turn the conversation
  inherits (§9.5) reads the original only through that turn; a rewind of the original after a branch was made does not
  change the branch.
- **Kept, not deleted.** Rewound turns stay in the store: the stats, the review across people (§9.3), the corpus and a
  verdict on one keep them, and a verdict or a decision on a call is read wherever it was recorded. Bookkeeping about the
  conversation (monitors, sub-agents, rules, memory reviews, the endings of changes) is not what was
  said, and a rewind does not touch it.
- **The edited message.** The first turn after a rewind that took back turns carries `edited: true` in its history entry
  when its prompt or its attachments differ from the first turn the rewind took back, the message it replaces. A turn that
  sends that message again unchanged is a retry and carries none.
- **The title** is the first prompt with words in it of the first turn the conversation shows.
- **The review counts only what shows.** A turn a rewind took back does not count toward `MemoryReviewEvery` (§10.2).
- **Nothing in the world is rewound.** What a taken-back turn did (a change made or kept, a proposal confirmed, a
  monitor that stands, a sub-agent) stays as it is. The model reads it on the first turn after
  the rewind (§4); a surface that warns the person computes the same list from the history it reads: each call of a
  turn carries its `confirmation`, and the card of a monitor or sub-agent made in a turn
  (`MonitorInfo`, `SubagentInfo`) is on that turn's `tools`, with `createdAt` and the
  standing state a reader checks against `.../monitors` and the history's `subagents`.

### 9.7 What the harness owes a person

The harness keeps a notice for each ask that waits on a person, for each end of a turn that has something to say (not
`[SILENT]`, not `cancelled`, not a sub-agent's), and for each reminder of a memory entry the person asked for (§10). A
turn nobody started always leaves one; a turn a person started leaves one only when no surface of theirs reads their
event stream (§9.1) as it ends. The harness tells nothing itself: a deliverer (the front, or an app that embeds the
harness) reads what is due, tells the person its own way, and records each notice told. A deliverer leaves a kind it does
not know to one that does.

A notice is `{ id, agent, subject, kind, conversationId, turnId, request?, outcome?, reminder?, createdAt, notBefore? }`.
`kind` is `ask` (`id` is the ask's request id, `request` is the ask as `permission.asked` carries it), `turn-ended` (`id`
is the turn's id, `outcome` is `turn.ended`'s) or `reminder` (`id` is the harness's own, `conversationId` and `turnId` are
empty, and `reminder` is `{ key, summary, day }`: the entry's key, its summary and its day, `yyyy-MM-dd`). `notBefore` is
the end of the person's quiet hours for what came inside them (§5.9), and a reminder's time; a notice is **due** once it
has passed. A notice stands until it is told, or settled:

- an ask is settled when it is answered, or lapses with its turn, or the harness starts (the turns that put asks to the
  person end with the process);
- an ask or an end is settled when the person opens its conversation: a read of its history
  (`GET .../conversations/{id}`), or a message they send into it, as a turn or held in its inbox;
- a reminder is settled when its entry's last day changes (a new reminder follows the new day), or when the entry is ended
  today. Forgetting the entry removes its reminders, those already told included, since each holds the entry's line.

| Route | Body → answer |
|---|---|
| `GET /people/{subject}/notices` | → `{ notices }`: the person's notices under the agent that are due, neither told nor settled, oldest first |
| `PUT /people/{subject}/notices/{noticeId}/told` | → `204`. Records the notice told; recording it again changes nothing. `404 not-found` when the person has no such notice under the agent |

The person's event stream says when a notice becomes due with `notice.due` (§9.1): at once for a notice made outside quiet
hours, and when `notBefore` passes for one held. The harness's clock looks at least once a minute. The log is in memory and
the notices are not: a deliverer reads `GET .../notices` when it starts to follow a person, whenever the stream says
`notice.due` or `log.gap`, and on a timer for what it could not tell or record. A deliverer whose person is at the chat when a notice is due records it told without telling them. Delivery is at least once: a deliverer that told a notice and stopped
before recording it tells it again. The store keeps told and settled notices for thirty days.

## 10 · Memory

Memory is one set per person and agent: an agent reads and writes only the lines its own id wrote. It is keyed by
the subject, and every memory records the agent that made it. The person's profile (§10.1), whose core fields every
agent reads, is the one thing shared.

| Route | Body → answer |
|---|---|
| `GET /people/{subject}/memories` | → `{ memories: [MemoryEntry] }`, most recently written first |
| `PUT /people/{subject}/memories/{key}` | `{ summary, body?, until?, always?, attachments?, private?, sealedBody?, sealedFiles? }` → `MemoryEntry`. Writing a key again replaces it |
| `GET /people/{subject}/memories/{key}/files/{fileId}` | → the file's bytes with their type; `404` when the entry holds no such file |
| `POST /people/{subject}/memories/{key}/read` | → `MemoryEntry`, its pictures read: `400` when the model reads no pictures, `503` when the model could not answer |
| `POST /people/{subject}/memories/{key}/proposal` | `{ accept, day? }` → `MemoryEntry`, the day its reading proposed answered, kept until `day` (`yyyy-MM-dd`, today or later) when the person chose another: `400` when it proposes none, or the day has passed |
| `POST /people/{subject}/memories/{key}/end` | → `MemoryEntry`, ended today in the person's zone ("done with it"): its last day is today, its proposal is answered, and the reminder it was owed is settled |
| `DELETE /people/{subject}/memories/{key}` | → `204`, also when there was nothing to forget |
| `GET /memories/limits` | → `{ maxSummaryLength }` |

The memory is everything the assistant knows of a person because it was told, saved or handed something: the lines the
model saves with `remember` and the entries the person writes or shares through this route. Memory is one set per
person and agent: the store files an entry under the person, the agent and its key, an agent neither reads nor counts
nor knows of another's entries, and two agents may hold the same key. The person's profile (§10.1) is theirs to set and
the model only reads it.

`MemoryEntry` is `{ key, summary, body, until?, expired, always, files, read, proposedDay?, writtenAt, source, plugin, from?, conversation?, pastMayHold?, private }`:

- `summary` is the entry's one line, at most `Memory:MaxSummaryLength` characters; `body` is the whole of what is kept,
  of any length. Nothing caps how many entries a person holds.
- `always` says every turn reads the entry in the `<memory>` block (§4); an entry that is not is found by `recall` when
  a request needs it. A line `remember` saves is one every turn reads, as is a write that leaves `always` out; what a
  person shares is written with `always: false`.
- `until` is the entry's last day, `yyyy-MM-dd`; past it the entry is `expired`. An expired entry is never removed: it
  leaves the block and reads as expired in `recall`. `expired` in a listing is reckoned in UTC; the block and `recall`
  reckon it in the turn's zone.
- `files` are the files kept with the entry, each `{ id, kind, name, mimeType, size }`, `kind` being `image`, `text` or
  `document`. A write's `attachments` names the person's own uploads (§9.4) to keep with the entry, in place of the
  files it had; left out, the entry keeps its files, and an empty list removes them. An upload that is not the person's
  is `400 bad-request`. The bytes are copied into the memory, so the upload itself expires unused as any does.
- **A document's text goes into the body.** A write that keeps a document keeps the PDF as a file and puts its text
  (§9.4) into the body after any body the write gave, separated by a blank line: page by page, each page under a line
  `--- Page <n> ---`, and each document under a line naming its file when the write keeps more than one. A document whose
  text the body already holds adds it no second time, as when a private entry is written in clear again. A PDF with no
  text layer, a scan, adds nothing as it is written: its pages are pictures, and wait on a reading (`read` is false) as pictures do.
- `plugin` is the id of the agent that wrote it; `source` is `conversation` for a line the assistant saved and `person`
  for one written through this route; `from` is the message or result a line came from.
- **Reading an entry's pictures** (`POST .../read`) runs one request of the agent's model with the pictures attached and
  no tools, written to no conversation: the text they show, transcribed line by line, becomes the body, and the line the
  model marks `It is:` becomes the summary (the whole answer is the body when no line is marked). The request gives the
  day it is in the person's zone, and asks for a last line `Day: yyyy-mm-dd` when the pictures write the date of
  something that happens (a flight, a booking, an appointment, a ticket's end); a date written without its year is in
  the year ahead. `read` is false while an entry has pictures no reading has run on. When a reading runs is the host's
  to decide; the hash stays that of what was shared, so the same picture shared again is still found.
- **A day the reading finds is a proposal, never a write.** A last line `Day:` holding a `yyyy-MM-dd` date that is not
  before today in the person's zone, nor the entry's `until` already, stands on the entry as `proposedDay`; a line
  holding anything else is dropped, and a day already past proposes nothing. The person answers it with
  `POST .../proposal`: `{ accept: true }` sets `until` to the day, or to the `day` they chose instead;
  `{ accept: false }` leaves the entry as it was. Either answer clears `proposedDay`, as a rewrite of the entry or a
  later reading does.
- **A last day has a reminder.** Whatever sets an entry's `until` to a day still ahead in the person's zone (an accepted
  proposal, or the person's own write that changes it) makes a reminder, a notice of kind `reminder` (§9.7) due at 18:00
  in the person's zone the day before, or at once when that has passed; it replaces any the entry had. A day of today,
  a day past or no day has none, and settles any the entry had. `POST .../end` ends an entry today. A reminder runs no
  model and opens no conversation.
- **A host reads what was shared while its model is idle.** Every `Harness:MemoryReadInterval` (one minute; zero reads
  none), while no slot of the language model runs or queues a request, a hosted harness reads the entries that hold
  pictures and have not been read, newest first, one at a time, and warms the agent's prompt again after; a reading
  that fails waits an hour. An app in whose process the harness runs asks for each reading with `memories.read`.
- **The same thing shared again is not kept twice.** A write under a new key whose body and files hash the same as an
  entry's (SHA-256 over the body and each file's bytes) moves that entry to the top, dated now, and answers it; a line
  with no body and no files has no hash and is never taken for another.

A key is lowercased and reduced to letters, digits and single hyphens, so a key read from a listing addresses the row
it was shown; a key is the harness's own for a line the model saved. A write past the summary's bound, with no
summary, or with an `until` that is not a day is `400 bad-request` naming what is wrong.

Rewriting a key keeps what it said before in the store's log. **Forgetting erases**: every text the key was written
with leaves the log and the search index, its files are deleted, and the log keeps only that the key was forgotten,
and when. Every `recall` result that showed the entry, in every conversation of the person's under the agent, reads
"A memory entry stood here; the person has since had it forgotten." from then on, in the turn's record and in the
result recorded as the call answered; where the entry stood beside a message, it leaves without a word, from a turn that is
running as soon as that ends. Both name each entry they show by `key <key>: `, which is how it is found. Every
reminder of the entry is removed. The turns that hold what it said leave the search of the past conversations
(§10.5); `pastMayHold` is true on an entry whose turns the harness does not all know, and a surface says before the person
confirms that a past conversation may still hold it. A `remember`
or `forget` that changed the memory finishes with `card: { kind: "memory", action, key, summary }` on its
`tool.success` (`action` is `remembered` or `forgotten`), which the conversation's history keeps. `keep` finishes with the same card, its `action` `remembered` for a new
page and `added` for one that stood.

### Pages

A page is an entry the assistant adds to: one for each thing the person owns or was sent, found when needed (`always` is false), with no last day of its own.

- **What stands is never rewritten by `keep` or by a reading.** Each addition goes under `Added on <day>:`, with a line for a cover (`Covered until <day> (3 years
  after <day>).`) and one for each file (`Kept with it: <name>.`). A PDF's text follows under `Read from <name>:`. The person corrects a page through `PUT` as
  any entry, and it stays a page. An entry that was no page becomes one when something is added to it.
- **A picture, or a scan, is read as it is kept**, before the result, and otherwise by the host's next reading: transcribed under `Read from <name>:`, the title and
  the last day untouched. It is then asked `Harness:MemorySecondReadings` times for its model number, serial number, date and total alone. A value the
  transcription does not hold, and a number of four characters or more in the words kept with the file that it does not hold, is in doubt: it is marked
  `[UNSURE]` in those words, and a line `UNSURE:` under the reading says which. A value that came out one way once is not written there, only that it reads another
  way each time. `keep`'s result carries that line. The same second readings are made of a picture in any other entry, whose body gets the line.
- **Three things are refused once, and done when the call is made again**: keeping a file that came with a question that says nothing of keeping, a new page whose
  title holds, or is held by, the words of another's, and a file whose words share a day and an amount with a page. A file already held, byte for byte, is
  refused always.
- **The end of a cover is told the evening before** (a `reminder` notice, one for each day), and is no last day of the page. `POST .../end` on a page settles its
  reminders and leaves it.
- **`recall` reads a page whole** when its words match one page alone, or one page's title is what was asked. Its pictures are left out of the result, which says
  that `<key> pictures` shows them, the newest three, with the rest named.

The agent's knowledge (§10.3) is searched by `recall` as well, by words and by meaning over the passages of the agent's
documents: its matches follow the person's under "Reference notes of this assistant's knowledge match; open a document
whole with the read tool", each a passage's heading path with its document's path under `/knowledge`, and the passage, quoted, whole while
the result has room, else the words around the match. When nothing matches and the search by meaning did not run, the result says so,
since something saved in other words was then not looked for. A key is only
ever a saved entry's. `forget` refuses a draft's `kn-` key: "That is one of this assistant's reference notes, not
something saved for this person; it can't be forgotten here."

### Private entries

A private entry keeps its summary in clear and its text and files sealed by the device that wrote it, with a key only
that device holds; the harness stores the sealed bytes and never holds the key. Only a harness whose host seals keeps
one (`Harness:PrivateMemory`, set where an app carries the harness, `docs/native-interface.md`); the hosted harness
refuses `private: true` with `400 bad-request`, saying private entries are kept only where the person's device seals
them, since a key the server held would protect nothing from the server.

- **Writing one.** A write with `private: true` gives its text sealed in `sealedBody` and its files sealed in
  `sealedFiles`, each `{ name, mimeType, kind, bytes }` (`kind` and `mimeType` as the file was before it was sealed);
  `body` and `attachments` are refused beside it. Absent, `sealedBody` and `sealedFiles` keep what a private entry has
  sealed. A private entry is never `always`, has no hash (the same thing sealed again is two entries) and waits on no
  reading (`read` is true, and `.../read` is a `400`). Its write erases every earlier text of its key from the store's
  log, as forgetting does, and every `recall` result that showed it in clear reads "A memory entry stood here; the person
  has since made it private." from then on; where it stood beside a message, it leaves. A write without `private` opens the entry again: its sealed text and files
  give way to what the write gives, and with no `attachments` it keeps no file. `sealedBody` or `sealedFiles` without
  `private` is a `400`.
- **Listed**, a private entry has `private: true`, an empty `body`, and files whose bytes (`.../files/{fileId}`) are the
  sealed bytes.
- **In a turn**, it stands neither in `<memory>` nor in the search index's body: `recall` matches its summary alone and
  lists it as private. `recall` of its key asks the host to open it (the native interface's
  `calls.next`, `open: { key, summary }`), and the call waits, with no timeout, until the host answers or the
  turn ends. The host answers with the entry's text and pictures in clear, or that it stays closed: `declined` (the
  person refused or cancelled) or `away` (nobody could be asked). Opened, the result reads
  `key <key>: <summary> (private, opened by the person for this turn; saved <day>)` over the text, the pictures are
  attached for the turn, and the turn's later pages of it read what was opened without asking again. Left closed, the
  result says the entry stays closed and why, and an entry the person declined is not put to them again in that turn. A
  turn ending before an answer leaves it closed.
- **What a conversation holds after one was opened.** The clear text is never written back to the memory, and the
  pictures are never recorded. The `recall` result that showed the text is a result like any other: it stays in the
  conversation's record and in what the model reads on later turns (a later turn reopens nothing), until the entry is
  forgotten, which rewrites it as for any entry; a later write of the private entry leaves it as it is.
  From then on the conversation asks before `web_search` and `webfetch` (§6.2), and the memory review takes no line from
  that result (§10.2).

`recall` (§4) searches the summaries and bodies with SQLite's full-text search: each word of the query matches the
start of a word, accents are folded (`camion` finds `camión`), and nothing in it knows a language. A store written
before entries were searched is indexed when the harness first opens it, every line that stood becoming an entry
every turn reads; one written before memory was per agent is first moved, without dropping a row, so each key stands
under the agent that wrote the line that stood.

### 10.1 · The person's profile

Beside the memories, the harness keeps the person's **profile**: fixed, typed fields the person sets about
themselves through the chat's settings, which every turn reads in the `<person>` block and the model never
writes. It is keyed by the subject. The core fields are shared by every agent, and each entry records the agent that
wrote it.

**The fields** are declared, not written: the harness ships the base fields (their data,
`src/Harness.Core/Person/base-fields.json`) and an agent's definition adds its own (`personFields`). A field is
`{ key, label, type, group, question, options?, deviceOnly? }`. The types:

| Type | Holds |
|---|---|
| `text` | free text |
| `choice` | one of its `options`, written in the option's spelling whatever case it came in |
| `date` | `yyyy-MM-dd`, or `MM-dd` when the year is not known |
| `time` | `HH:mm` |
| `hours` | a span of the day, `HH:mm-HH:mm` |
| `place` | an address |
| `people`, `places`, `pets` | a list of entries, each `{ name, relation?, address?, kind?, birthday? }` with the details of its kind; a name is one entry |

An agent reads the base fields of the `core` group (what to call the person, their languages, time zone and how
they want answers), those of the groups its profile names in `personGroups`, then its own; another agent's own
fields it never sees. A field marked `deviceOnly` (every field of the `health` group) stays on the device that
holds it.

| Route | Body → answer |
|---|---|
| `GET /people/{subject}/profile` | → `PersonProfile`: `{ fields: [PersonField], facts: [PersonFact] }` |
| `PUT /people/{subject}/profile/{key}` | `{ value }` or `{ entries }`, which replace what the field held → `PersonFact` |
| `DELETE /people/{subject}/profile/{key}` | → `204`, also when it held nothing |

The fields are those of the agent's current profile. `PersonFact` is `{ key, value?, entries?,
writtenAt, plugin }`, `value` for a field of one value and `entries` for a list; a list written empty is cleared.
A key the agent does not read is `404 not-found`; a value in the wrong form is `400 bad-request` naming the
form.

### 10.2 · The memory review

Every `Harness:MemoryReviewEvery`th turn the person started in a conversation (default 10; 0 turns it off), once the turn's
answer is delivered and only when the turn ended with a reply, the harness asks the model in the background what the
conversation shows that is worth remembering. A turn nobody started (§5.8) neither counts nor is reviewed, and neither
does a turn a rewind took back (§9.6). The turns are
counted from the conversation's log, from its last review, so a restart loses no count.

The review is one more run on the conversation's own prompt family: the turn's system prompt, person block, tool catalog and
history, then the review prompt as the last message, so the slot's cached prefix serves it. It makes at most 16 model requests,
writes none of its messages to the conversation, and runs no compaction. The catalog is the turn's, unchanged; only `remember`
and `forget` run, and any other call answers "Memory review refused `<tool>`. Allowed here: remember and forget." The prompt
asks for what a message of the person or a tool result in the conversation shows, as facts and never as orders, never a one-off
request as a standing preference, and ends the review with "Nothing to save." when there is nothing.

`remember` and `forget` take an optional `quote` (the same in every request, so the catalog does not change): left out in
a turn the person is talking to, where a line records the turn's message as its source, and required in a review, where it
is a short exact quote (whitespace and case aside) from a message of the person or a tool result in the conversation, a
`recall` result that showed a private entry the person opened excepted. The
harness records the newest entry holding it as the line's source: `from: { kind: "message"|"result", at, recordId?, messageId?, title? }`; a
quote it cannot find is refused ("No message of the person and no tool result in this conversation holds ..."), and nothing is
written. A message of a turn nobody started is no message of the person's. A `forget` records the source that showed the line was
wrong, the same way. The review never writes the person's profile fields.

With each line a review takes out, the harness asks the model, in a request of its own in a slot nobody talks in, whether the person asked in the
conversation for that line to be forgotten. After a no the line was tidied away: it is gone from the memory, and what was said of it stays findable in
past conversations (§10.5). After anything else, no answer included, it counts as forgotten by the person.

A review is recorded in the conversation's log whether it wrote or not, which marks where the next count starts; one that
remembered or forgot something shows in the history as a `review` entry (§9.5) and in a `conversation.updated` event with
`change: "reviewed"`. A host may withhold a conversation (`IReviewableConversations`), as a sub-agent's is.

**What a new line makes untrue.** With `Harness:MemoryChanges` on (off by default), each line `remember` saves, in a turn or in a review, is held in the
background against the saved lines nearest to it, eight at most: those the search finds, then the newest. The model is asked, in a request of its own in a slot
nobody talks in, which of them are no longer true, and each it names gets the day before the new line's as its last day (`until`). An ended line is not erased:
it leaves the `<memory>` block, `recall` finds it and says that it has expired, and a `PUT` without `until` makes it stand again. Only a line that is one line
is asked about: no entry with a text, a file or a last day, no page, no private entry and none that is found only when needed. While no slot is free the question
waits, for seven days at most, and a restart goes on with it. `remember` saves anew a line whose last day has passed.

### 10.3 · The agent's knowledge

The agent's knowledge is what it knows for everyone it talks to: an index of directories of documents that belongs to the
agent rather than to a person, managed by the host's operators. Its unit is a **source**, a directory read by
tks-embedding's engine under the agent: the agent's own **folder** (id `folder`, the one place anything is written) and any
directory of the machine an operator added (read only, its id the engine's collection name). A source holds folders and
**documents**; a document is a file the engine reads (text, Markdown, code, a PDF's text, a picture through its
description) and is cut into passages on its headings. A source, a folder and a document carry **labels**, a `subject` and a
`kind` (the word a tool of the agent's asks its notes by in a result's `knowledge.about`, §6); a folder's labels reach its
documents and a document's own win. A document adapted from elsewhere carries an `attribution` (`title`, `address?`,
`licence?`, `credit?`). Removing a file or folder takes it out of the knowledge and leaves it on disk; putting it back reads
it again. Every write the harness makes goes under the agent's folder alone: a file is created new, and only a Markdown
document of the folder is replaced, in place.

A section the model writes with `write_knowledge` is a **draft**: kept and listed for the operators, found by no search and
embedded by none until confirmed. The drafts written together from one source are a **write-up**, confirmed as one piece
into one Markdown document of the agent's folder (each section a heading, its labels and attribution with it); a draft
taken out during review (`out`) is dropped at the confirm. A write-up has one source: the source a draft is given becomes
the source of every draft of its write-up. A draft's key is `kn-` and then letters, digits and hyphens, at most 64
characters, its text at most 300 words.

Every route is the operators' alone. The front lets only a person whose `assistant` token lists the models action call
one, reading included (`403 forbidden`), so a client learns whether the person is an operator by asking `GET /knowledge/agents`;
the front marks every knowledge request it sends with the header `X-Assistant-Operator`, whose value is the operator's subject (percent-encoded), and the harness refuses a request without it (`403 forbidden`, "Only the host's operators manage the assistant's knowledge."); the subject is who a page shows as having added a directory or taken a file out. The same action is the turn's `mayManageKnowledge`.

The **runner** keeps the knowledge read. A pass reconciles each of the agent's sources with what it holds now, embeds the passages that wait for a vector, and describes the pictures that wait for a description, one request to the image reader each (no tools, no conversation, at most `Harness:FileDescriptionTokens`), giving up for now after `Harness:KnowledgePictureFailures` failures in a row; an operator's description is never replaced by a reading. A host runs a pass every `Harness:KnowledgeReadInterval` (2 minutes by default; 0 runs none of its own) and soon after a page writes, removes, puts back, adds a directory or asks for a source to be read again, and describes pictures only while the language model has nothing running or queued. An app asks for each pass itself (`knowledge.run`, `docs/native-interface.md`). Writes into the agent's folder and a removal read the folder at once, so the answer shows the document.

### 10.4 · The knowledge's routes

The harness names a request's agent from the agent header, except `GET /knowledge/agents`, which is the harness's own and
needs none. The front relays every route as it is for the site's own agent, and as `/knowledge/agents/{agent}/…`, which it
sends to the harness as `/knowledge/…` with `{agent}` in the agent header, so an operator's view of every agent works on
any agent. Records are camelCase, absent fields omitted (`HarnessKnowledgeWire.cs` in the contract package); an error is a
`HarnessError` whose sentence a page shows as it is.

| Route | Body → answer |
|---|---|
| `GET /knowledge/agents` | → `{ agents: [{ agent, title, sources, documents, drafts }] }`, every agent of the host |
| `GET /knowledge` | → `{ agent, title, sources: [KnowledgeSource], drafts }`, the agent's folder first |
| `GET /knowledge/browse?path=` | → `{ path, parent?, entries: [{ name, path, files?, added }] }`: the machine's directories under `path` (default `/`), each marked when it is a source already or inside or above one |
| `POST /knowledge/directories` | `{ path, subject?, kind?, name? }` → `KnowledgeSource`; `name` is the source's id and the folder under `/knowledge` the model reads it at (1 to 48 of `a-z`, `0-9`, `.`, `-` and `_`, starting with a letter or a digit, never `folder` and never starting `dir-`), `dir-` and a hash of the path without one; `400` for a path that is not an absolute existing directory, `409` for one overlapping a source (the error names it) |
| `DELETE /knowledge/sources/{source}` | → `204`; `400` for the agent's folder, which is never removed |
| `POST /knowledge/sources/{source}/read` | `{ path? }` → `204`: reads the source again, or one file |
| `GET /knowledge/sources/{source}/entries?path=&offset=&limit=` | → `{ source, path, folders: [KnowledgeFolder], documents: [KnowledgeDocumentRow], removed: [KnowledgeRemoved], more }` |
| `GET /knowledge/sources/{source}/document?path=` | → `KnowledgeDocument` |
| `PUT /knowledge/sources/{source}/labels` | `{ path, subject?, kind? }` → `204`; `path` `""` is the source, absent keeps a label, empty clears it |
| `POST /knowledge/sources/{source}/remove` | `{ path }` → `204`: excludes the file or folder |
| `POST /knowledge/sources/{source}/put-back` | `{ path }` → `204` |
| `PUT /knowledge/sources/{source}/description` | `{ path, text }` → `204`: an operator's description of a picture or other file, at most 4,000 characters, which no reading replaces |
| `DELETE /knowledge/sources/{source}/description?path=` | → `204` |
| `POST /knowledge/folder/folders` | `{ path }` → `204`; `409` when taken |
| `POST /knowledge/folder/documents` | `{ path, text }` (Markdown) → `KnowledgeDocumentRow`; `409` when taken |
| `PUT /knowledge/folder/documents` | `{ path, text }` → `KnowledgeDocumentRow`; `400` for a file that is not Markdown |
| `POST /knowledge/folder/upload?folder=&name=` | the file's bytes (`application/octet-stream`) → `KnowledgeDocumentRow`; `409` when the name is taken, `413` over `KnowledgeUploads.MaxBytes` (32 MiB) |
| `GET /knowledge/drafts` | → `{ writeUps: [{ id, title, source?, conversation?, leftOut?, writtenAt, sections }] }`, newest first, the sections of a write-up in the order written, those taken out included |
| `PUT /knowledge/drafts/{key}` | `{ heading, text, subject?, kind?, group?, source?, out? }` → `KnowledgeSection` (a draft): what the body leaves out the draft keeps, an empty `subject` or `kind` leaves it with none, `out` takes it out of its write-up or puts it back; an empty heading or a text over 300 words is `400 bad-request` |
| `POST /knowledge/write-ups/{id}/confirm` | `{ folder }` → `KnowledgeDocumentRow`: the write-up's drafts not taken out are written as one document of that folder of the agent's folder (`""` is the folder itself) and the ones taken out are deleted; `404` for a write-up with no draft |
| `DELETE /knowledge/write-ups/{id}` | → `204`; deletes every draft of the write-up |

The `/knowledge/folder/…` routes write the agent's folder only (`source` is `folder` there) and take paths relative to it;
every other path is relative to its source's root.

- `KnowledgeSource` is `{ id, kind, root?, subject?, kindLabel?, folders, documents, read, waiting, failed, addedBy?,
  addedAt?, readAt?, reading }`: `kind` is `folder` or `directory`, `root` an added directory's absolute path, `read`,
  `waiting` and `failed` count documents by state.
- `KnowledgeFolder` is `{ path, name, documents, subject?, kind? }`.
- `KnowledgeDocumentRow` is `{ path, name, fileKind, passages, subject?, kind?, state, size?, day?, place?, description?,
  describedBy?, readAt?, editedBy?, editedAt?, pages? }`: `fileKind` is `text`, `document`, `picture`, `video` or `other`,
  `state` is `read`, `waiting` or `failed`, `description` is the first line of a picture's or other file's description and
  `describedBy` is `reader` or `operator`.
- `KnowledgeRemoved` is `{ path, removedBy?, removedAt? }`.
- `KnowledgeDocument` is a row's fields and `passages: [{ title, text }]`, `subjectFrom?` and `kindFrom?` (`source`,
  `folder` or `document`), `attribution?`, the whole `description?` with `descriptionBy?`, `descriptionModel?` and
  `descriptionAt?`, `markdown?` (the source text of a Markdown document of the agent's folder) and `editable`.
- `KnowledgeSection` is `{ key, heading, text, subject?, kind?, group, source?, draft, out?, writeUp?, differs?, writtenBy,
  conversation?, writtenAt }`; `writtenBy` is `assistant` or `person` (an operator changed what the assistant
  wrote), `conversation` is the conversation the draft was written in.

### 10.5 · The past conversations

An agent finds what was said in the person's other conversations with it. What is searched is one set per person and agent, as the
memory is: nobody else's conversations and no other agent's are ever found.

| Route | Body → answer |
|---|---|
| `GET /people/{subject}/past-conversations` | → `{ on, conversations, since?, reading? }` |
| `PUT /people/{subject}/past-conversations` | `{ on }` → the same |

`on` is the person's switch for this agent, on until they switch it off. `conversations` counts the conversations the search
holds something of and `since` is when the oldest of what it holds was said. `reading` is `{ read, of }` while the harness still reads
conversations that were stored before the search was on, and absent when it has read them all. Switching it off empties the search
at once and takes `search_conversations` away from the next turn; switching it on reads the stored conversations again, a little at
a time while nobody uses the assistant. A harness that searches none (`Harness:PastConversations:Enabled` off) answers `on: false`
and refuses the `PUT` with `409 past-conversations-off`, and `GET /agents` says `pastConversations: false`.

**What is found is a turn**: the person's message and the reply, under the title of its conversation. The results of tools are not
searched, nor a turn nobody started, nor a sub-agent's conversation, nor a message a longer one took the place of. A branch adds only the turns of its
own. The conversation at hand is left out. A sub-agent searches none: whoever asked it can.

**What leaves the search**, in the transaction of the act itself:

- a deleted conversation, also where the host keeps it for the review (§9.3), and everything of an erased person. The switch stays as the person set it;
- the turns a rewind takes back (§9.6);
- when the person has a memory entry forgotten, or makes it private: the turn that said it, and every turn that was shown the entry's text, whether
  `recall`, `remember` or `forget` listed its line, `recall` opened it or, unless it is an entry every turn reads, it stood beside the message; and every
  turn a turn that left was shown to by this search. The title of a closed private entry is not its text;
- everything, when the switch goes off.

The turn that said an entry is the one whose message it was saved from. Where that message does not hold all of the entry's words, turns of the last
twenty before it leave too, and the past turns that were shown there:

- a figure of three digits or more, or a code of letters and digits, that the message lacks: every turn that holds it;
- names and other words it lacks: one turn, the nearest that holds most of them, with the past turn it had them from; none for a turn that holds
  names of the entry and nothing else of it, unless the message says as little ("remember her name");
- a figure of one or two digits it lacks: one turn, the nearest that holds it with another word of the entry;
- a message that says next to nothing of the entry ("yes, remember that"), or lacks a code of it: the turn before, whatever that holds.

Which turn said it is then a guess, and `pastMayHold` is true on the entry (§10).

What another conversation was shown of a turn that left is cut from its record, in the results of `search_conversations` and beside its messages. What that
conversation said itself leaves only with a forgotten or private entry: deleting a conversation is no wish to have its subject forgotten.

What an act takes out is found by nobody from the moment it answers. The words of many turns leave the index's file right after, a piece at a time, so
that no other write waits for a long conversation: about a second for each hundred turns, also while somebody writes. What is still to leave is written
down in the act itself, and a harness that was stopped in between goes on with it when it starts. A turn that cannot be cleared is passed over and tried
again after an hour. A search that is broken never keeps a conversation from being deleted.

A line the memory review takes out because it no longer holds leaves its turns where they are; when the person asked in that conversation for
it to be forgotten, or may have, it counts as theirs (§10.2). They leave later when the person forgets the line that took its
place (one the same review saved, or one saved from the message that showed the old one wrong), makes that line private, or has `forget`
called with the old line's words.

A turn that opened a private entry, and one in which the assistant forgot an entry, never enter. A turn that left stays out, also when
the switch goes off and on. The conversations themselves stay as they are, and nothing in a result says that anything is missing.

**What the person is shown.** A `PastTurn` is `{ conversationId, recordId?, title, at, said?, deleted? }`: `title` is what the
conversation is called and `at` when the turn began; `said` is the start of what the person wrote in it, on one line; `deleted` is
true when the conversation was deleted since, and `title` is then empty when it was erased. A surface opens the conversation at the
history entry `recordId`. A turn the conversation shows no more, since the person took it back, has neither `recordId` nor `said`,
and its conversation opens as it stands. While the person has the search switched off, no turn has `said`, nor has ever one whose message was a file alone. `past.found` lists the turns that stand beside the message, and `turn.final`'s `past` the turns the
reply drew on, whichever way they were found: the harness compares what the reply says with what each turn said and names at
most three, one for a conversation, so the model writes no link. A turn the harness picked as an answer is named for one word the reply shares
with it and the question does not hold, any other turn for two, or for a figure. The history answers both as the conversations stand when it
is read. A turn that was forgotten is in neither, from then on and in earlier answers too; a conversation whose first
message was forgotten has an empty `title`.

## 11 · Commands

The commands every assistant answers to. The front lists them and relays a typed one; authorizing the person is the
front's.

`GET /commands` answers `{ commands: [{ name, description, mutates, options }] }`. `POST /commands/{name}`
takes `{ subject, conversationId?, profileHash?, argument? }` and acts for the request's agent, for a person who holds it (§1), and answers
`{ command, message, ... }`, where `message` is the line a surface puts in the transcript. An unknown name
is `404 not-found`; a command missing what it needs is `400 bad-request`.

| Command | Needs | Does |
|---|---|---|
| `help` | | answers `commands` |
| `new` | | starts a conversation: the offered `conversationId` when it holds no history, otherwise a fresh id; answers `conversationId` and `conversation` |
| `compact` | `conversationId`; `profileHash` (blank: the agent's current one) | compacts the conversation; answers `compaction` |
| `memory` | | answers what the assistant knows of the person: the saved lines, `memories`, and the fields the agent reads, `profile` (§10.1), both listed in `message` |
| `think` | `conversationId` | sets the conversation's thinking switch to `argument` (`on` or `off`), or toggles it; answers `state` |

## 12 · Speech

Speech is the harness's, like the model. The front never meets a speech engine: it asks the harness to
read a turn aloud, to transcribe a recording, to scan a window for a trigger word or to say a line, and
gets text or audio back. The harness is the speech daemon's one client, over the daemon's unix socket
(`Speech:SocketPath`, such as `/run/tks-voice/voice.sock`; `Speech:Enabled`, on by default). With no socket named
there is no speech. The
daemon loads its models on demand and unloads them when idle.

**Speech is an enhancement.** A host with speech turned off, no daemon socket, no model or no card
answers every speech path with an absence, never an exception: a spoken turn runs unspoken, a scan is
`unavailable`, a transcription or a line is `503 speech-unavailable`.

**Formats.** `wav` is 24 kHz mono 16-bit samples behind a RIFF header, what a browser decodes as it is
(`audio/wav`); `pcm` is the same samples with no header, what a voice channel plays
(`audio/pcm;rate=24000;channels=1`). Recordings and scan windows go the other way as raw 16 kHz mono
signed 16-bit little-endian PCM in the request body, whatever its `Content-Type`.

**The voice is the daemon's.** Turns and lines are spoken in the daemon's own voice.

### A turn read aloud

A turn with `speak: true` wakes the daemon when it starts. The reply is cut into sentences as it is
written (`SpokenSentences`: markup and fenced code are not read, nothing is reworded), and each sentence
is synthesised on a task of its own, one at a time and in the order written. Each result is an
`audio.delta { mime, data }` frame in the turn's log, with a `seq` like every other frame, so a reattach
replays the audio too. Text frames are never held behind the daemon. A sentence the daemon cannot say is
skipped, because the reader has it as text. `turn.final` is held until the last sentence's audio has
been emitted; a `turn.error` is not, and drops whatever audio is still waiting.

### Routes

All five name the agent, as every route does.

- **`GET /speech`** answers `{ hear, speak, scan, loaded?, voice? }` without loading a model: it reads
  the daemon's status, which the daemon does not count as use. `hear`, `speak` and `scan` are whether
  each can be done now (a model that is not loaded yet but whose file is present counts), `loaded` is
  whether the models are in memory, and `voice` is the voice the daemon is speaking in. A host without
  speech answers all three false with no `loaded` and no `voice`, and so does a daemon that did not
  answer.
- **`POST /speech/wake`** says speech is about to be wanted (a microphone opening, a voice channel
  joined) and answers `204` at once, with or without a daemon.
- **`POST /speech/transcribe`** takes a recording of at most three minutes and answers
  `{ text }`. The text is trimmed. Three outcomes stay apart:
  words are words; an empty `text` is a pass that ran and heard nothing recognisable; a pass that did not
  happen is a status, `502 speech-failed` when the daemon was asked and could not read the recording and
  `503 speech-unavailable` when there is no daemon or model to ask. An empty body, an odd number of bytes
  and a recording past three minutes are `400 bad-request`. The recogniser is primed with the request's live terms, composed by `SpokenVocabulary` and bounded
  by its budget, and a transcript that is only that priming text coming back is answered as an empty one.
- **`POST /speech/scan`** takes a window of at most ten seconds and answers
  `{ outcome, text, tokens }`. `outcome` is `ok` (the text and the tokens, each `{ text, startMs, endMs }`,
  are what the window held), `busy` (the recogniser was reading something else; offer the window again
  a moment later) or `unavailable` (no daemon, no model, or no scan lane). All three are `200`. The scan
  never waits for the recogniser. An empty, odd or longer window is `400 bad-request`.
- **`POST /speech/say`** takes `{ text, format }` (`format` defaults to `wav`; the text is at most 4,000
  characters) and answers the audio with the format's media type, or `503 speech-unavailable` when the
  line cannot be said.

### The live vocabulary

The words a person says are partly live (a server's name, a film's title). A transcription carries them in the
`X-Speech-Vocabulary` request header: the
base64url, without padding, of a UTF-8 JSON array of strings, at most 16,384 characters. An absent
header carries none; one that cannot be read is `400 bad-request`. `SpeechVocabularyHeader` in the
contract package writes and reads it. The terms are composed as spoken names, without duplicates.

### 12.1 A voice session

A hands-free session is one open listening window of a person's on one conversation, until they close it. The client
owns the microphone, voice activity and playback; the harness decides where a spoken turn ends (below) and what each
utterance means, and says what it did. The meaning is in `TheKrystalShip.Harness.Core` (the `Voice` namespace), so an app's in-process
harness has it as a host does (`docs/native-interface.md`, `voice.*`).

| Route | Body | Answer |
|---|---|---|
| `PUT /people/{subject}/voice` | `{ conversationId, opener, speak?, speechFormat?, endpointing?, mayDraw?, mayManageKnowledge?, displayName? }` | `VoiceSession` |
| `GET /people/{subject}/voice` | | `VoiceSession`, or `404 voice-closed` |
| `POST /people/{subject}/voice/alive` | | `204`, or `409 voice-closed` |
| `DELETE /people/{subject}/voice` | | `204`, whether or not one was open |
| `POST /people/{subject}/voice/utterances` | a recording (with `X-Voice-Continues?` or `X-Voice-Muted?`), or `{ text?, language?, continues?, endOfTurn?, audioMs?, unheard?, muted? }` | `VoiceOutcome` |

- **One open session per person and agent.** `opener` is `button` or `trigger`; `speak` and `speechFormat` are a turn's
  own (§5), applied to every turn the session starts. Opening again, on another conversation or from another surface, moves the session: the one before ends with
  `voice.closed` `reason: "moved"`, and the new one is a session of its own (a new `sessionId`).
- **A session ends** when the person closes it (`DELETE`: `reason: "button"`; a spoken close: `"spoken"`), when another
  opens over it (`"moved"`), or when no call reached it for `Harness:VoiceGone` (90 seconds): `"gone"`. Any call of the
  session (an utterance, `alive`, `GET`, `PUT`) is a call that reaches it, and a sweep ends the ones nobody reached. There
  is no idle timeout: a session the person leaves open and says nothing to stays open while the client's keep-alive
  comes. Sessions are held in memory; a restart ends them, and the client's next call is `409 voice-closed`.
- **`VoiceSession`** is `{ sessionId, conversationId, opener, openedAt, speak, speechFormat, commands, endpointing? }`;
  `commands` is `[{ name, phrases }]`: the common set (`close`, `stop`, `repeat`, `cancel`, `mute`, `unmute`), then the agent's
  `voiceCommands` (§3). `endpointing` is `{ stopMs, fallbackMs }`, present only when the harness judges where a turn ends
  (below).
- **An utterance** is `Content-Type: audio/L16; rate=16000` (raw 16 kHz mono 16-bit little-endian PCM, transcribed as
  `POST /speech/transcribe` transcribes it, with `X-Speech-Vocabulary` honoured) or `application/json`
  `{ text?, language?, continues?, endOfTurn?, audioMs?, unheard?, muted? }`. `text` is required unless `continues` is set (a settle)
  or `unheard` is (an empty `text` is an utterance that became `empty`); `endOfTurn` and `audioMs` are the client's verdict
  on a spoken segment (below). `language` is accepted; the common set and the agent's phrases are matched in every language
  they are written in. A `continues` that names no utterance of the session is `400 bad-request`. Neither a recording, text,
  `unheard` nor a settle, another type, a rate other than 16000, or a length that is not whole samples is `400 bad-request`; a recording with no speech daemon is
  `503 speech-unavailable` (send text), and a daemon that failed is `502 speech-failed`. The harness answers once it
  knows what the utterance became, before any turn it opens has finished; that turn is followed as any is
  (`GET /people/{subject}/turns/{turnId}/events`) and is on the person's event stream.

`VoiceOutcome` is `{ utteranceId, heard, became, turnId?, inputId?, requestId?, command?: { name, args }, say?, provisional? }`. Every
segment the client sends is named by an `utteranceId` of its own, and the id of the newest is the one it continues or
settles. `provisional` is true while the utterance is still open and a settle or a segment that continues it is expected (a `pending`, a `turn` or `question` opened on the verdict, a `steer` into a provisional turn, a segment that added no words to one); it is omitted when false, which is every final outcome, `settled` included. A client sends a settle, and `X-Voice-Continues`, only while the newest outcome it holds says `provisional`.
`args` maps each slot's name to a JSON number (a `number` slot) or string (a `text` slot).

**Unheard speech** is `{ unheard: true }`: the client heard speech and its recogniser returned no words, so the person said
something that was not understood. It carries no `text`, `endOfTurn`, `audioMs` or `continues`, is accepted in a session of
any endpointing, and is whole and final. It is decided before everything below: where an answer is awaited (an ask waits, or
the conversation's last turn ended with a `question` and no turn runs) it is `unclear` and `say` asks again, and anywhere else
it is `empty`, since noise in the room is no request. It never touches the open utterance: a held utterance stays held and a
provisional turn runs on, with nothing joined, settled or cancelled. Its outcome is never `provisional`, and the client goes
on continuing what it held with the `utteranceId` it held.

**What is said while the client is muted** is an utterance that says so: `X-Voice-Muted: 1` on a recording, `muted: true` in JSON
beside `text`. A person who says *mute* wants the assistant told nothing until they say *unmute*, so the client goes on listening
and marks everything it hears; whether a session is muted is the client's to know, and the harness holds nothing of it. A marked
utterance is read before everything below, for `unmute` and nothing else, as a sentence of its own (with a voice playing in the
room a recogniser writes the room around the word: `him. Unmute. Have a`). It is `unmute`, with that sentence alone as `heard`,
or `muted`, with `heard` empty: no `voice.heard`, nothing in a log, no command, no answer to an ask, no asking again, and
the open utterance is left as it was. A recording is transcribed with no vocabulary and no verdict. It carries no `continues`,
`endOfTurn`, `audioMs` or `unheard`, and its outcome is never `provisional`. A client whose microphone is off sends nothing.

What an utterance becomes is decided in this order:

| `became` | When | What the harness does |
|---|---|---|
| `empty` | no words: empty text, nothing with a letter or a digit, or what a recogniser writes for a quiet room (`[BLANK_AUDIO]`, `(silence)`); `unheard` where no answer is awaited | nothing |
| `close` | a close phrase is the whole utterance | ends the session (`voice.closed` `spoken`); `say` confirms |
| `stop` | `stop` is the whole utterance | cancels the conversation's running turn (`turnId`) as `DELETE /turns/{turnId}` does, when one runs; while an ask waits, `stop` is the person's no (`answer`) |
| `repeat` | `repeat that` | nothing; `turnId` names the conversation's latest turn whose log is still held, and the client reads its answer again |
| `cancel` | `cancel` | withdraws the newest message of the person's the inbox holds (`inputId`, §5.7); with none held it is `stop`, which while an ask waits rejects it |
| `mute`, `unmute` | *mute* or *unmute* is the whole utterance | nothing; the client mutes itself, and settles what is open when the outcome is `provisional`, or is muted no longer |
| `muted` | the client was muted and *unmute* was not said | nothing |
| `command` | one of the agent's `voiceCommands` | nothing; `command` names it with its arguments and the page carries it out |
| `answer` | an ask waits on the person and the utterance is a clear yes or no | answers it `once` or `reject` as `POST .../permissions/{requestId}` does, with the answer's `source` set to `voice` (`requestId`, `turnId`) |
| `unclear` | an answer is awaited and was not given: an ask waits and the utterance is neither a yes nor a no, or is `unheard`; or the last turn ended with a `question`, no turn runs, and the utterance is `unheard` | the ask or the question keeps waiting. `say` asks again with no model: for an ask, `Sorry, I didn't catch that. <the ask's title>? Say yes or no.` (`requestId`, `turnId`); for a question, `Sorry, I didn't catch that. Could you say it again?`. Each ask and each question is asked again at most twice, counting unclear words and unheard speech alike; after that `say` is absent and the ask is left to the buttons, the question to the chat |
| `question` | the conversation's last turn ended with a `question` and no turn runs | opens a turn whose `answers` carry the utterance as the free-text answer to the question's first question (§5.5) (`turnId`) |
| `steer` | a turn runs on the conversation | holds it as `delivery: "steer"` (§5.7) (`inputId`, `turnId`) |
| `turn` | otherwise | opens a turn with it as the prompt, `switches.voiceStyle`, the session's `speak` and `speechFormat` (`turnId`) |
| `pending` | with endpointing: what was heard is not a finished turn | nothing opens; the harness holds what was heard; `heard` is the words so far |
| `settled` | with endpointing: a settle named an utterance whose turn is provisional | the turn is final and what waited on it runs (`turnId`) |

A command, a yes and a no count only as the **whole utterance**, read with no model, case, accents and punctuation
folded: a command or a yes inside a longer sentence is neither, so talk in the room approves and runs nothing
(`SpokenIntents`: a yes may carry three more words, a no six; a hedge is neither). Digits are read as the recogniser
writes them (`5`, `2.5`, `2,5`) and number words (`twenty five`). Both and the common set are in English.

#### Endpointing: the harness judges where a turn ends

`PUT` with `endpointing` asks the harness to judge where a spoken turn ends. Its value says who measures the end-of-turn
**verdict** (Smart Turn's probability that the speaker has finished) the harness judges by; the harness applies every rule
below in both, and the client only measures:

- **`harness`**: the speech daemon gives the verdict on the audio the harness holds. The client sends recordings. The
  session is answered `endpointing` only when the daemon gives a verdict (the `turn` lane of its status is there, read
  without loading anything).
- **`client-verdict`**: the client gives the verdict, for a client that hears with a recogniser of its own and holds no
  audio the harness could judge (an app's in-process harness, `docs/native-interface.md`). The client sends each segment as
  text with `endOfTurn`, the probability, and `audioMs`, the length of the audio it judged. The session is always answered
  `endpointing`.

Without `endpointing` in the answer, or with an unknown value (`400 bad-request`), every utterance the client sends is whole
and final. `stopMs` is how long the voice stops before the client cuts a **segment** and sends it, `fallbackMs` how long it
stays quiet after a held utterance or a provisional turn before it sends a **settle**. Both are settings
(`Harness:VoiceStopMs`, 200; `Harness:VoiceFallbackMs`, 2000), as are `Harness:VoiceEndOfTurnThreshold` (0.7) and
`Harness:VoiceCeiling` (30 s).

A segment that carries on an utterance names it (`X-Voice-Continues` on a recording, `continues` in JSON); a settle is
`{ continues }` with no text and no verdict. **What a client-judged segment carries:** `text` is the new segment's words
alone, and `endOfTurn` and `audioMs` are for the whole utterance's audio so far, every segment from the one that began it,
which the client joins itself. The words are the segment's because the harness reads a continuation by itself first (rule 1,
and whether it adds words at all) and already holds the words before it; the verdict is the whole's because Smart Turn judges
a sentence split by a pause only when it hears it in one piece. The client starts its audio again with each segment that
names nothing. Text with no `endOfTurn` is typed, and always complete.

The harness keeps the session's one open utterance in memory (its audio under `harness`, its words under either), and decides
each segment in this order:

1. **A whole-utterance match acts at once**, whatever the verdict: the common set, an agent's command, a yes or no to a
   waiting ask. A continuation is read by itself first for this. `stop`, `cancel` and a close also drop the open
   utterance and cancel a provisional turn.
2. **Words decide before the verdict.** No words (empty, `[BLANK_AUDIO]`) is `empty`. Only fillers (`um`, `uh`, `hm`, `eh`
   and the like, in English, Dutch and German) is held `pending` whatever the verdict. A
   continuation that adds no words changes nothing: a held utterance stays `pending`, and a provisional turn runs on
   (`empty`).
3. **The verdict decides.** At or above the threshold the utterance is complete and routed as without endpointing, and a
   turn it opens is provisional. Below it the utterance is `pending`; a verdict the daemon did not give counts as complete.
4. **A continuation of a held utterance** is joined and judged whole: under `harness` its audio is joined to what is held
   and the whole is transcribed and judged, and under `client-verdict` its words are joined to what is held and judged by the
   verdict it carries. Either way a sentence split by a pause is read in one piece. Typed text joins as words.
5. **A settle** routes a held utterance as complete and final, drops one that is only fillers (`empty`), and makes a
   provisional turn final (`settled`). One that names nothing open is `empty`. An utterance that names nothing open while
   one is open finishes it as a settle does.
6. **At the ceiling** the utterance is routed as complete and final: under `harness` when the joined audio the harness holds
   reaches it, under `client-verdict` when `audioMs` does.
7. **A session that ends** drops a held utterance and cancels a provisional turn; nothing it held ran.

**What is refused**, as `400 bad-request`: `endOfTurn` or `audioMs` in a session not opened with `client-verdict`; one of
them without the other; `endOfTurn` outside 0 to 1, or a negative `audioMs`; a verdict on a settle; a recording in a
`client-verdict` session; `unheard` with `text`, `endOfTurn`, `audioMs` or `continues`; a muted
utterance with any of `continues`, `endOfTurn`, `audioMs` and `unheard`, or an `X-Voice-Muted` other than `1`.

**A provisional turn only reads.** A call to a tool of class `write` or `reversible`, the agent's and the harness's own
(remember, monitor, drawing, writing files), waits before anything of it is announced (no `tool.started`), asked or run, until
the utterance is settled; the model is asked nothing meanwhile, and a call never released leaves no frame.
A continuation while the turn has shown nothing (no text written, no call finished) cancels it and joins the words (the cancelled turn stays in the history, superseded, and is not replayed to the model); once it
has shown something the new words are a `steer` into it (or a turn of their own when it has ended), and it stays provisional
until settled.

`mayDraw`, `mayManageKnowledge` and `displayName` on the open body are **front-set**, as on a typed turn (§5): the
front fills them from the person's tokens and sign-in over whatever a browser sent, and the harness keeps them on the
session and applies them to every turn it opens (`mayDraw`, `mayManageKnowledge` and the turn's person). Absent, a turn
may not draw or manage the knowledge, and the person is named as the conversation last named them, or by their subject.

## 13 · Pictures

The harness draws pictures on the image daemon (`tks-vision`, `systems/assistant/vision.md`), for the model
and for the person's form. A picture is kept by the harness with the conversation it was drawn for.

**Who may draw.** The front decides, from the person's `assistant` token (the drawing action, `assistant:images`),
and says so on every turn (`mayDraw`, §5) and by relaying the routes that draw, the presets and the submit, to a
person it vouches for alone (`403 forbidden`). A person it does not vouch for still reads, keeps and discards the
pictures they have. The harness itself checks nothing of the sort on those routes.

**The job** is `{ preset?, prompt, aspect?, width?, height?, seed?, steps?, cfg? }` (`ImageJobBody`), the same
for the model's call and the form's submit, and validated once, against the preset the daemon lists
(`ImageJobRules` in `TheKrystalShip.Vision`): the prompt is at most 1000 characters, steps 1 to 50, cfg 1 to
20, each side 256 to 1024 pixels and a multiple of 8, the pixels at most the preset's, an aspect and a size
never together. `GET /people/{subject}/images/presets` answers `{ available, presets, limits, undecidedDays }`;
`available` is false, and the presets empty, when the host has no daemon or it does not answer.

**The model's call** (`generate_image`) draws inside the turn: its `image.*` frames are on the turn's stream
(§5), and the card of its `tool.success` is the picture. **The person's submit** (`POST
/people/{subject}/images`, body `{ conversationId, job }`) answers `202 { imageId }` at once, runs in the
background, and reports on the person's event stream (§9.1) with the same frames. A finished submit is recorded
in the conversation as a turn whose prompt is the job's prompt and whose one call is `generate_image`, its
arguments the job as it ran and its card the picture, so a replay shows the model what was drawn and a surface
shows the card in its place; the stream carries `conversation.updated` when it is recorded. A job that breaks a
bound is `400 bad-request` with the faults in `message`; too many of the person's jobs running
(`Images:MaxJobsPerPerson`) is `409 queue-full`; a host with no daemon is `503 images-unavailable`.
`DELETE /people/{subject}/images/{imageId}` withdraws a job of the person's that has not drawn its picture; the
job ends with `image.failed` `cancelled` and `404 not-found` answers a job that is not theirs or is over.

**The picture** is `{ id, conversationId, state, createdAt, expiresAt?, job, mimeType, size }`
(`ConversationImage`). `state` is `undecided` or `kept`; an undecided picture's `expiresAt` is
`Images:UndecidedRetention` (30 days) after `createdAt`, and a kept picture has none. A picture that was
discarded or expired no longer exists: its card in the record names its job and nothing resolves it.

- `GET /people/{subject}/conversations/{id}/images` lists the pictures the conversation holds, and those of the
  conversations it is branched from, oldest first. A picture's `conversationId` is its home, where its routes
  are addressed.
- `GET .../images/{imageId}` answers the bytes (`image/png`) with `Cache-Control: private, max-age=31536000,
  immutable`; the front relays it as a file. A picture of another person, agent or conversation is `404`.
- `POST .../images/{imageId}/keep` keeps it with the conversation for as long as the conversation exists, and
  `POST .../images/{imageId}/discard` deletes it at once, kept or not. Both are `204`, and `404` for a picture the
  person does not hold. Each is told to the person's other surfaces as `image.kept` and `image.discarded` on the
  event stream (§9.1), and a picture removed for lack of a decision is told as `image.discarded`.
- The harness removes the undecided pictures older than their retention on every `Images:SweepInterval`, and
  once when it starts.

**The frames** are `image.queued`, `image.progress`, `image.ready` and `image.failed` for a job, and
`image.kept` and `image.discarded` for the person's choice. Every one carries `imageId` and `conversationId`. A
reattach replays a turn's like any frame (§5.3). A surface learns a job is waiting from `image.queued` alone and
writes no sentence about it.

**What the model sees.** The result states the job as text and names the picture; the pixels reach the model
only when it calls `view_image`. A picture costs a fixed share of the window, so the context budget clears it
as it clears any picture and the model asks again.

## 14 · Status

`GET /status`, for any agent the harness serves, answers:

- `backend`: `model`, `slots`, `slotWindow` (the tokens one request has), `readAt` and
  `lastRestartSeen`. The harness looks at the backend once when it starts and then on a timer. `model`,
  `slots` and `slotWindow` are the backend's own figures as of `readAt`, and are absent (with `readAt`)
  until the backend has answered a look; a configured fallback is never reported in their place. A
  backend that later stops answering keeps its last figures and their `readAt`. `away` is true while the host has
  stopped the backend because nobody uses the assistant (`Llm:Lending`); the next turn brings it back, and
  `lastRestartSeen` is then when it did.
- `scheduler`: `slots` (each `{ slot?, family?, active, queued }`), `familySlots`, `knownFamilies`,
  `oversubscribed`, `evictions`, `rejected`.
- `profiles`: each registered profile as `{ plugin, hash, tools, skills, warm }`, `plugin` being the agent's id. `warm` is true when a
  warm-up of its prompt succeeded after the backend's last restart and, on a backend with slots, the
  profile still holds one.
- `usage`: per agent since the harness started, `{ plugin, turns, steps, promptTokens, cachedTokens,
  completionTokens, prefixReuseRatio? }`. The ratio is `cachedTokens` over the prompt tokens of the steps
  that reported cached tokens, and is absent when none did.
- `speech`: `enabled` and `provisioned` (whether `Speech:Enabled` is on and the daemon's socket exists
  now), and the daemon as the harness last read it: `readAt`, `loaded`, `loadedAt`, `unloadsAt`, `voice`,
  and whether it can `hearing`, `scanning` and `speaking`. Every measured field is absent until a
  `GET /speech` has read the daemon, and `readAt` says when that was. `GET /status` never asks the
  daemon itself, because asking starts a socket-activated daemon.

### 14.1 The models' jobs

`GET /models`, with no agent named, being the harness's own, answers `{ jobs, card? }`, one `ModelJobStatus` per job in this order:
`language`, `embedding`, `image-reader`, `image-generator`, `speech-recognition`, `voice`, `music-generator`
(`ModelJobs`). Each names its `plugin`: the language model's provider (`llama.cpp`, `ollama`, `litert-lm`); `host`
for the embedding model an app gives (`docs/native-interface.md`, The embedder) or a host's embedding router; `language-model` for the image
reader, which is the language model; `tks-vision` for the image generator; `tks-voice` for speech recognition and the
voice; `none` for a job nothing fills, whose feature is off. `model` is the model's id where the plugin names one (the
language model's, the embedder's, the voice's). `available` is whether the job can be done now, as last measured, and
absent until it has been: the language model and the image reader once the backend has answered a look, speech once
`GET /speech` has read the daemon; the image generator's daemon starts when asked, so it is never asked here, and it is
`false` when the card's broker says its job cannot fit beside the models that hold the card while the assistant is used, a lending one among them, with `reason` giving
the two figures ("Needs 2,114 MiB; the card has 1,696 beside the models it always holds."). The picture presets then say
`available: false` too, so a surface offers no drawing. A job whose plugin is `none` is `false`. The embedding job's
`pictures` says whether its model also embeds pictures: `true` or `false` once the host has an embedder, absent on
every other job.

`card` is how the card's broker (tks-gpu, at `Card:SocketPath`) divides it, absent where there is none:
`{ capacityMiB?, headroomMiB, tenants }`, each tenant `{ id, policy, budgetMiB, heldMiB }`, `policy` being `resident`
(held always), `lending` (held unless lent while nobody uses the assistant) or `queued` (held while it works). It is read at most every ten seconds.

An operator may name a job's plugin as `Models:<job>:Plugin`. Each job has one plugin in this harness: naming it is
accepted, and naming another stops the harness from starting, with the job and the plugin it has in the error.

## 15 · The OpenAPI document

`docs/harness-openapi.json` describes every route and every body and frame type. It is generated from
the routes' metadata and the contract types by `tests/Harness.Tests/OpenApiDocumentTests`, which fails
when the committed file differs from what is generated. After a change to a route or a contract type,
regenerate it with `TKS_UPDATE_OPENAPI=1 dotnet test tests/Harness.Tests`.

## 16 · Compatibility

Additive and free: a new frame, field, route or error code. A reader ignores what it does not know.
Breaking: removing or renaming a frame, field or route, changing a field's type, or changing what an
existing value means. The contract package version changes with either.

