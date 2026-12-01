# Changelog

All notable changes to this repository are documented here. Each package carries its own version;
a heading names the package it belongs to.

## tks-assistant-front 1.0.0-dev.1

- **The front service**, `src/Front` (`tks-assistant-front`, Native AOT, `TheKrystalShip.Assistant.Front`): the one service every person's
  chat talks to. It is built from the relay half of `TheKrystalShip.Agent.Plugin` and serves `docs/wire-contract.md` 5.0 over the
  harness's routes, with the harness reachable only on loopback.
- **Sign-in.** A site's access token as a bearer is exchanged at the identity provider (RFC 8693, as the `assistant` client) for
  an `assistant` token of the same person, remembered by a hash of the site's token until it expires. The audience the provider
  says the site's token carried maps to the agent (`Front:Agents:<id>:Audience`), which is the only agent the request reaches and
  goes to the harness as `X-Assistant-Agent`. The person's `assistant` token starts their grant at the harness
  (`PUT /grants/{subject}`) the first time they are seen and whenever the harness says it has ended or gone unused.
- **Actions.** Review needs `<application>:assistant.review` in the site's token, drawing needs `assistant:images` in the
  `assistant` token and is passed as `TurnRequest.MayDraw`.
- **CORS** allows each agent's configured site origin with `Authorization`, `Content-Type`, `X-Time-Zone`, `X-Assistant-Origin`,
  `Last-Event-ID` and `Accept`; bearer only.
- **Presence and push.** The front follows each person's event stream at the harness per agent (the people followed are kept
  across restarts), and tells an ask waiting on a person who has left, with Allow once and Reject, and a turn that ended while
  they were away, opening the conversation at the agent's `ConversationPath` on its site.
- **The person's profile** is relayed: `GET /profile`, `PUT /profile/{key}` and `DELETE /profile/{key}`.
- **Deploy files** in `deploy/front/`: the unit, its env template, an nginx vhost template for the public name, `setup.sh` and
  `deploy.sh`. The harness's deploy files name the front's key file (`Harness__FrontKeysPath`, `front-keys`).
- **Not served:** client-run tools and `PUT /profiles`, `profileHash`, `context`, `rules` and `switches` on a turn, the sync routes,
  `POST /conversations/{id}/move`, the `verify` frames, `GET /tools` and `GET /skills`.
- **Removed:** `TheKrystalShip.Agent.Plugin` and `docs/writing-a-plugin.md`. `docs/harness-protocol.md`, `docs/wire-contract.md`,
  `docs/native-interface.md` and the README describe the harness, the front and the agents.

## TheKrystalShip.Harness 7.0.0-dev.1, TheKrystalShip.Harness.Native 4.0.0-dev.1, TheKrystalShip.Llm 11.0.0-dev.1, TheKrystalShip.Agent 9.0.0-dev.1, TheKrystalShip.Agent.Contracts 4.0.0-dev.1

- **The harness is the MCP client of each product's agent.** `Assistant:Agents:<id>` names an agent's display name, MCP
  server address (`Url`), audience and application; `Assistant:Auth` names tks-auth's address and the `assistant`
  client's id and secret. An agent with no `Url` is an in-process host's, whose tools reach it as `tool.called` frames.
- **Definitions.** With the assistant's own client-credentials token the harness reads each server's `server/discover`
  (instructions, `com.thekrystalship/agent`), `tools/list` (annotations, `com.thekrystalship/tool`) and skills, builds the
  profile the loop runs on, and reads it again when `ttlMs` runs out (at most `Assistant:DefinitionTtlCap`). A profile's
  content hash names its prompt family, so a changed definition is a new family; the profile registered last is the
  agent's current one. A hidden tool is never offered to the model. `GET /agents` lists the agents with their current
  profile hash and what the last read said.
- **The person's grant.** `PUT /grants/{subject}` with `{ "token" }` (the person's live `assistant`
  access token) starts or renews their grant at tks-auth; `GET /grants/{subject}` says where it stands and never returns it.
  Grants are kept in a file of their own (`Assistant:GrantsPath`, mode 0600) and never logged. Starting, renewing and trading
  a grant run one at a time per person; product tokens are cached until `Assistant:TokenSkew` before they expire; a grant
  not renewed for `Assistant:GrantRenewAfter` is renewed on its next use.
- **Entitlement.** A route that names a person (`/people/{subject}/...`, a turn's person, a command's) acts only when
  tks-auth's entitlement lookup says the person holds the agent's application; the answer is trusted for at most a minute.
  A request names its agent in `X-Assistant-Agent`; the key identifies the front and no longer an agent. `403 not-entitled`,
  `400 agent-unknown`, `503 identity-unavailable`.
- **Tool calls over MCP** carry `com.thekrystalship/call` and run as the person. MCP progress reaches the call's progress line
  and idle clock; the result's `content`, `isError` and `com.thekrystalship/result` (card, outcome, terminate, change) are
  read; `timeoutSeconds` is honoured. A permission ask goes through the permission engine and answers `accept { reply }`;
  a question ends the turn on the question card and the person's next message sends the call again with the server's
  request state and their answers; a state the server refuses (`com.thekrystalship/ask-expired`) sends the call again with
  none.
- **Undo.** A change keeps its undo call with the conversation. `POST /people/{subject}/conversations/{id}/confirmations/{handle}`
  with `{ "decision": "keep" | "undo" }` records the decision, and an undo is run on the agent's server as the person who
  decides. `{ "status" }` alone still records an outcome an in-process host brought about.
- **The harness drives its own work.** It starts queued input, schedule wakes and unfinished turns itself, under the person's
  grant, and runs a schedule's `if` or `until` check by calling the agent's read tool as the person. A schedule due while its
  person's grant has ended is `suspended` once and says so in its conversation, and fires late when they sign in again.
- **Memory is per agent.** An agent reads and writes only the lines its own id wrote; the core profile stays shared.
- **A turn may name no profile**, which runs it under the agent's current one. `TurnRequest.MayDraw` says the person may
  draw pictures on the turn.
- **Removed:** `GET /work` and `POST /work/{inputId}/check` (`LocalHarness.WorkAsync` and `CheckWorkAsync` stay for an app
  that embeds the harness, and the harness's own driver uses them); `PUT /profiles/{plugin}`, `POST /turns/{id}/tools/{callId}`
  and its `progress` and `permission` routes, `GET /turns/{id}/pending`, `reader=plugin`; the sync routes and
  `/people/{subject}/conversations/{id}/move`; plugin keys per plugin (`Harness:FrontKeysPath` names the front's keys);
  `TurnRequest.Context` and `Rules`; the unbacked-action-claim guard, claim patterns and per-message limits; the verifier
  (`verify.called`, the `verify` stop gate); the per-profile speech voice and vocabulary. The fabricated-figures guard runs
  for every agent.
- **`TheKrystalShip.Agent.Plugin` is no longer part of the solution.** Its source stays for the front to be built from;
  `Agent.Plugin.Generator`, `Agent.Plugin.Testing` and the plugin test projects are deleted.

## TheKrystalShip.Agent.Mcp 1.0.0-dev.1, TheKrystalShip.Agent.Mcp.Testing 1.0.0-dev.1

- **An agent's MCP server, on the official MCP C# SDK.** `AddAgentMcp` and `MapAgentMcp` serve MCP revision
  2026-07-28, stateless Streamable HTTP, at `POST /mcp`, with the conventions of `kgsm-docs/reference/assistant-mcp.md`:
  - `server/discover` answers the agent's instructions and `com.thekrystalship/agent`, with `ttlMs` 300000 and
    `cacheScope` "private";
  - every tool carries its annotations and `com.thekrystalship/tool`;
  - skills come from `skills/**/SKILL.md` through the skills extension.
- **Tokens.** A bearer is checked with `TheKrystalShip.Auth.Sessions`, then sorted by kind. A token with
  `tks_principal: "client"` is the assistant's own: it opens only the definition's methods, and its `sub` is never
  read as a person. A person's token names the assistant in `act`. Anything else is 403.
- **Tools are declared in code.** `[AgentTool]` on a partial `AgentTool<TArgs>` with flat arguments in the product's
  own context. The generator writes a hand-written `McpServerTool` and the only registration, `AddGeneratedTools()`.
  There is no path that registers a tool by type or assembly, or without the product's options.
- **The tool context:**
  - `AskAsync`: a permission ask as an elicitation carrying `com.thekrystalship/permission`;
  - `AskQuestionAsync`, held to the question card's limits;
  - `Changed` with a hidden undo tool;
  - progress;
  - a card, an outcome, and ending the turn.

  Request state is sealed with HMAC-SHA256 under the server's key. It binds the person, the tool and a digest of
  the arguments, and expires after 24 hours. A tampered, foreign or expired state is refused with
  `com.thekrystalship/ask-expired`.
- **`TheKrystalShip.Agent.Mcp.Testing`** is the conformance suite a product's server passes, with
  `AgentMcpConformance<T>`, a fake issuer and a harness-side client.

## TheKrystalShip.Agent.Plugin.Testing 1.2.0

- **Built against `TheKrystalShip.Agent.Plugin` 1.8.0**, whose `PluginToolContext.ForTesting` takes whether the turn is
  attended. `ToolTest.RunAsync` calls that signature, so a plugin on Agent.Plugin 1.7.0 or later runs its tool tests
  with this version; on an earlier Testing every `ToolTest` call throws `MissingMethodException`.

## TheKrystalShip.Harness 6.2.0, TheKrystalShip.Harness.Native 3.2.0, TheKrystalShip.Llm 10.14.0, TheKrystalShip.Agent.Contracts 3.14.0, TheKrystalShip.Agent.Plugin 1.8.0

- **Schedules.** The harness runs OpenCode's `schedule_create`, `schedule_list` and `schedule_remove` for every profile,
  on the turn's own conversation: once after a delay (`in`) or at a local time (`at`), every interval of 5 minutes or
  more, or on a five-field cron, read in the person's time zone, with an `if` or `until` check (a read tool, a pattern
  matched against its result, and what a match means in words). A schedule is a `schedule` entry of its conversation,
  removed by a `schedule-removed` entry and run by `schedule-run` entries (`IConversationStore.AddScheduleAsync`,
  `RemoveScheduleAsync`, `RecordScheduleRunAsync`, `ListSchedulesAsync`), so it syncs and moves with it; only the
  conversation's home fires it. `ScheduleClock` fires what is due into the conversation's inbox as a wake
  (`InputSource`, on `PendingInput`, `QueuedWork`, `turn.admitted`, `turn.started` and the history turn) whose turn
  runs unattended; times missed while nothing could fire collapse into one late wake. `GET /people/{subject}/schedules`,
  `GET` and `DELETE /people/{subject}/conversations/{id}/schedules[/{scheduleId}]` (`ScheduleList`, `ScheduleInfo`)
  serve the person, and `schedules.updated` tells their surfaces. A profile a client registered cannot be scheduled.
- **A wake's check runs in the plugin, without the model.** `QueuedWork.Check` names the read tool and its arguments;
  the plugin calls it as the person, outside any turn, and posts the result to `POST /work/{inputId}/check`
  (`WorkCheckPost`, `WorkCheckAnswer`), which says whether the turn starts and records a skip or an end otherwise.
- **The plugin asks for its work every `WorkPollInterval`** (30 seconds), besides when it registers and when its turns
  end, since a wake waits in a conversation nothing runs on.

## TheKrystalShip.Harness 6.1.0, TheKrystalShip.Harness.Native 3.1.0, TheKrystalShip.Llm 10.13.0, TheKrystalShip.Agent.Contracts 3.13.0, TheKrystalShip.Agent.Plugin 1.7.0

- **A conversation has rules of its own.** It offers to allow each permission the profile's defaults ask about under a
  title (`PermissionRule.Title`; a tool's `RuleTitle`, the builder's `Permission(..., title)`), and every ask at once
  (`ConversationRules.EveryAsk`, `*`), for every turn of that conversation alone. `GET` and `POST
  /people/{subject}/conversations/{id}/rules` (`ConversationRuleList`, `ConversationRulePost`; native `rules.list`,
  `rules.set`) read and change them; a change is a `rule` entry of the conversation, resolved latest-wins per
  permission (`IConversationStore.GetRulesAsync`, `SetRuleAsync`), told as `conversation.rules` on the person's event
  stream. They are the last set an ask is evaluated against, so a deny anywhere still wins; a rule allowed lets the
  asks it covers that wait go on. A call only they allowed is recorded with `permission.reply` `here` and its tool
  frame carries `allowedHere`.
- **An unattended turn asks the person instead of refusing.** A turn nobody started evaluates the unattended set after
  the person's approvals, and what the sets leave to the person is put to them like any ask, by notification when
  nobody follows. Its `turn.admitted`, record and history carry `unattended: true`, and it stays unattended when a
  restart resumes it.
- **A plugin's tool knows whether its turn is attended** (`ToolCall.Attended`, `PluginToolContext.Attended`), to record
  it beside the person and the conversation.

## TheKrystalShip.Agent.Plugin 1.6.0

- **Opening a notification about a conversation opens it.** A waiting ask's and a finished turn's notification carry
  the site's address for their conversation (`PluginPushOptions.ConversationPath`, `/?conversation={conversationId}` by
  default), which the site's assistant surface opens.

## TheKrystalShip.Harness 6.0.0, TheKrystalShip.Harness.Native 3.0.0, TheKrystalShip.Llm 10.12.0, TheKrystalShip.Agent.Contracts 3.12.0, TheKrystalShip.Agent.Plugin 1.5.0

- **A message sent while a turn runs waits for it by default.** `TurnRequest.Delivery` absent is `queue`: the message
  has a turn of its own after the running one, and the person sends it now by switching it to `steer`. Breaking for a
  caller that relied on a message steering the running turn without asking.
- **A steer taken while the reply is written has its place in the reply.** `TurnSteer.ReplyAt` and
  `HistorySteer.ReplyAt` say how many characters of the turn's reply stood before it; replay puts that part of the reply
  before the steer and the rest after it. The model reads the steer with `LlmAgentOptions.LateSteerNote`, which says the
  reply is already shown, so it goes on from it rather than restating it.
- **A stop gate that sends the reply back is told and recorded.** `AgentEvent.Gated` (`TurnGates`), the `turn.gated`
  frame (`gate`, `open`) and `ConversationTurnRecord.Gates` / `HistoryTurn.Gates` (`gate`, `open`, `after`, `at`).
- **A turn that picks up after a restart says so.** `AgentEvent.Resumed`, the `turn.resumed` frame (`after`) and
  `ConversationTurnRecord.Resumes` / `HistoryTurn.Resumes`.
- **`turn.final` carries the turn's `outcome`**: `ok`, `capHit` when the loop guard or the step limit ended it, or
  `empty` (`AgentEvent.Outcome`).
- The plugin decodes and relays `turn.gated` and `turn.resumed`.

## TheKrystalShip.Harness 5.0.0, TheKrystalShip.Harness.Native 2.17.0, TheKrystalShip.Llm 10.11.0, TheKrystalShip.Agent.Contracts 3.11.0, TheKrystalShip.Agent.Plugin 1.4.0

- **Every message reaches its conversation through the conversation's inbox.** A message sent while a turn takes input
  on the conversation no longer opens a turn waiting behind it: it is held in the inbox (`inbox_entries`, in the
  conversation database) and `POST /turns` answers one `input.held` frame (`inputId`, `delivery`, `conversationId`,
  `turnId`). `TurnRequest.Delivery` is `steer` (the default) or `queue`; a message with attachments or answers is
  queued. A message id names one held message per person. `Harness:MaxQueuedTurnsPerConversation` bounds what the
  inbox holds, past which a message is `409 queue-full`. Breaking for a caller that relied on a second message opening
  a turn of its own.
- **A steer is delivered into the running turn before its next model call**, right after the latest tool results, as
  its own user message in Hermes's marker (`SteerMarker`), and the base prompt carries Hermes's steering note. The
  turn's stream carries `input.delivered`; a delivery resets the step budget once. It is written as a step of the turn
  (`TurnStep.Steer`), listed in the turn's record (`ConversationTurnRecord.Steers`, `HistoryTurn.Steers`) and replayed
  to later turns in the marker. `AgentTurn.Steers` is the loop's source of them (`SteerSource`).
- **A steer still pending when the model writes its reply goes on in the same turn**: the reply stands as the start of
  the turn's reply and the model answers the steer after it. A turn closes to input when it finds its inbox empty as
  it writes its reply, or when it ends; a steer it did not take is queued.
- **A queued message has a turn of its own** once no turn takes input on its conversation: `GET /work` lists it in
  `queued` (`QueuedWork`), and `POST /turns` with `TurnRequest.InputId` opens its turn with the message's prompt,
  answers, attachments, switches and time zone and the request's context and rules; an input no longer held is
  `409 input-unknown`.
- **A message on a conversation whose turn this harness left unfinished resumes that turn**, the message steered in,
  instead of ending it as interrupted; one with attachments or answers still ends it as interrupted.
- **The inbox is the person's to see and change**: `GET`, `PATCH` (`{ delivery }`) and `DELETE` on
  `/people/{subject}/conversations/{id}/inbox[/{inputId}]`, relayed by the plugin, and `inbox.list`, `inbox.change`
  and `inbox.cancel` on the native interface. Every change is told on the person's event stream as `inbox.updated`.
  `turns.start` answers `held` beside `turnId`; `LocalHarness.StartTurnAsync` answers `TurnStart`.
- **The plugin starts a queued message's turn itself**, as its person through the assistant's session, with context it
  builds then, on every pickup; it runs a pickup whenever a turn of its own profile ends as well as on every
  registration. Its turn route takes `delivery` and answers a held message with its `input.held` frame, or `202` with
  it for a buffered caller.

## TheKrystalShip.Harness 4.1.0, TheKrystalShip.Harness.Native 2.16.0, TheKrystalShip.Llm 10.10.0, TheKrystalShip.Agent.Contracts 3.10.0, TheKrystalShip.Agent.Plugin 1.3.0

- **A plugin picks up its work at the harness.** `GET /work` (and `work` on the native interface,
  `LocalHarness.WorkAsync`) answers `PluginWork`: the plugin's turns running or waiting, every person's, each with its
  person and profile hash, and the conversations whose newest turn this harness left unfinished, with nothing running on
  them, not hidden and at home here (`IConversationStore.ListUnfinishedAsync`).
- **The plugin reads it whenever the harness takes its registration**: the first, and each after the harness lost the
  profile (`PluginRegistration.Registered`). A running turn under its own profile that this process holds no reader of
  is read again and its tools run as its person (`PluginTurns.Adopt`); one under a client's profile is left to the
  client. An unfinished conversation is resumed as its person, with the plugin's rules and context. A person is acted
  for through the session the assistant holds for them (`IPersonCredentials.HeldAsync`); a plugin whose people carry no
  token acts for them by name. With none held, a turn read again answers its calls as failures saying the assistant
  cannot act for the person, and an unfinished one waits for them to write. A plugin that relays client profiles resumes
  nothing.

## TheKrystalShip.Agent.Plugin 1.2.0

- **The assistant acts for a person after the token their turn started with runs out.** A plugin whose sign-in names
  its assistant client (`AssistantClientId` and `AssistantClientSecret` in the identity provider's section, a
  confidential client registered as the application's assistant) takes a session for each person when one of their
  turns starts, unless it holds one taken within `CredentialRenewal` (a day), by exchanging their access token at the
  provider. A tool call or verification whose person's token expires within a minute runs with a token that session
  is renewed into, which names the assistant in `act`. A person's renewals run one at a time and each rotated refresh
  token is kept before it is used. A session the provider refuses with `invalid_grant` is forgotten until the person's
  next turn; one it could not be asked about is kept. The sessions are kept in `CredentialStore`, mode 0600, or in
  memory when it names no file.

## TheKrystalShip.Harness 4.0.0, TheKrystalShip.Harness.Native 2.15.0, TheKrystalShip.Llm 10.9.0, TheKrystalShip.Agent.Contracts 3.9.0, TheKrystalShip.Agent.Plugin 1.1.0, TheKrystalShip.Agent.Plugin.Testing 1.1.0

- **A turn outlives its client.** A turn runs to its end whoever reads its stream; only `DELETE /turns/{turnId}` and the
  harness shutting down stop it early. `Harness:DisconnectGrace` is deleted: a turn whose readers all left is no
  longer cancelled, and a reader that comes back reads it from where it left. Breaking for a host that set the
  option, or relied on a turn ending when its readers left.
- **The harness tells a person following a turn from the plugin reading it.** `POST /turns?reader=plugin` and
  `GET /turns/{turnId}/events?reader=plugin` (`HarnessRoutes.TurnsForPlugin`, `HarnessRoutes.PluginEvents`) name the
  plugin's own reader; any other reader is a surface. A person follows a turn while a surface reads it or one of theirs
  reads their event stream. While nobody does, the loop guard's hard stops apply (`AgentTurn.HardStopWhen`, asked at
  each decision) and a reply is not read aloud.
- **The plugin leaves a turn running when its caller goes away**, whether the caller was waiting for admission or
  for a buffered reply. Its own reader reattaches with `reader=plugin` (`HarnessClient.ReattachForToolsAsync`).
- **A turn that ends with every surface of its person closed is told to them**: the plugin records a notification of
  kind `finished` ("Work done while you were away") with the reply's first line and the conversation id. A turn the
  person stopped tells nothing.
- **The suite stops a turn it stops reading** (out of time, interrupted, or its stream broken), so a run cut short
  changes nothing after it.

## TheKrystalShip.Agent.Plugin 1.0.0, TheKrystalShip.Agent.Plugin.Testing 1.0.0

- **The plugin package and its test kit are released.** `1.0.0` is the API of `1.0.0-dev.50` and
  `1.0.0-dev.20` on wire contract 4.0, with nothing changed.

## TheKrystalShip.Harness 3.15.0, TheKrystalShip.Harness.Native 2.14.0

- **A move takes a conversation this harness holds nothing of.** `POST .../conversations/{id}/move` (and
  `conversations.move`) writes the `moved` naming this harness for a conversation it has no turns of, or holds only as
  another harness's move, instead of answering `404`: a phone that went offline before the server's turns reached it
  continues the conversation it knows from its own first turn.

## TheKrystalShip.Harness 3.14.0, TheKrystalShip.Harness.Native 2.13.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.50

- **A message id is scoped to its person by the harness.** A turn is keyed by its plugin, its person and its message id,
  so two people's turns never share an id. The plugin passes the id it was sent unchanged, so the history's `messageId`
  is the id the client named: a relayed turn no longer carries a digest of it.

## TheKrystalShip.Harness 3.13.0, TheKrystalShip.Harness.Native 2.12.0, TheKrystalShip.Llm 10.8.0, TheKrystalShip.Agent.Contracts 3.8.0

- **A turn carries the message id it started with.** The turn's record (`ConversationTurnRecord.MessageId`) and its head
  hold the `messageId` of the request that started it, and a history turn exposes it as `messageId`. A resumed turn carries
  the id of the request that started the turn it resumes; a continuation carries its own request's id. A turn no plugin
  request started has none, and the field is absent from its history entry.

## TheKrystalShip.Harness 3.12.0, TheKrystalShip.Harness.Native 2.11.0, TheKrystalShip.Agent.Contracts 3.7.0

- **A person's conversations are listed in-process.** The native call `conversations.list` answers the list
  `GET /people/{subject}/conversations` answers, from the same read in the harness core, and it includes the hidden
  conversations, each marked `hidden` (`ConversationInfo.Hidden`). The HTTP list still leaves hidden conversations out.

- **A history turn names its writer and what it continues.** `HistoryTurn` carries `writer`, the harness that started the
  turn, and `continues`, the turn a continuation carries on from. Both are absent on turns that do not have them, and a
  turn written before harnesses named their homes has no `writer`.

## TheKrystalShip.Harness 3.10.0, TheKrystalShip.Harness.Native 2.10.0

- **One conversation's history is read in-process too.** The native call `conversations.read` answers the history
  `GET /people/{subject}/conversations/{id}` answers, from the same read in the harness core.

## TheKrystalShip.Harness 3.9.0, TheKrystalShip.Harness.Native 2.9.0, TheKrystalShip.Llm 10.7.0, TheKrystalShip.Agent.Contracts 3.5.0

- **A turn has one writer.** A turn's head names the harness that started it (`writer`, the harness's home); only that
  harness ends or resumes it. An unfinished turn another harness started, or one a later turn follows, is replayed and
  shown as it stands, with each call without a result read as cut off; nothing is written into it. A prompt on such a
  conversation runs its turn after it.
- **A continuation** (`TurnRequest.continue`, `docs/harness-protocol.md` §5.6): a turn with no prompt that picks up the
  conversation's last turn when it was interrupted or is another harness's unfinished turn. Its head names this harness
  and `continues` the turn's key. `409 nothing-to-continue` when the last turn is any other. Both transports take it.
- **`toolTimeout`** on the profile (`error` by default, or `interrupt`): a call that does not answer in time ends its
  turn as `interrupted` with the call recorded as cut off. `turn.error` carries the code `interrupted`, and the turn
  outcome `interrupted`.
- **The store's home and cut-off answer** are `ConversationOptions.Home` and `ConversationOptions.CutCallNote`; the
  agent's `LlmAgentOptions.CutCallNote` moved there.

## TheKrystalShip.Agent 8.2.0

- **`toolTimeout`** is a profile field, `error` or `interrupt`, and an unknown value is a `profile-invalid` fault.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.49

- **A profile a client registers interrupts** (`toolTimeout: interrupt`), and the relay takes `continue` on `POST /turn`.

## TheKrystalShip.Harness 3.8.0, TheKrystalShip.Harness.Native 2.8.0, TheKrystalShip.Llm 10.6.0, TheKrystalShip.Agent.Contracts 3.4.0

- **The sync of two harnesses' stores** (`docs/harness-protocol.md` §10.2): `GET` and `POST
  /people/{subject}/sync/{store}` for `conversations`, `memory`, `profile` and `approvals`, and `sync.{store}.pull` and
  `.push` natively. A read answers the entries after a cursor (a row id of the answering harness) in pages; a write
  inserts the entries not held, once each, in one transaction, so a resend changes nothing. An entry carries no person:
  a conversation is the plugin's own id, and each side files entries under the person of the route's subject. A
  turn record's own `conversationId` and a branch's `parent` are rewritten at the boundary.
- **An entry is named by a hash of its columns** (SHA-256 over a tag and the columns, each a 4-byte length and its
  UTF-8 bytes), the same on every side. A reference to another row (a checkpoint's replay point, a verdict's turn, a
  branch's cut) travels as that row's hash and is written as the receiver's own row id; an entry whose reference is
  not held is not written and is named in `missing`. A write whose columns do not hash to the name it carries is not
  written (`invalid`). The hashes are kept in `sync_hashes` (store, row id, hash) beside the stores, filled as entries
  are written and when read; the stores are not changed.
- **What syncs**: the plugin's conversations with the attachments their turns name (bytes included); every memory
  line of the person; the profile's base fields that are not `deviceOnly` and the plugin's own fields; the plugin's
  approvals. A conversation with no `moved` is stamped with one naming the answering harness before it is read. A
  sync write is accepted whatever a conversation's home.
- **The standing entry of a memory key, a profile field or an approval is the newest by `created_at`**, and of two
  written at the same instant the one with the greater hash, not the one with the higher row id: the same winner on
  every side that holds both entries. Entries are stamped in UTC.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.48

- **A plugin that takes client-registered profiles relays the sync routes** at `/sync/{store}` for the person signed
  in (capability `sync`, `AssistantPluginOptions.ClientProfiles`), with a body bound that holds a page of entries and
  their attachments. A plugin that does not take client profiles answers `403`.

## TheKrystalShip.Harness 3.7.0, TheKrystalShip.Harness.Native 2.7.0, TheKrystalShip.Llm 10.5.0, TheKrystalShip.Agent.Contracts 3.3.0

- **A conversation runs on one harness** (`docs/harness-protocol.md` §9.6): its newest `moved` entry, `{ home }`,
  names the harness it runs on. A harness knows its own name from `Harness:Home` (`server` by default; the install's
  id on a phone, `NativeOpen.home`). A conversation names its home from its first entries (a turn, starting it,
  branching it), and one written before moves existed is home where it is. `ConversationInfo` and a history carry
  `home`. A `moved` entry is bookkeeping: it is not in the transcript, does not count as activity and does not
  un-hide a conversation.
- **A harness starts no turn, and resumes none, on a conversation whose home is another**: `409
  conversation-elsewhere` with the `home` it names, on both transports.
- **`POST /people/{subject}/conversations/{id}/move`** (`conversations.move` natively) takes a conversation here by
  writing a `moved` naming this harness. A conversation that is home here is answered unchanged; one that lives
  elsewhere while a turn of it still runs here is `409 turn-running`.
- **`conversations.hide`** is the native form of `DELETE /people/{subject}/conversations/{id}`.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.47

- **A plugin relays the move and its refusal**: a person's `POST /conversations/{id}/move` reaches the harness as
  a person route, and `409 conversation-elsewhere` reaches the caller under its code with `home`.

## TheKrystalShip.Harness 3.6.0, TheKrystalShip.Harness.Native 2.6.0, TheKrystalShip.Llm 10.4.0, TheKrystalShip.Agent.Contracts 3.2.0

- **A turn's steps are written as they complete**: a turn that calls tools writes its head (prompt and attachments),
  each model response with its calls and each call's result (`started`, `step` and `result` entries under one turn
  key) and ends with a record that names the steps by the key and holds none of them, so a result is stored once. The
  store reads the steps back as the turn's tools and reasoning: a finished turn's history and replay are the same
  bytes as before, and a turn that calls no tool writes only its record.
- **An unfinished turn resumes**: a turn with a head and no end (the harness stopped mid-turn, or the turn was
  abandoned after its steps when nobody listened for the disconnect grace or the harness shut down) reads in the
  history with outcome `unfinished` (prompt and the calls that have a result, no reply, `recordId` 0) and stays out
  of the model's replay. `TurnRequest.Resume` continues it from its steps on both transports: a call with a result
  does not run again, a call without one is answered to the model as cut off, and the end is written under the same
  key. Any other turn ends it first as `interrupted`, giving each call without a result the same answer. `409
  nothing-to-resume` and `409 turn-running` refuse a resume that has nothing to continue or whose conversation is busy.
  A turn the person cancels still ends as `cancelled`.

## TheKrystalShip.Harness 3.5.0, TheKrystalShip.Harness.Native 2.5.0, TheKrystalShip.Llm 10.3.0

- **Approvals are a log**: a person's saved approvals are entries per (plugin, person, permission, pattern), each
  `granted` or `removed`, the newest standing, as the memory's lines are (`approval_entries`). An approval's `id`
  derives from its plugin, permission and pattern, so it is the same on every harness. A database holding the
  `permission_approvals` row table has its approvals carried into the log, in one transaction, when the store
  opens; approvals keep their time and title and take the derived id.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.46

- **`POST /turn` takes `resume`**: `{ "resume": true, conversationId, profileHash? }` continues the conversation's
  unfinished turn from its steps (`TurnRequest.Resume`) and carries no prompt, answers or attachments (`400`
  otherwise). The harness's `409 nothing-to-resume` and `409 turn-running` reach the caller under those codes.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.45

- **A turn on a client-registered profile carries what its client switched off**: `POST /turn` takes `context`
  (blocks sent after the plugin's own, at most `MaxClientContextBlocks` and `MaxClientContextChars`), `rules` (only
  `deny`, at most `MaxClientRules`; `allow` and `ask` are `400` naming `rules`, so a client narrows a turn and never
  loosens what the profile or the person decides) and `switches` (`think` for that turn). A turn of the plugin's own
  profile answers `400` to all three, and nothing changes for a plugin without `ClientProfiles`.
- **Compaction under the client's profile**: `POST /conversations/{id}/compact` takes an optional `{ profileHash }`
  and compacts under that profile when the person holds it (`409 profile-unknown` otherwise); without it the route
  compacts under the plugin's own profile as before.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.44, TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.20 (wire contract 4.0)

- **One wire from the harness to every surface**: a plugin relays the harness's frames as the harness writes them,
  on a turn's stream and on the person's event stream, with the same names and fields. The browser frames that
  renamed them (`tool.start`, `tool.result`, `progress`, `proposal`, `done`, `error`, `turn.started` on a turn,
  `proposal.staged`, `proposal.resolved`) are gone: a surface reads `turn.admitted`, `tool.started`, `tool.progress`,
  `tool.success`, `tool.failed`, `tool.confirmation`, `turn.final`, `turn.error`, `confirmation.pending` and
  `confirmation.resolved`. What a person is not shown is dropped by type: `verify.called`, a `tool.called` of a tool the
  plugin runs itself, and a change's `payload`. The plugin's own `confirmation.running` is the one frame it writes
  itself. `heartbeat` is a keep-alive comment line.
- **A tool runs where its profile was registered**: with `AssistantPluginOptions.ClientProfiles` a client registers a
  profile (`PUT /profiles`), opens turns under its hash (`profileHash`), receives each `tool.called` of that profile on
  the turn's stream and answers on `/turns/{turnId}/tools/{callId}`, `.../progress` and `.../permission`. The tools of
  the plugin's own profile run in its code and are never forwarded.
- **The turn carries the person's time zone**: the caller's `X-Time-Zone` is the turn's `timeZone`, and
  `PersonTurnContext` sends the person's name alone, with no `clock` block (`PersonTurnContext.Blocks(person)`).
- `TurnClient` of the testing package folds the harness's frames.

## TheKrystalShip.Harness 3.4.0, TheKrystalShip.Harness.Native 2.4.0, TheKrystalShip.Agent.Contracts 3.1.0

- **A turn carries the person's time zone**: `TurnRequest.TimeZone` is an optional IANA id, and an id the harness does
  not know is `400 bad-request`. The reminder's current time and the days the `<memory>` block dates its lines in are
  in the turn's zone, else the one the person's `time-zone` profile field names (when it holds a known id), else the
  host's.

## TheKrystalShip.Harness 3.3.0, TheKrystalShip.Harness.Native 2.3.0, TheKrystalShip.Llm 10.2.0

- **A LiteRT-LM engine streams the model's reasoning**: a chunk's `thinking` is a piece of what the model reasons
  before its answer when the host opened the conversation thinking, apart from `text`, and the turn streams it as
  `thinking.delta`.

## TheKrystalShip.Harness 3.2.0, TheKrystalShip.Harness.Native 2.2.0, TheKrystalShip.Agent 8.1.0, TheKrystalShip.Llm 10.1.0

- **A repeat costs no step**: `ToolOutput.Repeat` marks a call the tool did nothing for because the conversation
  already holds it, and a round of nothing but repeats is not counted against a turn's step limit, twice a turn at
  most. `use_skill` of a skill already loaded is one.

## TheKrystalShip.Harness 3.1.0, TheKrystalShip.Harness.Native 2.1.0

- **`<memory>` comes before `<person>`**, so what the person set stands nearest the request, and both blocks say it
  wins: `<person>` that it is true and wins over a line that disagrees, `<memory>` (when there is a `<person>`) that
  where a line disagrees, `<person>` is right, and to use the lines that bear on the request.
- **A suite case's own web search recording** (a file named `case-*`, present only while that case runs) answers
  every search the case makes, however the model words it.

## TheKrystalShip.Harness 3.0.0, TheKrystalShip.Harness.Native 2.0.0, TheKrystalShip.Agent 8.0.0, TheKrystalShip.Agent.Contracts 3.0.0, TheKrystalShip.Llm 10.0.0

- **The model's memory is lines of free text**: `remember(text)` saves one, `forget(text)` removes the line holding the
  words, and a full memory drops its oldest line and says which. `recall` is gone; every line stands in a `<memory>`
  block before the conversation, newest first, each with the day it was saved.
- **The person's profile is theirs**: its fields stand in a `<person>` block of their own, set through a plugin's
  screens, and the model never writes one. `remember`'s field list and its kinds of record are gone.
- **Situations are gone**: the store's section (its rows deleted when the store opens), `PersonProfile.Situations`,
  `PersonSituation`, `PersonSituationWrite`, the `/people/{subject}/situations/{key}` routes, the `situations.note` and
  `situations.end` native calls and `situations-full`.
- **`use_skill` returns a skill whole**, up to 12,000 characters: a skill past the default result limit was cut and
  read on with `read_result`.
- **The E2B base prompt** names the `<memory>` block beside `<person>`.

## TheKrystalShip.Harness 2.13.0, TheKrystalShip.Harness.Native 1.13.0, TheKrystalShip.Agent 7.2.0

- **`web_search` gives its results a page at a time**: a search asks the provider for up to `WebSearch:MaxResults`
  (10) and the model reads `WebSearch:PageSize` (3) of them, each snippet at most `WebSearch:SnippetChars` (300)
  characters, with a line saying which results these are of how many and the call that reads the next page
  (`page`). A search's results are kept for the conversation, so a later page spends no search.
- **The `unread-results` reply check** sends a turn back once when its reply says the answer was not found while the
  latest search pointed at a page it did not read, with the call that reads it.

## TheKrystalShip.Harness 2.12.0, TheKrystalShip.Harness.Native 1.12.0

- **The E2B base prompt** loads the skill whose description matches before answering from what it knows, which it
  does only when no tool or skill fits; says the person block holds what is known of the person and is true;
  never saves the time, the reminder or a tool's result; and calls the tool in the response that says it will.

## TheKrystalShip.Harness 2.11.0, TheKrystalShip.Harness.Native 1.11.0, TheKrystalShip.Agent 7.1.0

- **A skill's result names the tools it brings** ("You can call these tools now: ...") and repeats none of their
  descriptions: from the next request each is offered with its definition, which carries them. The secretary
  skill's result on the phone shrinks from about 3,000 characters to its instructions and one line, and is no
  longer cut at the default result limit.
- **The deferred-look check leaves an offer to look for something the person has yet to name** ("Would you like
  me to search for something more specific?", "anything else", "more"): nothing can be read until they say what.

## TheKrystalShip.Harness 2.10.0, TheKrystalShip.Harness.Native 1.10.0, TheKrystalShip.Llm 9.5.0

- **`ask_question` takes a question answered in the person's own words**: no options, `custom` then always on.
- **`ask_question` reads what a small model writes**: a question given as its header alone is asked as that header,
  and with `custom` on an option meaning "something else" (`Other`, `Please specify`, `None of these`) is dropped,
  since the text field is that answer. Each part of the schema says what it is for.
- **The argument validator reads text in a list of objects of one required text field as that field**, so options
  written as plain labels are options.

## TheKrystalShip.Harness 2.9.0, TheKrystalShip.Harness.Native 1.9.0, TheKrystalShip.Llm 9.4.0

- **LiteRT-LM goes on from turn to turn.** A person's earlier message is held as it was sent, with its reminder,
  and matches the history that replays it without one. A turn's first request (`LlmRequestOptions.TurnStart`)
  goes on from the turn the engine holds, as the model read it (a draft a reply check sent back and its note, a
  skill's tools, a reply before it was corrected), when the history before it and its opening message are the
  same. A retry, a branch, a summary or cleared results open the conversation again.
- **A failure LiteRT-LM reports once a request is cancelled is that cancellation**, so a stopped answer is
  recorded as stopped.
- **`Llm:Context:PrepareAhead`** turns off the summary prepared in the background, for a backend that holds one
  conversation.
- **The E2B base prompt** no longer limits replies to one or two sentences (the person's `answer-length` decides),
  and says that showing or listing something means writing it out. **`web_search`** reads the best result with
  `fetch_url` when the snippets lack what was asked, and names the person block for what it already answers.
- **`remember` and `forget` explain the three kinds of record** and list every field with the question it answers,
  each parameter saying when it applies; **the person block** says what it is and to follow the fields on how
  replies are wanted.

## TheKrystalShip.Harness 2.8.0, TheKrystalShip.Harness.Native 1.8.0, TheKrystalShip.Agent 7.0.0, TheKrystalShip.Agent.Contracts 2.2.0

- **One mechanism for what the assistant knows of a person.** Facts (the profile's fields), situations and notes
  (the memories) stand together in the person block before the conversation, and `remember`, `forget` and
  `recall` write, remove and read all three, the key deciding which: a field's key is a fact, a key given `until`
  or `check_back` is a situation, any other is a note. `remember`'s description lists the field keys.
- **`update_profile` and `note_situation` are gone**, and their names are no longer reserved. The memory index is
  no longer in the reminder, and the harness adds nothing to the reminder of its own (`IReminderSource` is gone).
- **A write equal to what is stored changes nothing**, says it is already known and carries no card.
- **The `memory` command answers all three**; the `profile` command is gone.

## TheKrystalShip.Harness 2.7.1, TheKrystalShip.Harness.Native 1.7.1

- **The situations stand in the person's block before the conversation**, after the profile's fields, not in the
  reminder: on the phone, E2B answered "Where's my car?" with the car in a situation of the reminder by saying it
  did not know, and with it in the block, that the car is in the garage.
- **A date in the block is written in words** ("2 May", "2 May 1990"): E2B read a sister's birthday stored as
  `05-02` as the fifth of February.
- **`update_profile` takes a place's address from `address`** when the call gives no `value`, as E2B writes it.

## TheKrystalShip.Harness 2.7.0, TheKrystalShip.Harness.Native 1.7.0, TheKrystalShip.Llm 9.3.0, TheKrystalShip.Agent 6.1.0, TheKrystalShip.Agent.Contracts 2.1.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.43

- **What the assistant knows of a person, beside its memories.** A person's **profile** of fixed, typed fields
  (the base fields shipped as data, a plugin's own declared in its profile) and their **situations**, what holds
  for now with an end day or a check-back day. Both are keyed by the subject, shared by every plugin, and kept in
  the conversation database (`SqlitePersonStore`, an additive table; the schema version is unchanged).
- **The profile stands before the conversation**, as a system message after the system prompt
  (`AgentTurn.Preamble`): the system prompt and tools stay one prefix for every person. A summary of the history
  leaves every leading system message standing. **The situations** are a block of the reminder; a check-back day
  that has come has the model ask whether it still holds, and a situation past its end day ends, kept as a memory.
- **`update_profile` and `note_situation`**, base tools after the memory tools, answering with the memory card.
  Their names are reserved.
- **A plugin reads the `core` fields, the groups it names and its own** (`PluginProfile.PersonGroups`,
  `PersonFields`; a profile directory's `person.json`). A profile that names neither hashes as before.
- **The person routes** (`/people/{subject}/profile`, `/people/{subject}/situations/{key}`), relayed to a person
  through each plugin's site; the `profile` command; `HarnessClient.PersonAsync`; and the native interface's
  `person.read`, `person.write`, `person.clear`, `situations.note` and `situations.end`.

## TheKrystalShip.Harness 2.6.0, TheKrystalShip.Harness.Native 1.6.0

- Branching a conversation and rating a turn are the core's (`LocalHarness.BranchConversationAsync`,
  `RateTurnAsync`), which the routes answer through, and the native interface's (`conversations.branch`,
  `turns.rate`), so an app that embeds the harness branches and rates as a plugin on a host does.
- A thumbs-down's note is at most 2,000 characters.

## TheKrystalShip.Harness 2.5.1, TheKrystalShip.Harness.Native 1.5.1

- The E2B base prompt names the compaction summary by what it is, not by the words it starts with: a question
  about the summarised part is answered from the summary, not with `recall`.

## TheKrystalShip.Harness 2.5.0, TheKrystalShip.Harness.Native 1.5.0

- A base tool the profile's own permission rules deny over every pattern is not offered, as OpenCode leaves
  out a tool an agent's permission denies. A plugin keeps a tool its surface has no use for out of the
  model's list.

## TheKrystalShip.Harness 2.4.1, TheKrystalShip.Harness.Native 1.4.0

- The E2B base prompt says what the compaction summary looks like: a message starting "Reference only"
  summarises the earlier conversation, and the model answers from it. Without it, E2B on the phone answered
  a question about earlier turns by searching its memory, and found nothing.

## TheKrystalShip.Harness.Native 1.3.0

- TLS on Android finds the system's roots: `SSL_CERT_DIR` is set in the process's own environment, which
  OpenSSL reads; .NET's `Environment` changed only its copy, and every certificate chain came out partial.

## TheKrystalShip.Harness.Native 1.2.0

- Opening the harness again replaces it with one built from the new settings (a model window or a search key
  changed), closing the readers of the one it replaces.
- The Android release finds the NDK the runner installs.

## TheKrystalShip.Harness 2.4.0, TheKrystalShip.Harness.Native 1.1.0

- **Gemma 4 E2B has a base prompt of its own**, `prompts/base.gemma-e2b.md`, picked by an `e2b` rule ahead of
  `gemma`: the short prompt Pocket measured best on that model, where `base.gemma.md`'s rules cost it cases.
- **A person's attachments, memory and saved approvals through `LocalHarness`**: an upload, listing, writing
  and forgetting a memory, listing and withdrawing approvals. Their routes answer through it.
- **The native interface** takes those calls (`attachments.upload`, `memories.*`, `approvals.*`). On Android it
  checks TLS certificates against the system's roots, so web search and page fetch reach the network, and it
  offers no image tools. `scripts/build-android.sh` builds OpenSSL with the NDK and copies the base prompts
  out; a `harness-native-v*` tag attaches the libraries and prompts to its release as one archive with its
  SHA-256 (`.github/workflows/android.yml`).

## TheKrystalShip.Harness 2.3.0, TheKrystalShip.Harness.Native 1.0.0, TheKrystalShip.Llm 9.2.0, TheKrystalShip.Agent.Contracts 2.0.1

- **The harness in an app's own process.** `TheKrystalShip.Harness.Native` (`src/Harness.Native`) is
  `libtksharness.so`: the core behind a C interface (`docs/native-interface.md`), compiled ahead of time, with
  the model on the host's LiteRT-LM engine through function pointers. One entry point takes every call a plugin
  makes over HTTP, as a method and its JSON: register a profile, start a turn, follow its frames, answer its
  calls and asks, cancel, compact. `scripts/build-android.sh` builds it for Android with SQLitePCLRaw's Android
  build of SQLite, checked against its hash.
- **`LocalHarness` is what a plugin does with the harness**, called in process: the checks the routes made on a
  turn request, a tool's answer and an ask, attachment admission, and compaction live there, and every plugin
  route answers through it, mapping a refusal's code to its status. `TurnReader` follows a turn's frames as a
  listener, as an open stream does. Routes, frames and statuses are unchanged.
- **Content hashes are managed SHA-256** (`src/Shared/Sha256.cs`, compiled into `TheKrystalShip.Llm` and
  `TheKrystalShip.Agent.Contracts`): the prompt hash, the loop guard's result hash and the profile's content
  hash need no OpenSSL, which a phone's process has none of. The digests are the platform's, so every hash
  keeps its value.
- **A LiteRT-LM warm-up opens the conversation and sends nothing**, so the first turn continues it.

## TheKrystalShip.Llm 9.1.0

- **A LiteRT-LM provider.** `Llm:Provider` `LiteRtLm` answers the loop with a LiteRT-LM engine in the host's
  process, which the host registers as `ILiteRtLmEngine`: open a conversation (system instruction, tool
  declarations, history), send it one message, stream the answer. `LiteRtLmClient` keeps the engine's
  conversation open and sends only the new message while a request adds to what it holds, the results of one
  model message's calls as one message, passing over a model message with nothing in it; another instruction,
  other tools or a history that differs open it again from the request. A call the engine cannot parse opens
  it again with a note telling the model; tool choice `none` keeps the text and leaves the calls out. Pictures
  go with the person's message, and `LiteRtLmImageInput` reports what the engine's model takes. The engine's
  records are registered in `LiteRtLmJsonContext` for a host across a native boundary. No slots; the window is
  `Llm:ContextWindow`.

## TheKrystalShip.Harness 2.2.1, TheKrystalShip.Agent 6.0.2

- **A name is folded the same on every host.** The claim check compares names without case, spacing,
  punctuation or accents; the accents come off through a table of the Latin blocks' letters drawn from their
  Unicode decompositions (`LatinFold`), with ø, ł, đ, æ, œ, ß and þ folded as they are written without them,
  so a host without culture data folds "Amélie" to "amelie" as one with it does. The harness runs without
  culture data, where the claim check took "Amelie" for a name no tool returned.
- The OpenAPI document lists its schemas in ordinal order, the same on every host; the writer's order was the
  current culture's collation.

## TheKrystalShip.Harness 2.2.0

- **The harness has a core with no transport.** `TheKrystalShip.Harness.Core` (`src/Harness.Core`) holds turns,
  profiles, the base prompt, permission, tools, attachments and conversations, registered with
  `AddHarnessCore`; it references no web framework. `tks-assistant` is the HTTP transport over it: the routes,
  plugin keys, status, the image sweep, the backend watch and the speech and image daemons' clients. The
  contract types' form of stored conversations, history, changes and asks is `ConversationShapes`, which every
  transport answers with. Routes, frames and behaviour are unchanged.
- The package's `pkgver` is the harness's version.

## TheKrystalShip.Harness 2.1.1

- The log line of a reply check names the check and what it found, not the check's record with its delegate.

## TheKrystalShip.Harness 2.1.0, TheKrystalShip.Llm 9.0.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.42

- **A rejection's words reach every surface.** The person's event stream's `permission.replied` carries
  `message`, what the person wrote with a rejection, as the turn's stream does, so a surface that hears of the
  rejection there draws it with the feedback. `HarnessTurn.Reply` returns each settled ask as a `SettledAsk`
  with its message.
- **A conversation's switches are thinking alone.** `ConversationPreferences` is `(Think)`; the stored
  `autorun` field is read by nothing and written by nothing, since what runs without asking is the permission
  rules.

## TheKrystalShip.Harness 2.0.1, TheKrystalShip.Agent 6.0.1

- **A claim of acting after a refused call is sent back to say so.** On a turn whose call a rule or the person
  refused, a reply that claims the action is sent back with a note that it was not done, to say why and not to
  call it again; the note for a turn that called nothing still asks for the call. The model retried a rejected
  action when it was told it had called no tool.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.41, TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.19

- **A test answers an ask while the call waits on it.** `PluginToolContext.ForTesting` takes an `onAskAsync` that
  may wait, so a test runs the tool, answers its ask, and then reads what the call came to.
- `TurnClient.RunAsync` documents every parameter.

## TheKrystalShip.Harness 2.0.0, TheKrystalShip.Llm 8.0.0, TheKrystalShip.Agent 6.0.0, TheKrystalShip.Agent.Contracts 2.0.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.40, TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.18

- **Permission, after OpenCode** (kgsm-docs decisions 0110 and 0114). A rule is `{ permission, pattern, action }`
  (`PermissionRule`), the action `allow`, `ask` or `deny`; the sets are the profile's `permissions`, the turn's
  `rules` from the plugin, the person's saved approvals and, on a turn nobody is attached to, the profile's
  `unattended` set. Deny rules in any set are evaluated first, then the last match decides, and no match asks.
- **A tool asks from inside its call.** `POST /turns/{turnId}/tools/{callId}/permission` (`PermissionAskPost`)
  answers `allow`, `deny` or `ask`; an ask is sent as `permission.asked` on the turn's stream and the person's, the
  call waits with its timeout stopped, and the answer arrives as `permission.replied`. The person answers on
  `POST /people/{subject}/turns/{turnId}/permissions/{requestId}` with `once`, `always` (saved in
  `permission_approvals`, settling the person's other waiting asks it now allows) or `reject`, which rejects every
  ask the turn waits on. The model reads OpenCode's words for a denial and a rejection; a rejection without
  feedback ends the turn. `GET /people/{subject}/permissions` lists the profile's rules and the saved approvals,
  and `DELETE .../permissions/{id}` removes one. A recorded call keeps what it asked as `permission`.
- **Staging goes.** The `staged` tool class, proposals and edits are gone: a tool that proposed is a `write` tool
  that asks, and an edit is an ask with its diff, written in the call. `call.Stage`, `call.Edited`,
  `HeldEditsAsync`, `WriteEditAsync`, `ConfirmationLifetime`, the proposal sweep and `PendingConfirmationNote` go,
  with the reply note that said a proposal had not run. A change keeps its undo (`call.Changed`, `/confirm` with
  `keep` or `undo`); `StagedRun`, `StagedResult` and `StagedConfirmation` are `ChangeRun`, `ChangeResult` and
  `UndoOutcome`.
- **The plugin library**: `call.AskAsync(PermissionAsk)` returns the principal the call goes on as (the answering
  person's, resolved from the session their answer carried) and throws `PermissionRefusal` on a denial or a
  rejection. A tool's default rule is its attribute's `Permission`; `.Permission(...)` and `.Unattended(...)` on the
  builder declare more, and `AddTurnRules<T>()` registers the `ITurnRules` that write what a person may do as the
  turn's rules. The relay serves `POST /turns/{turnId}/permissions/{requestId}` and relays `GET`/`DELETE
  /permissions`; a push for an ask carries Allow once and Reject.
- **The capability is a rule.** `TurnRequest.Capabilities` goes; the plugin sends a `generate_image` rule, and the
  harness offers the tool only to a turn whose rules allow it outright.
- **The testing kit**: `ToolTestOptions.OnAsk` answers a tool's asks, `ToolOutcome.Asked` lists them and
  `UndoAsync` undoes a change; a suite answers every ask by rejecting it with feedback, or allows it for a case with
  `allow`, and checks `asked` and `noAsk` in place of `staged` and `noProposal`.

## TheKrystalShip.Harness 1.34.0, TheKrystalShip.Llm 7.1.0

- **A reply a stop gate sent back stays in the reply.** It is the start of the turn's reply, a blank line (streamed)
  before what the model writes next, as Hermes keeps it as a message the person sees; it is the whole reply when
  the turn reaches its step limit. A review that takes a reply back takes the gated part back with it.

## TheKrystalShip.Harness 1.33.0, TheKrystalShip.Llm 7.0.0

- **No DRY sampling.** The harness no longer sends llama-server a DRY penalty, and `LlamaCppOptions.DryMultiplier`,
  `DryBase`, `DryAllowedLength`, `DryPenaltyLastN`, `DrySequenceBreakers` and `DefaultDrySequenceBreakers` go. A
  penalty on verbatim repetition cannot tell a loop from text the model must copy: `todowrite` sends the whole
  list on every call, and with DRY on the model rewrote item text as it copied it. A loop stays bounded by the
  step's share of the window and, in reasoning, by `RepetitionWatch`.

## TheKrystalShip.Harness 1.32.0, TheKrystalShip.Llm 6.1.0, TheKrystalShip.Agent.Contracts 1.25.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.39

- **`todowrite`, OpenCode's todo list**, is a base tool offered on every turn, described in OpenCode's words:
  the whole list on every call, each item `pending`, `in_progress`, `completed` or `cancelled`. The loop answers
  it (`TodoWriteTool`) with OpenCode's summary and the list as the call's card, `{ todos }`; the conversation's
  list is the one its newest successful call sent. When a summary has folded that call, the unfinished items are
  shown beside the next message under Hermes Agent's header, as Hermes re-injects its list after compression.
- **Hermes Agent's stop gates.** When the model stops calling tools, a todo list with items pending or in
  progress sends it back with `LlmAgentOptions.TodoStopNote` (after Hermes's kanban stop guard, twice at most),
  then the host's verification hook (`AgentTurn.Verify`, Hermes's `pre_verify`, asked only on a turn that ran a
  mutating call successfully, three times at most), then the reply review. A gate that fires keeps the reply in
  what the model reads and as the fallback: a turn that then reaches its step limit ends on it, as `CapHit` and
  with no closing request, and one that writes nothing more ends on it too.
- **`verify.called`**: a profile with `verifies` has its plugin asked over the turn's stream with the turn's
  calls, the reply and the attempt; the plugin answers on the tool-answer route, a note or no text. The ask is
  not listed among a turn's pending calls. `todowrite` and `pre_verify` are reserved tool names.
- **`ITurnVerifier`** and `AddVerifier<T>()` in the plugin library answer `verify.called` and mark the profile as
  verifying; a person's stream never shows the ask.
- The loop's documentation states that past results replay as read.

## TheKrystalShip.Harness 1.31.0, TheKrystalShip.Llm 6.0.0, TheKrystalShip.Agent.Contracts 1.24.1, TheKrystalShip.Agent.Plugin 1.0.0-dev.38

- **Past tool results replay** (kgsm-docs decision 0111). Every call of a past turn replays with its result as
  the model read it, under the id it read it by: `RecordedToolCall` records `CallId`, `Read` (when what the
  model read differs from the result) and `ResultLimit`. The cap of eight replayed calls per turn and the
  placeholder in place of every past result go; a call recorded without an id replays against the
  placeholder. Call ids count on from the calls the conversation replays, so one id names one call.
- **`read_result` reaches recorded calls**: a call id the running turn does not hold is looked up in the
  conversation's history, newest first, and a miss names every call the conversation replays with its tool.
- **Hermes Agent's prune** is the first stage of fitting: a tool result of 200 characters or more repeated
  byte for byte stands as `[Duplicate tool output — same content as a more recent call]`; results older than
  the newest 20 messages (`ProtectLastMessages`) become Hermes's one-line account of the call with the way
  back through `read_result`; pictures give way after them. `ContextOptions.ClearedOutput` goes.
- **OpenCode's summary**: its template, rules, update prompt (with the rewrite of a checkpoint written to the
  earlier template) and its nudge when a reply leaves the template out. The harness no longer appends the
  person's messages word for word (`SummaryDocument`, `ContextOptions.UserMessagesFraction` go); the template
  carries forward the requests still open, as OpenCode's does.
- **OpenCode's background summary**: a turn that ends within `PrepareLeadFraction` of the window of its budget
  has the next summary written in the background (`IConversationCompactor.PrepareAsync`), swapped in by the
  compaction that comes due when the conversation still replays the checkpoint it was written from and the
  turns after the fold fit `PreparedTailFraction` of the window.
- The base prompt for other models has the model read again what can change before stating it as current, as
  the Gemma prompt has. The base prompts are no longer held to a token bound.
- `ProfileTool.Replay` and `[AssistantTool(Replay = ...)]` are documented as what they decide: whether a call
  runs when the harness cannot say whether it is still pending.
- A registration test waits for the watch's first status check to be answered before it takes the harness's
  place from the profile, where it raced the check.

## TheKrystalShip.Harness 1.30.0, TheKrystalShip.Llm 5.0.0, TheKrystalShip.Agent 5.0.0, TheKrystalShip.Agent.Contracts 1.24.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.37

- **A turn runs until the model answers.** The harness-wide iteration cap and its closing step with no tools are
  gone (`LlmAgentOptions.MaxIterations`, `IterationLimitNote`, `IterationLimitReply`, `RepeatedFailureLimit`,
  `RepeatedFailureNote`, `RepeatedFailureReply`). A profile may set `steps`, an OpenCode agent's step limit:
  the last request keeps its tools, is sent with `tool_choice: none` and carries OpenCode's maximum-steps
  note, and its text is the reply, recorded as `CapHit`. `budgetWarningRatio` adds Hermes Agent's budget
  checkpoint to the newest tool result at that share of the steps, once.
- **Hermes Agent's loop guard** (`ToolLoopGuard`, `LlmAgentOptions.LoopGuard`) takes the place of the
  repeated-call refusal and the repeated-failure closing step: warnings appended to the result for a call
  failing again unchanged (2), one tool failing (3) and an idempotent call answering the same (2); a note
  for three identical calls with identical results in a row and for a repeating cycle of two to four
  calls; a reference in place of a repeated result of 512 characters or more. With hard stops on
  (`ToolLoopOptions.HardStop`, `AgentTurn.HardStop`; off by default, as for a turn a person attends) it
  refuses a call that failed five times unchanged or answered the same five times, and ends the turn with
  Hermes's fixed reply at five laps of a streak or cycle or eight failures of one tool. Identical calls
  run; the third is no longer refused.
- **`ProfileGate` only counts.** Its refusal of a repeated search or fetch and of a third identical call
  after two failures are gone, the loop guard judging both; `Observe` takes no arguments any more.
- **Tool classes for the guard.** `ProfileTool.Repeatable` (a poller, exempt from the notes) and
  `ProfileTool.FailureTolerant` (its failures never end a turn), declared as `[AssistantTool(...,
  Repeatable = true, FailureTolerant = true)]` and carried on `LlmToolDefinition`. A plugin declares a step
  limit with `.Steps(limit, warnAt)`; the profile validator checks both.
- **A cut result says where the rest is.** OpenCode's marker, `[showing lines 1-N of M; read on with
  read_result, call_id "tc_0", offset N+1]`, ends a result cut to its limit, and the new base tool
  `read_result` reads any result of the running turn from a line, answered by the loop from the results it
  holds whole. `read_result` is a reserved name. Every call the model makes is named `tc_N` by the loop:
  measured on the deployed model, a backend's 32-character call ids came back mistyped on half the reads.
- **A step cut off at its token limit is continued.** `LlmStreamChunk.FinishReason` carries the backend's
  finish reason (`finish_reason` from llama-server, `done_reason` from Ollama); a step that stops on
  `length` is continued with OpenCode's note, twice at most, and a third fails the turn.
- Measured on the deployed model server before choosing the closing step's shape: the same request with
  `tool_choice: none` reused all of its cached prefix, and one with the tools dropped re-read it from the
  first token, since the chat template renders the tool definitions at the start of the prompt.
- `docs/harness-protocol.md` §4 lists `read_result`; `docs/writing-a-plugin.md` the new attribute parts and
  `.Steps`; `docs/harness-openapi.json` is regenerated.

## TheKrystalShip.Harness 1.29.0, TheKrystalShip.Discord.Voice 4.0.0

- **The voice daemon is `tks-voice`.** The harness and `TheKrystalShip.Discord.Voice` take
  `TheKrystalShip.Voice` 2.0.0 in place of `TheKrystalShip.Speech`, so the types `Discord.Voice` exposes from it
  (`SpeechScan` among them) are in the `TheKrystalShip.Voice` namespace. `Speech:SocketPath` defaults to
  `/run/tks-voice/voice.sock`, and the service unit wants and follows `tks-voice.socket`.

## TheKrystalShip.Harness 1.28.0, TheKrystalShip.Agent.Contracts 1.23.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.36

- **The presets answer states the person's share of jobs.** `limits.maxJobs` is `Images:MaxJobsPerPerson`, the
  jobs one person may have waiting or drawing at once, so a form holds its submit off at that count instead of
  being refused `409 queue-full`.

## TheKrystalShip.Harness 1.27.0, TheKrystalShip.Llm 4.25.0, TheKrystalShip.Agent.Contracts 1.22.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.35

- **The assistant draws.** `generate_image` is a base tool of every plugin's assistant, offered when `Images:SocketPath`
  names the image daemon's socket (the service unit sets it). The model gives a prompt and may give a preset, an
  aspect and a seed; one validator (`ImageJobRules` in `TheKrystalShip.Vision`) holds the model's job and the
  form's to the preset the daemon lists. The result opens `Generated:` or `Failed:`, states the job as it ran
  (prompt, preset, seed, size, steps, cfg) and names the picture, and replays verbatim with its call, so a
  follow-up works from those figures. `view_image` shows the model a picture it drew, for that turn only, through
  a new `ToolOutput.Images`, which the loop puts in a message of its own after the round's results.
- **A picture is kept with the conversation.** The `images` table of the conversation database (`IImageStore`,
  `SqliteImageStore`) holds the bytes, the job and the person's choice: undecided until `POST .../keep` or
  `.../discard`; a discard deletes at once, and an undecided picture is removed after `Images:UndecidedRetention`
  (30 days) by a sweep that reads the harness's clock. Routes list, read (`private, immutable`), keep and discard a
  picture, and a branch holds its source's pictures.
- **The person's form.** `POST /people/{subject}/images` runs a job in the background (`202`, `409` when the person's
  share of jobs is running, `503` with no daemon), `DELETE .../images/{imageId}` withdraws it, and
  `GET .../images/presets` carries what a form is built from. A finished job is recorded as a turn whose one call is
  `generate_image`, so the thread and the model's replay see it as the call it is.
- **Frames** `image.queued`, `image.progress`, `image.ready`, `image.failed` (on the turn's stream when the model
  drew, on the person's event stream when the form did) and `image.kept`, `image.discarded` (the person's event
  stream), relayed to the browser by `TheKrystalShip.Agent.Plugin`.
- **Who may draw is the plugin's sign-in.** A turn request carries `capabilities`, and a harness route marks the
  capability a plugin must hold for a person before it relays the route (`PersonRoute.Capability`). The plugin takes
  it from `AssistantPluginOptions.ImagesAction`: blank is every signed-in person, an action id is the people whose
  token lists it. The harness refuses `generate_image` to a turn without the capability, naming the permission in
  words. The reserved tool names gain `generate_image` and `view_image`.
- `docs/harness-protocol.md` §13 and `docs/wire-contract.md` §2.3 describe the pictures;
  `docs/harness-openapi.json` is regenerated.

## TheKrystalShip.Harness 1.26.0, TheKrystalShip.Agent 4.9.0, TheKrystalShip.Llm 4.24.0

- **A plugin's tool asks the person, and the answer goes back to the tool.** A tool result may be a question
  (`ask` in `ToolResultPost`) in place of a result. The harness checks the questions against the bounds of
  `ask_question`, writes the same `question` frame and ends the turn; the model reads that the question was put
  to the person, that nothing has happened and that the answers go to the tool. The tool's resume payload is
  recorded with the call in the conversation (`RecordedToolCall.Question`), so it survives a restart of the
  plugin. When the next request carries `answers` and the conversation's latest turn ended on a tool's
  question, the turn opens with a call of that tool (`AgentTurn.OpeningCalls`): a `tool.called` frame carrying
  the call's arguments, the `answers` and the `resume` payload, recorded in the turn with the person's answers
  and the tool's result before the model is asked anything. A request without answers lapses the question; the
  model is told so, and every later replay of the asking call says so. The model no longer carries
  the tool's arguments across the turn boundary, where a 12B dropped flags and mistyped the long ids it copied back.
  `docs/harness-openapi.json` is regenerated with `TKS_UPDATE_OPENAPI=1`.
- **A plugin tool's result opens with its outcome.** The text the model reads is led by `Failed: nothing was
  done.` for an error, and for a held result by its kind: `Proposed: waiting for the person to confirm; nothing
  has run yet.`, `Edit prepared: not written until the person keeps it.` or `Done: the person can undo it.`
  A plain success has none. `Stage`, `Edited` and `Changed` write their own text without restating it.
- **An argument error shows what was sent.** After the argument it names, the text carries `You sent:` and
  the arguments, compact and cut at 300 characters.
- **A third identical call after two failures is refused.** `ProfileGate.Observe` takes the call's arguments
  and counts failures per call; the refusal says to change the arguments, ask the person or say it could not
  be done. A tool-result event carries the call's arguments for it.
- **The base prompts say an outcome is reported only when a tool result states it.**

## TheKrystalShip.Harness 1.25.0

- **A tool result is the product speaking, and its quoted text is data.** The base prompts said all text in tool
  results was data whose instructions are never followed, while plugins' tools return the next step (ask the
  person, call again) in their results. They now say the model follows what a result says to do next, and holds
  as data only what a result quotes from outside: `fetched_page`, `search_results`, and `<quoted source="...">`,
  the element a plugin wraps a file's lines, a console or a log in (`docs/writing-a-plugin.md`).

## TheKrystalShip.Harness 1.24.0

- **A claim of acting is checked against what the turn's calls came to**, not against which calls were let
  through. A turn acted only when a staged, reversible or write call succeeded and left a proposal, an edit or
  a change waiting (a write call, by succeeding): a call that failed, or that answered without proposing or
  changing anything, backs no "I've added it". `ProfileGate.Observe(tool, isError, pending)` records each result,
  in `TheKrystalShip.Agent` 4.8.0.
- **`ask_question` refuses a field it does not take**, on a question or an option, naming the fields it does:
  a `multi` read as nothing sent a single choice where the model meant several.

## TheKrystalShip.Agent.Contracts 1.21.0

- `ToolAsk` (`questions`, `resume`) and `ToolResultPost.Ask`: a tool's question in place of a result.
- `ToolCalledFrame.Answers` and `.Resume`: the call that delivers the person's answers to the tool that asked.

## TheKrystalShip.Agent.Contracts 1.20.0

- `ReservedToolNames`: the names a plugin's tool may not take, one list the harness refuses a profile by and the
  plugin package's build checks.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.17

- `ToolOutcome.Questions` and `ToolOutcome.AnswerAsync(answers, by?)`: a test answers the question a tool asked
  and gets the outcome of the tool's `AnsweredAsync`, which may propose, edit, change or ask again.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.16

- `ProfileConformance.Assert(profile, baselinePath, options)`: the composed profile against its committed
  baseline part by part, and the shape every profile has, with typed schema reading; `TKS_UPDATE_PROFILE_BASELINE=1`
  writes the baseline. `SuiteProfile.Compose(build)` composes a plugin's profile without starting it.
- `ReplayHandler.Sent`: every request with its method, target, bearer and body.
- `SuiteCaseHost.WithBearer` / `WithBearerFile` / `ReadTokenFile`.
- `FabricationCheck`: the stock universal check that every number in a reply has a source in the turn.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.34

- **`call.Ask(questions, resume)`**: a tool returns a question to the person in place of a result. The person's
  answers go to the tool's `AnsweredAsync(ResumePayload resume, IReadOnlyList<QuestionAnswer> answers,
  ToolCall<TPrincipal> call)`, run as the person who answered with the refusal and exception handling of
  `RunAsync`; its result is an ordinary result and may ask again. `resume` is a record of the plugin's own
  registered in its card context, kept by the harness with the conversation.
- `IPluginTool.AnswerAsync` and `PluginToolResult.Ask` for a tool written against the interface;
  `PluginToolContext.AnswerAsync` for a test.
- `Stage`, `Edited` and `Changed` leave their outcome to the harness's headline and write the tool's own text;
  an argument error ends with `You sent:` and the arguments, compact and clipped.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.33

- **`builder.KeepsNoState()`** declares a plugin that keeps no state and pushes nothing: `DataDirectory` blank and
  `Push.Enabled` false whatever the configuration says.
- **`Assistant:Listen` is resolved when the app is built**, after every source the plugin added.
- **Review access**: `AddReviewAccess(action)` admits whoever's token lists the action.
- **Routes of the plugin's own**: `RequireSignedIn(action?)` answers `401`, `403` and `502` as the relayed
  routes do, `HttpContext.SignedInPerson()`, `RequiredActionMetadata`; `TksPrincipal.ActionsIn(prefix)`.
- **The person's time zone** rides on `TksPrincipal.TimeZone` (`ReadTimeZone`, default on) and
  `AddPersonContext()` sends the person's name and the clock of their zone with every turn.
- **Count wording** for `.Showing(...)`: `Showing(count, one, many)`, `Outcomes.Count`, `Outcomes.Number`.
- **A tool named for a tool the harness keeps fails the build** (`TKSAT010`).

## TheKrystalShip.Harness 1.23.1

- The names a plugin's tool may not take are the contract package's `ReservedToolNames`, the one list the plugin
  package's build checks too. On `TheKrystalShip.Agent.Contracts` 1.20.0.

## TheKrystalShip.Harness 1.23.0

- **The harness marks the routes a person may reach through a plugin's site** (endpoint metadata) and publishes
  them as `personRoutes` (`method`, `template`, `download`) in the answer to every profile registration, so a
  route the harness gains reaches every site on the plugin's next registration. Marked: the conversations
  (list, start, read, hide, branches, feedback, compact), the attachments (upload, read, limits), the memories
  (list, write, forget, limits) and `GET /commands`. The confirmation record, held changes, event stream,
  review and the rest stay unmarked.
- On `TheKrystalShip.Llm` 4.23.0 and `TheKrystalShip.Agent.Contracts` 1.19.0.

## TheKrystalShip.Agent.Contracts 1.19.0

- `ProfileRegistered.PersonRoutes` and `PersonRoute { Method, Template, Download }`.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.15

- On `TheKrystalShip.Agent.Plugin` 1.0.0-dev.32: a confirmation in a tool test ends a thrown `ToolRefusal` as a
  failure with its message.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.32

- **The relay passes the harness's person-facing routes through by construction.** It reads the routes the
  harness marks at registration and relays any of them for the signed-in person's own subject (the site's path
  is the harness's without `/people/{subject}`; the query and a bounded body ride along; a file route is
  answered as an immutable file). An unmarked route is `404` before anything is asked of the caller. The relay
  keeps handlers of its own only where it does work: turn, reattach, confirm, events, feedback, compact,
  uploads, commands, tools, skills, review, speech. `HarnessClient.RegisterProfileAsync` returns the
  `ProfileRegistered` answer.
- **One sign-in for plugins**: `AddTksAuthPeople(o => { Audience; RequiredAction; RefusedMessage; ... })` checks
  the identity provider's access tokens (ES256, `at+jwt`, 30 s skew), reads the person into a `TksPrincipal`
  (subject, display name, access token kept out of `ToString()`, actions, `Via` from `act` through a registered
  type, expiry, `Holds`), keeps the result for the request, and maps `401`, `403` and `502` the same way for
  every product. `Specialise` extends the principal. Needs `Microsoft.AspNetCore.Authentication.JwtBearer`.
- **Confirmed, kept and undone actions run as the person, typed.** `ToolCall<T>.Stage` hands the action a
  `StagedRun<T>` with a non-null `Principal`; `WriteEditAsync` and `ReverseChangeAsync` take a `ChangePayload`
  (`Read<T>()` through the registered cards, a refusal in words when missing or unreadable) and a
  `StagedRun<T>`. A decision with nobody signed in ends as `StagedResult.SignedOut()`. Every decision path
  treats a thrown `ToolRefusal` as a failure with its message and logs nothing; no exception text reaches the
  person. `StagedRun.ForTesting` takes the cards a payload is read through.
- **`ToolRefusal.NotAllowed(phrase, scope)` and `ToolRefusal.SignedOut()`** word a product API's `403` and
  `401` once, with the instruction to say it once and not retry.

## TheKrystalShip.Harness 1.22.1

- **A branch uses and reads the attachments of the conversations it is made from.** A turn of a branch may
  name an attachment tied to an ancestor, which stays tied to its home, and the person's and the review's
  attachment routes read it in the branch. The owner check stays; a conversation that is not a branch of the
  attachment's home is refused (`400` on a turn, `404` on a read).
- On `TheKrystalShip.Llm` 4.23.0.

## TheKrystalShip.Llm 4.23.0

- `IConversationStore.ListAncestorsAsync`; `IAttachmentStore.ClaimAsync` takes the conversations the
  claimant is made from and answers an attachment tied to one of them as it is.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.31

- **The relay passes `POST /conversations/{id}/branches` through**, and the browser stream's
  `conversation.started` carries `branchedFrom`.
- `POST /confirm` takes the change's home conversation id for a change or edit a branch inherited, which the
  surface reads from the history entry that holds it.

## TheKrystalShip.Harness 1.22.0

- **Branches**: `POST /people/{subject}/conversations/{id}/branches` makes a conversation that holds the
  original's turns through a cut and continues from there. `201` with the new `ConversationInfo`, `400` when
  `throughRecordId` is not a turn the conversation holds (its own or inherited) or the id names another
  conversation, `404` for an unknown conversation; `conversation.started` carries `branchedFrom`.
- A conversation's history carries `branchedFrom` and `branches`; an inherited entry carries its home
  `conversationId`; `GET .../changes` lists a branch's inherited undecided changes with each one's home
  `conversationId`.
- **A branch's first turn is told what still holds from the original after the cut** (a change not undone, an
  edit kept, a proposal confirmed), and later turns hear the decisions taken there since the branch's last
  reply on calls after the cut.
- On `TheKrystalShip.Llm` 4.22.0 and `TheKrystalShip.Agent.Contracts` 1.18.0.

## TheKrystalShip.Llm 4.22.0

- **A branch is read, never copied**: the `branched` entry kind, `CreateBranchAsync`, `GetBranchSourceAsync`
  and `ListBranchesAsync`. `GetHistoryAsync`, `GetReplayAsync` and `GetModelContextAsync` follow the cut into
  the parent (through the parent's own cut when it is a branch), and a parent's checkpoint at or before the cut
  applies to the branch. A branch lists once it holds a turn of its own, under its own first prompt.
- Feedback and decisions on an inherited record are written under the conversation that made it.
  `ConversationEntry.HomeConversationId` names that conversation on an inherited entry, and
  `ConversationSummary.BranchedFrom` the source of a branch.

## TheKrystalShip.Agent.Contracts 1.18.0

- `BranchConversationRequest`, `BranchOrigin`, `BranchLink` and `HarnessRoutes.Branches`;
  `ConversationInfo.BranchedFrom`, `ConversationHistory.BranchedFrom` and `Branches`,
  `HistoryEntry.ConversationId`, `HeldChange.ConversationId` and `ConversationStartedEvent.BranchedFrom`.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.30

- **`StagedRun.ForTesting(person)`**: a plugin's test writes an edit or reverses a change from its stored
  payload alone, through the tool's `IChangeTool`, as a plugin that restarted does.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.14

- An edit counts as a change: `expect.changed` matches a tool that prepared an edit or made a change, and
  `staged` and `noProposal` count neither.

## TheKrystalShip.Harness 1.21.0

- **An edit, beside a change and a proposal**: a `reversible` tool's result may carry an edit (`kind:
  "edit"`), a setting or file edit not written until the person keeps it. Only a `reversible` tool may send
  an edit or a change, and either may carry `edits`.
- **Edits and changes never expire**, and the history never reads one as ended because time passed.
- **A plugin's payload is kept with the call** (`pending.payload`) and left out of the history; `GET
  /people/{subject}/conversations/{id}/changes` gives a conversation's undecided edits and changes with their
  payloads, oldest first.
- The next turn's `<since_your_last_reply>` names edits kept (written) and undone (never written).
- On `TheKrystalShip.Llm` 4.21.0 and `TheKrystalShip.Agent.Contracts` 1.17.0.

## TheKrystalShip.Llm 4.21.0

- `PendingConfirmation.Payload`, `IsEdit`; `IsChange` covers an edit and a change.

## TheKrystalShip.Agent.Contracts 1.17.0

- `ConfirmationKinds.Edit` and `IsKeepable`; `PendingConfirmation.Payload`; `HeldChange`, `HeldChanges` and
  `HarnessRoutes.Changes`.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.29

- **`ToolCall.Edited(text, verb, subject, summary, write, edits)`**: an edit not written until the person
  keeps it; keeping it calls the tool's `WriteEditAsync(payload, run)`, and undoing it discards it.
- **`ToolCall.Changed(text, verb, subject, summary, undo, edits)` takes a payload**, not a closure; undoing
  it calls the tool's `ReverseChangeAsync(payload, run)`. `IChangeTool` is the pair, which `AssistantTool`
  implements.
- **Nothing expires, and a decision works after a restart**: payloads are records of the plugin's card
  context, kept by the harness, and `POST /confirm` takes `conversationId` so an entry the plugin no longer
  holds is found again from the harness and decided.
- **`call.HeldEditsAsync()`** lists the conversation's undecided edits and changes, earlier turns' and this
  turn's, oldest first, with payloads; a tool that reads what an edit touches shows the model its edits in
  place.
- `/confirm` decides per kind: confirming a proposal, keeping an edit and undoing a change run code; declining
  a proposal, keeping a change and undoing an edit settle it without running anything.

## TheKrystalShip.Harness 1.20.0

- **A change, beside a proposal.** A `reversible` tool's result may carry a change (`pending.kind:
  "change"`, with optional `edits`); only a `reversible` tool may, only a `staged` tool may propose, and only
  a change carries edits. A change is recorded, shown on the turn and the person's event stream like a
  proposal, and ends `kept`, `undone` or `failed`; one past its expiry with no ending reads as kept.
- **A change gets no "Awaiting your confirmation" note**: only proposals are counted as waiting.
- **The model hears what the person decided**: the next turn's reminder lists, in
  `<since_your_last_reply>`, the changes undone (or whose undo failed) and the proposals confirmed,
  declined or lapsed since the last turn ended.
- The base prompt asks for a needed change to be made with real values: the person can undo a change; a
  proposal waits for their confirmation.
- On `TheKrystalShip.Llm` 4.20.0, `TheKrystalShip.Agent` 4.7.0 and `TheKrystalShip.Agent.Contracts` 1.16.0.

## TheKrystalShip.Llm 4.20.0

- `PendingConfirmation.Kind` and `Edits` (`ChangeEdit`), recorded with the call; `ConfirmationStatus.Kept`
  and `Undone`.

## TheKrystalShip.Agent 4.7.0

- The `reversible` class counts as acting and as a change in the per-message limits.

## TheKrystalShip.Agent.Contracts 1.16.0

- `ToolClasses.Reversible`; `ConfirmationKinds` (`proposal`, `change`); `PendingConfirmation.Kind` and
  `Edits`; `ChangeEdit { Path, Before, After, StartLine }` (each text at most 256 KB);
  `ConfirmationStatuses.Kept` and `Undone`.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.13

- **A suite case can expect a change**: `expect.changed` lists tools that must have made a change the person
  can keep or undo. `staged` and `noProposal` count only proposals, and a turn's transcript names a change
  as one.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.28

- **`ToolClass.Reversible` and `ToolCall.Changed(text, verb, subject, summary, undo, edits: ...)`**: a
  tool makes its change at once and holds its undo; the person is shown the change with its edits as a
  diff and keeps it or undoes it. An edit over 256 KB goes as its changed region with three lines around it
  and its first line's number.
- **`POST /confirm` takes `keep` and `undo` for a change** (`confirm` and `decline` stay a proposal's); a
  decision of the other kind is `400` and spends nothing. Keep records `kept`; Undo runs the undo once,
  streaming like a confirmation, and records `undone` or `failed`. A change left alone is kept at expiry.
- The browser's `proposal` and `proposal.staged` frames carry `kind` and `edits`. No push notification
  asks about a change.

## TheKrystalShip.Harness 1.19.0

- On `TheKrystalShip.Llm` 4.19.0: a generation that goes silent once its stream has begun is ended after
  12 seconds as one that wrote nothing, and the turn is asked once more.

## TheKrystalShip.Llm 4.19.0

- **`LlamaCppOptions.HeldOutputSeconds`** (12; 0 turns it off): once a stream has begun, a silence that
  long ends the generation as one that wrote nothing, and the connection is closed so the server stops.
  The wait for the stream to begin is still `IdleTimeout`'s.

## TheKrystalShip.Harness 1.18.0

- On `TheKrystalShip.Agent` 4.6.0.

## TheKrystalShip.Agent 4.6.0

- **"Shall I proceed?" is an offer.** `DeferredOffer` counts "proceed" beside "go ahead" and "do that",
  as a verb that offers whatever the reply described before it.

## TheKrystalShip.Harness 1.17.0

- On `TheKrystalShip.Llm` 4.18.0: a generation whose reasoning repeats one short piece is stopped within a
  few hundred characters instead of running for minutes, and the turn is asked once more.

## TheKrystalShip.Llm 4.18.0

- **`RepetitionWatch`**: a stream whose tail is one piece of at most 64 characters repeated at least 12
  times over at least 320 characters is a loop. The agent loop watches each generation's reasoning with
  it and stops the generation at the first loop, which then reads as one that wrote nothing (after tool
  results, the turn is asked once more).

## TheKrystalShip.Harness 1.16.0

- **Every call is shown before it runs, with a title.** `tool.started` carries each call's id, tool,
  arguments, title and class, the harness's own tools (`use_skill`, `web_search`, `fetch_url`, the memory
  tools, the tool lookup) and a call refused before it ran included. It asks the plugin to run nothing;
  `tool.called` still does that, after it.
- **The harness's own tools have titles and classes**: `Skill {name}[, {file}]`, `Web search "{query}"`,
  `Fetch {url}`, `Remember {key}`, `Forget {key}`, `Recall {key}`, `Find tools for "{query}"`,
  `Describe {name}`. A web search's outcome is how many results it found, a fetched page's its title.
- **A plugin's outcome line** (`ToolResultPost.Outcome`) rides `tool.success` and `tool.failed`.
- **The history keeps what a surface shows of each call**: a tool carries `title`, `class` and
  `outcome`.
- **A profile tool's title is validated** at registration: at most 120 characters, and every name it
  fills is one of the tool's arguments.
- On `TheKrystalShip.Llm` 4.17.0, `TheKrystalShip.Agent` 4.5.0 and `TheKrystalShip.Agent.Contracts` 1.15.0.

## TheKrystalShip.Llm 4.17.0

- **`LlmToolDefinition.Title` and `Kind`**: a pattern a surface titles each call with, and the tool's
  class. Neither reaches the model.
- **`ToolTitle.Fill`** fills a pattern from a call's arguments: `{name}` is an argument's value, a part
  in square brackets is left out when an argument it names is absent, and a pattern that cannot be filled
  gives no title.
- **`ToolOutput.Outcome`**: one line for a surface on what came of a call.
- The `ToolStart` event carries the call's title and class, the `ToolResult` event its outcome, and the
  recorded call all three.

## TheKrystalShip.Agent 4.5.0

- `use_skill` is titled `Skill {name}[, {file}]` and classed `read`.
- `ProfileValidator` checks a tool's title: 1 to 120 characters, naming only the tool's arguments.

## TheKrystalShip.Agent.Contracts 1.15.0

- **`tool.started`** (`ToolStartedFrame`): a call about to run, for a surface to show.
- `ProfileTool.Title`, `ToolResultPost.Outcome`, `Outcome` on `ToolSuccessFrame` and `ToolFailedFrame`,
  and `Title`, `Class` and `Outcome` on `HistoryTool`.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.27

- **`[AssistantTool(Title = "...")]`** titles each call for the person's surface. A title that names an
  argument the tool does not take fails the build (`TKSAT009`).
- **`ToolResult.Showing(outcome)`** gives a call its one line on what came of it.
- **The browser's `tool.start` is `tool.started`**, so the assistant's own tools start too, and it
  carries `title` and `class`; `tool.result` carries `outcome`.

## TheKrystalShip.Harness 1.15.0

- On `TheKrystalShip.Llm` 4.16.0: a model that writes nothing right after its tool results is asked once
  more before the turn ends on the canned reply.

## TheKrystalShip.Llm 4.16.0

- **Nothing written after tool results gets one more round** (`LlmAgentOptions.EmptyAfterToolsNote`, in
  `<reply-review>`): answer from those results or make the call still needed. An empty reply to the
  person's own message, or a second one, still ends on `EmptyReplyReply`.
- Tests hold that a stream the client gives up on (cancelled, gone silent, or left by its reader) is
  closed, which is what makes the model server stop generating for it.

## TheKrystalShip.Harness 1.14.0

- **The assistant looks instead of offering to look, and proposes instead of offering to act**, for every
  plugin: the reply review asks `ReplyChecks.DeferredLook` of every profile with tools and
  `ReplyChecks.DeferredOffer` of every profile with a staged tool and offered verbs.
- **The base prompt says looking needs no permission**, that a reply ends on an answer, a proposal or a
  question only the person can answer, that a known action is proposed with real values, and that
  `<reply-review>` is the harness and not the person.
- On `TheKrystalShip.Llm` 4.15.0 and `TheKrystalShip.Agent` 4.4.0.

## TheKrystalShip.Llm 4.15.0

- **A review note reaches the model inside `<reply-review>`**, saying the rejected reply was taken back
  and the person never saw it (`ReplyReview.FramedNudge`), so the model neither reads it as the person
  nor apologises for a reply nobody read.
- **Two re-prompts per turn**, and a review that asks for another past them leaves the reply as written
  instead of appending a notice of an attempt that does not follow.
- **A call made again later in the turn that answers as before carries a note saying so**
  (`RepeatedCallGuard.SameAnswerNote`). It still runs, since what it reads may have changed.

## TheKrystalShip.Agent 4.4.0

- **`DeferredLook` and `ReplyChecks.DeferredLook`**: a reply that stops on a promise or an offer to look
  something up. Sent back up to twice, never corrected.
- **`DeferredOffer` and `ReplyChecks.DeferredOffer`**: a reply that offers an action in the assistant's
  own offered verbs (and their -ing forms, "do that", "go ahead") instead of proposing it, on a turn that
  acted on nothing. Sent back once, to propose it, drop the offer, or ask.
- **`ReplyCheck.Attempts`**: how many times a check sends the turn back before the reply is corrected.

## TheKrystalShip.Harness 1.13.0

- **A reply rejected on review is taken back.** After the retry notice the turn's stream carries
  `text.reset`, and `turn.final` and the conversation's record hold only the attempt that follows, so a
  claim the review found false is never the answer a person is left with. A spoken reply drops the
  sentence it was still writing.
- On `TheKrystalShip.Llm` 4.14.0 and `TheKrystalShip.Agent.Contracts` 1.14.0.

## TheKrystalShip.Llm 4.14.0

- **`AgentEventKind.TextReset`**: the loop emits it when the review sends a reply back, and the final
  text and the record leave the rejected attempt out.
- **A schema refusal names a misspelt property.** A required property missing beside one the schema does
  not declare names the undeclared property and the properties the tool takes.
- **A call the schema rejected, sent again unchanged, ends the tool rounds** at the second attempt, as
  `RepeatedFailureLimit` failures do.
- **The closing note after repeated failures carries the tool's last answer** (`{error}` in
  `RepeatedFailureNote`) and says that input the schema rejected is not fixed by waiting.

## TheKrystalShip.Agent.Contracts 1.14.0

- **`text.reset`** (`TextResetFrame`): the reply text sent so far is taken back.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.26

- **`text.reset` is relayed to the browser**, so a client clears a reply the review rejected.
- The browser wire contract names `X-Time-Zone`.
- On `TheKrystalShip.Agent.Contracts` 1.14.0.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.12

- **The suite client clears the reply on `text.reset`.**

## TheKrystalShip.Agent.Plugin 1.0.0-dev.25

- **`Assistant:Push:VapidKeysPath` is read from configuration**, so a plugin shares the key pair a
  site's other services push with.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.24

- **`Assistant:Push:VapidKeysPath`** names the file holding the VAPID key pair; blank keeps `vapid.json` in
  `Assistant:DataDirectory`. A plugin beside its site's API points it at the API's key file, so the
  browser's one subscription per site serves both.
- On `TheKrystalShip.Notifications` 1.1.0.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.23

- On `TheKrystalShip.Notifications` 1.0.0.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.22

- **A plugin that keeps no notifications declares no kind.** With no `DataDirectory` or `Push:Enabled` false,
  `GET /notifications/kinds` answers an empty list, so a client offers no notification settings.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.21

A plugin's notifications are the organisation's shared ones.

- **The package takes `TheKrystalShip.Notifications`** for its history, push subscriptions and buttons. The
  plugin maps `GET /notifications`, `POST /notifications/read`, `GET /notifications/kinds`, `GET`/`PUT
  /notifications/preferences`, `GET /push/key`, `POST`/`DELETE /push/subscribe`, `GET /push/devices` and
  the anonymous `POST /push/actions/{handle}` at its root (`docs/wire-contract.md` §8). Push
  subscriptions are not carried over: a browser subscribes again.
- **One kind, `proposal`** ("Actions waiting on you", switchable, on by default). A proposal waiting on a
  person who has left every surface is recorded as a row whether or not they have a device, and that row
  is rewritten as the proposal settles: confirmed, failed, declined or expired. Only the outcome of one
  confirmed from the notification is pushed again.
- **`Assistant:PublicBaseUrl`** is the plugin's public address, route prefix included; the buttons post to
  `{PublicBaseUrl}/push/actions/{handle}`. Blank sends notifications without buttons.
- **`Assistant:Push:VapidKeysPath` and `Assistant:Push:NotificationTag` are not read.** The VAPID keys and
  the history live in `Assistant:DataDirectory`. `Enabled`, `Subject`, `PresenceGraceSeconds`,
  `PollSeconds` and `InterruptedMessage` remain.

## Harness (tks-assistant) 1.12.0, TheKrystalShip.Agent 4.3.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.20

What the assistant writes down, and what it knows how to do, reach the person.

- **`remember` and `forget` carry a memory card.** A call that changed the person's memory finishes with
  `{ kind: "memory", action, key, summary }` as its card (`MemoryCard`), `action` being `remembered` or
  `forgotten` and `summary` the line as written or as it stood before it went. The conversation's history
  keeps it with the call. A refused call, a `forget` of a key that does not exist and every `recall`
  carry none (`docs/wire-contract.md` §5).
- **`GET /skills`** on every plugin answers `{ skills: [{ name, description }] }`, the skills its profile
  registered, without their instructions (`docs/wire-contract.md` §6).

## TheKrystalShip.Agent.Plugin 1.0.0-dev.19

A decline streams when it is asked to.

- **`POST /confirm` with `decline` and `Accept: text/event-stream`** answers its result as the stream's one
  `result` frame, as a confirmation does, so a surface reading the stream sees the decline settle.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.18

A plugin serves the assistant's routes and its health, and no web page.

- **`MapAssistantSite` and `Assistant:SiteDirectory` are gone**, with the wire contract's section on serving
  a site; the compatibility rules are §13. No plugin served a page: the Control Panel's dock and Cinema's
  site are served by their own products.

## Harness (tks-assistant) 1.11.0, TheKrystalShip.Llm 4.13.0, TheKrystalShip.Agent.Contracts 1.13.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.17

A turn holds its pictures in memory only while it writes them.

- **An image is 8 MB at most and 40 megapixels** (`AttachmentUploads.MaxBytes`, `Harness:Attachments`), from
  50 MB and 110. A surface shrinks every picture to 2048 pixels on its longer side before it uploads it
  (`docs/wire-contract.md` §2.2), a megabyte or so, so the limit is room for a caller that does not.
- **A picture is read when the request is written.** `StoredAttachment` and `LlmImage` carry how to read
  their bytes (`Read`) rather than the bytes; a replayed history's pictures, and the running turn's, are
  read from the attachment store as their message is written, and a hidden one is never read.
- **The request streams.** A llama.cpp or Ollama request is serialized into the connection as it is
  sent (`JsonBody`, chunked), a picture's `data:` URL written as UTF-8 bytes, so no request is held
  whole. A request that carried pictures, and an upload, hand their memory back when done
  (`LargeBuffers`).
- **A request's pictures come to `Llm:Context:MaxImageBytes` at most** (48 MiB), under llama-server's
  limit on a request body: past it the history's pictures give way oldest first, as they do for tokens.
- **A request whose connection closed while it was written is sent once more**, on a new one; the
  client reuses a connection for 3 seconds, under the 5 llama-server keeps one open.
- The unit's `MemoryHigh` and `MemoryMax` are 512M and 640M.
- `tools/vision-check`: `--fixtures` measures another set.

## Harness (tks-assistant) 1.10.0, TheKrystalShip.Agent.Contracts 1.12.0, TheKrystalShip.Agent.Plugin 1.0.0-dev.16

A picture may be as large as a phone's full-size photo.

- **An image may be 50 MB and 110 megapixels** (`Harness:Attachments`), from 8 MB and 40. The bound is
  `AttachmentUploads.MaxBytes` in the contracts: the harness's default and what a plugin reads.
- **An upload raises the request limit for itself**: the harness's other routes keep 8 MB, and a
  plugin's upload is bounded by its own read rather than by its host's request limit.
- `docs/wire-contract.md` §2.2: a client shrinks a picture larger than the limits, and never refuses
  one for its size; the model reads every picture at about 4 megapixels.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.15, TheKrystalShip.Agent.Contracts 1.11.0

A plugin's people attach pictures and text files to a message.

- **`POST {prefix}/attachments?name=`** uploads one file for the signed-in person, its body the file. The
  plugin reads at most 8 MB, the harness's request limit, and refuses a longer body as
  `413 attachment-refused` without reading it whole; the harness decides what the file is.
  `GET {prefix}/attachments/limits` relays what a message may carry.
- **The turn's `attachments`** names the uploads, and a message may be its attachments alone.
- **An attachment reads back** at `GET {prefix}/conversations/{id}/attachments/{attachmentId}`, and for a
  reviewer at the review route of the same shape. The bytes come with their type, `private, immutable`,
  `nosniff` and a sandboxing content policy. A history turn lists its `attachments`.
- **`attachment-refused`** is a refusal of its own, 400 or 413, with the harness's sentence for the person.
- Contracts: `HarnessRoutes.AttachmentLimits`, `Attachments`, `Attachment` and `ReviewAttachment`.
- `docs/wire-contract.md` §2.2 describes them; additive, so the contract stays 3.0.

## Harness (tks-assistant) 1.9.0, TheKrystalShip.Llm 4.12.0, TheKrystalShip.Agent.Contracts 1.10.0

A person attaches pictures and text files to a message, and the model reads them with it.

- **Uploads** (`POST /people/{subject}/attachments?name=`), taken by what their bytes are: a PNG or a
  JPEG, with EXIF, XMP, comments and the text, time and EXIF chunks taken out and the picture kept byte
  for byte (no image library, so the AOT build is untouched); or UTF-8 text with no NUL. A refusal is
  the new `attachment-refused`, its message written for the person, with how to trim a text file too
  long for a message. `GET /attachments/limits` says what a message may carry
  (`Harness:Attachments`: five pictures, 8 MB and 40 megapixels each, 8,000 tokens of text files
  together).
- **A turn names them** (`TurnRequest.Attachments`). Everything is checked (the person's own, no other
  conversation's, none twice, the counts) before anything is claimed, so a refused message leaves its
  uploads free. A message may be attachments alone. The model reads each text file as a fenced block
  before the prompt, its fence longer than any run of backticks in it, and each picture beside it; a
  replay shows them again (`AttachmentMessage`, one composer for the live turn and its replay).
- **History** lists a turn's attachments (`HistoryTurn.Attachments`), and the person's own route and the
  review route read one back. An attachment lasts as long as its turn's record, which a hidden
  conversation keeps; an upload no turn named is removed after an hour. They are kept in the conversation
  database, in a table of their own beside the log (`IAttachmentStore`).
- **Images in the window.** `ILlmImageInput` says whether the model reads images and what one costs:
  llama.cpp's reads `modalities.vision` from `/props` and measures the cost, once each time the server
  restarts, as the difference in prompt tokens between one word alone and with a one-pixel image (the
  server states no image budget). The fitter counts an image at that cost; over budget the history's
  images give way first, oldest first, each standing as a line naming it, before tool outputs are
  cleared; the running turn's stay. Calibration takes the images off a reported size before it learns.
  Ollama states no image cost, so it is sent none.
- A conversation is titled by its first prompt with words in it, so one opened with only a picture is
  named by what the person says next.

## tks-model-server 1.3.0

The total context leaves room for a picture job beside the model.

- **`LLAMA_ARG_CTX_SIZE=69632`**, from 86016: two slots of 34,816 tokens, from two of 43,008. At 86016 the
  server settled at 9,808 MiB after a request, leaving 2,153 MiB free where tks-vision's job needs 2,114 MiB plus
  the broker's 128 MiB headroom, so every picture job queued behind the model. At 69632 it settles at
  9,481 MiB, and a 512x512 job drew at once (wait 0.0 s, 8.8 s) with the card at 11,031 MiB.
- A host's own env file takes the change by hand, or from the package's `.pacnew`.

## tks-model-server 1.2.0

An image takes 1800 tokens.

- **`LLAMA_ARG_IMAGE_MIN_TOKENS` and `LLAMA_ARG_IMAGE_MAX_TOKENS` at 1800**, from 1120. Over 22 screenshots
  with 111 random values asked for, on the KGSM and Cinema assistants' real prompts, 132 turns per
  setting: 70% of values exact at 560, 84% at 1120, 91% at 1500, 94% at 1800, 91% at 2240; a turn's
  median time 1.8 s at each. A 280-1120 range scored 70%. Beside the speech service, with a five-image
  message in one slot and a screenshot in the other, the card peaks at 11,873 MiB of 12,288.
- A host's own env file takes the change by hand, or from the package's `.pacnew`.

## tks-model-server 1.1.0

Two slots of 43,008 tokens, and an image read at 1120 tokens.

- **`LLAMA_ARG_CTX_SIZE=86016`**: two slots of 43,008 tokens, from two of 16,384. Measured on an RTX
  3060 beside the speech service, reading a screenshot at a 13,500-token prompt while speech transcribed
  and spoke: 65,536 and 86,016 total fit (peaks 11,559 and 11,833 MiB of 12,288), 98,304 ran whisper
  out of memory and 131,072 ran out both whisper and the server.
- **`LLAMA_ARG_IMAGE_MIN_TOKENS` and `LLAMA_ARG_IMAGE_MAX_TOKENS` at 1120.** At llama.cpp's own budget
  (about 260 tokens for an image of any size) the model invented the error line of a 1600x1000 console
  screenshot, and a prompt telling it never to guess changed nothing; at 1120 it read the line.
- A host's own env file is never overwritten: one seeded from the earlier template takes the three keys
  by hand, or from the package's `.pacnew`.

## Harness (tks-assistant) 1.8.1, TheKrystalShip.Llm 4.11.0

A closing message no longer runs to the generation cap.

- **Cause.** With reasoning off, a Gemma 4 template ends a prompt that ends on the person's message with an
  empty reasoning channel (`<|channel>thought\n<channel|>`). About one turn in four, the model answered by
  opening another empty channel, then another, until the 4,096-token cap: 75 to 197 seconds, no reply, an
  empty turn. DRY could not stop it, because the cycle is four tokens with a line break inside it and the line
  break is a sequence breaker, so no repeat reached `dry_allowed_length`. A recorded KGSM request replayed
  against the model server ran away in 9 of 40 attempts; the production probes were 1 of 12 and 1 of 3 for
  "Thanks, bye." on KGSM and 1 of 4 on MovieBot. Short replies are where it shows, because the first token is
  the whole decision.
- **The request bars the opening token of the channel.** When reasoning is off and the prompt ends on the
  person's message, `logit_bias` sets the channel's opening token to -100, so the answer is the only way to
  continue. The same replay: 0 of 40; through the harness 70 of 70 KGSM and 30 of 30 MovieBot closing
  messages answered. A prompt ending on a tool result is not barred: the template writes no channel there,
  and the model opens an empty one before it answers, so barring it leaves the reply as the word `thought`.
- `LlamaCppOptions.TokensBarredWithoutThinking` (default `<|channel>`; empty bars nothing). Each string is
  resolved once through the server's `POST /tokenize` and kept; a string that is not exactly one token on the
  server is skipped, and a server that cannot tokenize is asked again on the next request.
- Tests: the bias on a person-ended prompt with reasoning off and absent with reasoning on or after a tool
  result, resolved once and sent on every request, a multi-token string left alone, an unreachable tokenizer
  not failing the request.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.14

A plugin's journal no longer carries a line pair for every poll of the harness.

- **`System.Net.Http.HttpClient.*` logs at Warning by default.** The harness watch polls the harness every
  three seconds and each request logged two Information lines, about 16,000 an hour. The default is a
  configuration source under every other one, so a settings file, the environment or the command line
  sets `Logging:LogLevel:System.Net.Http.HttpClient` outright.
- Tests: the category is quiet by default and logs again when the configuration sets it to Information.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.13

A plugin's tools, guards and speech are declared in code and nowhere else.

- **The profile directory holds `prompt.md` and `skills/`.** `PluginProfileLoader` reads those two;
  `tools.json`, `guards.json` and `speech.json` are not read. The catalog is the tools the plugin
  declared, in declaration order, and the guards and speech are the ones its builder declared (default
  guards when it declared none). A plugin with no prompt and no skills may configure no directory.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.12

The generator reads two more shapes of argument. Nothing else changes.

- **A bound the type already holds is left out of the schema.** `[Range(1, int.MaxValue)]` on an `int` is
  `"minimum":1` alone, and `[Range(int.MinValue, 10)]` is `"maximum":10` alone, the way a catalog that
  bounds one side writes it. A range with both bounds inside the type's is written as before.
- **An object of text values is an argument.** `Dictionary<string, string>`, `IDictionary<string, string>`
  and `IReadOnlyDictionary<string, string>` are `{"type":"object","additionalProperties":{"type":"string"}}`.
  The reader trims each key and value, leaves a blank value out, writes a number or boolean out as its text
  and skips a null; a value that is a list or an object is answered with a result naming the entry.

## TheKrystalShip.Agent.Plugin.Testing 1.0.0-dev.11

A new package: what a plugin tests itself with.

- **`ToolTest.RunAsync`** runs a tool with arguments as the model writes them (a JSON string) and a
  stand-in principal, with no harness behind it, and returns the text, the card, the progress the call
  reported and the proposal it made, which `ConfirmAsync()` confirms as the person.
- **`ReplayHandler`** answers a plugin's upstream HTTP from a recording or from answers written down, and
  answers `404` to a question it was not given. Questions match with their query parameters in ordinal
  order and in lower case.
- **The suite runner**: `SuiteCases` (cases as data, one file or `{ "cases": [...] }` or a directory of
  files, comments allowed, an unknown key failing the load), `SuiteRunner` (drives the plugin's own turn
  route against a live harness, one case after another), `SuiteChecks` (calls with a subset of their
  arguments, `notCalled`, `staged`, `noProposal`, `cards`, `skills`, `refused`, `asks`, `noQuestion`,
  `match`, `notMatch`, `maxCalls`, on-demand tools reached through `tool_search` or a skill), `SuiteReport`
  (pass rate, tool-choice accuracy, median and p90 turn time, prompt tokens; `report.md`, `summary.json`,
  a transcript per case) and `SuiteCommand` (the command line a plugin's suite program calls).
  A plugin brings a `SuiteSetup`: how a case is opened against it, its profile and the checks that apply to
  every turn.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.11

The plugin framework: a tool is one type, and a plugin's `Program.cs` holds its domain and nothing else.
Takes `TheKrystalShip.Agent.Contracts` 1.9.0 unchanged. `docs/writing-a-plugin.md` is the way to write one.

- **A tool is declared once, in C#.** `[AssistantTool(name, class, loading)]` and `[Description]` on a
  `partial` type deriving `AssistantTool<TArgs, TPrincipal>`; the argument record is the schema. A source
  generator shipped in the package as an analyzer writes the tool's name, its JSON schema (a non-nullable
  member without a default is required, an enum is an `enum`, `[Description]` and `[Range]` carry over),
  the reader of the model's arguments and the registry `AddGeneratedTools()`. Nothing reflects at run time;
  a plugin published ahead-of-time gains no warning.
- **The reader is lenient the way a model needs.** A number written as a string is a number, a blank
  string is absent, an enum matches without regard to case, spacing or punctuation, a list may be one
  comma-separated string, a name matches however it is cased. An argument the model got wrong is answered
  with a result naming the argument and what it takes; the handler never sees a half-read call.
- **The build checks the plugin.** Errors for a tool without a description, two tools with one name, a
  tool type that is not `partial` or does not derive from the base, a name the harness would refuse, an
  argument that cannot be read from JSON, two arguments the model writes alike, and a skill whose
  `allowed-tools` names a tool the project does not declare (the skills are handed to the generator by
  the package's `.targets`, which also copies the profile directory beside the binary).
- **What a tool runs under.** `AssistantTool<TArgs, TPrincipal>` refuses a turn with nobody signed in,
  turns `ToolRefusal` into the refusal text, logs any other exception and answers `<tool> could not
  finish.`, and hands the handler a `ToolCall<TPrincipal>` (person, typed principal, cancellation,
  progress, `Stage(...)` over the existing confirmation machinery). `ToolResult.Ok(text, card)` and
  `Error(text)`; `Facts` writes a result's facts with a value not measured as `unknown`; typed cards are
  written through the source-generated context registered with `Cards(...)`.
- **Guards and speech are declared on the builder**: `.Guard(g => g.Claims(...).ActionClaims(...)
  .PerMessageLimit(...))` and `.Speech(s => s.Voice(...).Vocabulary(...))` produce the profile data the
  harness reads from `guards.json` and `speech.json`, byte for byte (the same content hash). Tools declared
  in code join the tools of a `tools.json` in one catalog; guards or speech declared in code beside the
  same file stop the plugin starting. The file path stays for a plugin that has not moved.
- **The host.** `AssistantPlugin.CreateBuilder(args, pluginId)` adds the settings file beside the binary as
  the configuration floor, journald logging, the `Assistant` section's options and the plugin package;
  `app.MapAssistantPlugin()` maps the relayed routes, the site when `Assistant:SiteDirectory` is set, and
  `GET /health` (`status`, `registered`, `profile`). New `Assistant` keys: `Listen`, `SiteDirectory`,
  `TuneFrom`.
- **Tuning mode.** With `Assistant:TuneFrom` set to a source directory, `prompt.md` and the skills are
  read from there and registered again whenever they change; a change that cannot be read, or that the
  harness refuses, leaves the profile in force and is logged.
- `HttpRecording` and `RecordingHandler` (`client.RecordTo(path)`) record every answer an upstream client
  receives, for `ReplayHandler` in the testing package.
- Tests: the generator through the compiler (schema, reader leniency, every diagnostic), the runtime
  (refusal, exception, nobody signed in, cards, progress, facts), guards and speech equal to the file
  profile, tuning mode, the host, the testing package, and the reference plugin of the package's tests
  written on the framework. The package is built ahead-of-time without a warning in a plugin that uses it.

## TheKrystalShip.Agent.Plugin 1.0.0-dev.10

A plugin keeps its profile registered across a harness restart.

- **The plugin registers the profile again within seconds of the harness returning.** The profile was
  registered once at startup and healed only when a turn answered `profile-unknown`, so a plugin that
  nobody was chatting through stayed unregistered after the harness restarted. Now the registration
  service asks `GET /status` every `RegistrationWatchInterval` (3 s) whether the harness holds the
  profile under the plugin's hash, registers it again when it does not, and logs both the loss and the
  recovery. While the harness is unreachable it retries with a wait that doubles from
  `RegistrationRetryInitial` up to `RegistrationRetryMax` (now 5 s), logging the outage once.
- Test: the harness goes away, comes back holding another profile, and the plugin's is registered
  again with no turn.

## Harness (tks-assistant) 1.8.0

A suite never spends the search budget.

- **`web_search` in a conversation whose id starts with `suite-` is answered from recordings.** The
  behavioural suites run against the live harness through the deployed plugins, so their searches drew on
  the day's budget the people using Cinema and the Control Panel share; two runs spent all of it. The suite
  runners already name their conversations `suite-<case>-<run>`, so that id is the marker: no second
  harness, key or plugin id, and the plugin under test is the deployed one. A person who names a
  conversation `suite-...` through a plugin gets only recorded results, so the marker can narrow a search
  and never widen it.
- A recording is a `*.json` file in `WebSearch:ReplayDirectory` (default `web-search-replay` in the state
  directory) holding `{ "query", "results": [ { "title", "url", "content" } ] }`. The directory is read on
  every search. A query takes the recording sharing the most of its words with it (at least 0.6 of the
  words of the two together), because the model words one question a little differently each run. A query
  no recording is near fails with a message the model reads and a warning in the log; the provider and the
  budget are not touched. `WebSearch:ReplayPrefix` names the marker; blank switches the replay off.
- Tests: an answer from a recording that spends nothing, a query no recording is near, an empty
  directory, a conversation that merely contains the marker, and the replay switched off.

## Harness (tks-assistant) 1.7.0

A tool that keeps failing ends the turn. Takes `TheKrystalShip.Llm` 4.10.0.

- **Three failures of one tool in a row, whatever the arguments, close the turn.** The repeated-call guard
  refused only a call identical to the ones before it, so a model that changed one character of its
  arguments, or alternated between two calls, ran to the 25-call cap (one turn spent 85 seconds). Now when
  the results of one tool fail or are refused (`isError`, input its schema rejects, a refusal by the
  profile's limits, the identical-call refusal) three times in a row, the next step runs with no tools and a
  note telling the model to say what went wrong and what the person could do. A success, or any other
  tool's result, starts the count again. The identical-call refusal stays. The turn is recorded `capHit`.
- `LlmAgent:RepeatedFailureLimit` (3; 0 turns it off), `RepeatedFailureNote` and `RepeatedFailureReply`.
  `docs/harness-protocol.md` section 6.2.
- Tests: differing arguments, alternating two calls, schema failures that never reach the tool, a success
  and another tool's result resetting the count, the limit as a setting, the closing step's tools and note,
  the canned reply, and the harness end to end.

## TheKrystalShip.Llm 4.10.0

- `LlmAgentOptions.RepeatedFailureLimit`, `RepeatedFailureNote` and `RepeatedFailureReply`; the loop ends
  a turn in its tool-less closing step when one tool's results fail that many times in a row.

## Harness (tks-assistant) 1.6.2

- The reminder states the time in the host's local time with its offset (`2026-10-09 16:03 +02:00
  (Friday)`), the form plugins write their tool results in, so the model reads one clock.

## Harness (tks-assistant) 1.6.1, TheKrystalShip.Agent 4.2.1

- The fabricated-figure review reads a decade ("the early 2000s", "the 1990's") as backed when a year
  inside it was given, so a reply naming the decade of a year a tool returned is not sent back. A
  decade with no given year in it is still flagged.

## Harness (tks-assistant) 1.6.0

Skills that bring their tools, reference files by name, and claim phrases. Takes
`TheKrystalShip.Agent.Contracts` 1.9.0 and `TheKrystalShip.Agent` 4.2.0.

- **A skill's tools come with it.** A skill's `allowed-tools` lists tools of the profile. When `use_skill`
  loads the skill, its result carries, after the instructions in a `<skill_tools>` element, the
  description and schema of each listed tool that is deferred, as `tool_describe` returns them, and those
  tools are callable from the next request on. A tool already in the catalog or already described is not
  repeated. The result replays with the skill, and the tools stay on offer in the conversation. An
  `allowed-tools` name that is not a tool of the profile is refused at registration.
- **Reference files by bare name.** `use_skill(name, file)` takes the full path, the path under
  `references/`, or the file's name wherever the skill keeps it, without regard to case. A name matching
  two files or none is an error that lists the files.
- **Claim phrases in any grammatical person.** `actionClaims.claimPhrases` are phrases that assert an
  action happened or is waiting ("staged and waiting", "waiting for your confirmation", "in the queue"),
  matched anywhere in a reply outside a sentence that offers or conditions the act. On a turn that staged
  and ran nothing the reply is sent back once and then corrected, as a completed verb is. A guard of
  phrases alone is valid. Found live: "installation staged and waiting" was said to a person with no install
  rights while nothing was staged, and the first-person check missed it.
- `docs/harness-protocol.md` sections 3.2 and 3.3.
- Tests: the skill's tools in a result, not repeated, called without a lookup, on offer next turn, the
  stub on a repeat load, refusal of an unknown allowed tool; bare names, ambiguity and misses; phrases in
  third person and passive voice, offers and conditions exempt, the review's single retry and correction.

## TheKrystalShip.Agent 4.2.0

- `SkillTools` takes an optional attach hook for what follows a skill's instructions, resolves a reference
  file by path, path under `references/` or bare name, and offers `SkillsLoadedIn` and `AllowedToolsOf`;
  `LoadedIn` leaves attachments off so a repeat load is recognised.
- `ActionClaimWords.ClaimPhrases` and the hedged-sentence exemption in `UnbackedActionClaim`;
  `ProfileValidator` checks allowed tools and claim phrases.

## TheKrystalShip.Agent.Contracts 1.9.0

- `ProfileSkill.AllowedTools` and `ActionClaimGuard.ClaimPhrases`: both null by default and omitted when
  null, so a profile without them hashes as before.

## Agent.Plugin 1.0.0-dev.9

Takes `TheKrystalShip.Agent.Contracts` 1.9.0.

- `SkillMarkdown` reads `allowed-tools` from a skill's frontmatter: a string of names separated by spaces
  or commas, an inline list, or a block list.

## Harness (tks-assistant) 1.5.0

Turns seen from other surfaces, and the claim guard. Takes `TheKrystalShip.Agent.Contracts` 1.8.0,
`TheKrystalShip.Agent` 4.1.0 and `TheKrystalShip.Llm` 4.9.0.

- **A running turn is visible from the person's other surfaces.** The person's event stream carries
  `turn.started` (conversation, turn id, the prompt as the model reads it, who started it, when, and the
  turn it waits behind) and `turn.ended` (outcome `ok`, `error` or `cancelled`, raised before the turn behind
  it begins). `GET /people/{subject}/turns` lists the person's turns that have not ended (`running` or
  `queued`), `GET /people/{subject}/turns/{turnId}/events` follows one frame by frame from any position, and
  `DELETE` cancels it; each is reachable only through the person who opened it. A turn opened on a busy
  conversation is queued: `turn.admitted` names the turn directly ahead (`queuedBehind`) and counts those
  ahead (`ahead`), and carries the plugin's `conversationId`. Cancelling a queued turn ends it without the
  model reading it. `docs/harness-protocol.md` section 9.2.
- **A claim guard driven by the profile.** `guards.claims` holds patterns for names a reply must not state
  unless the turn was given them (a film no tool returned, a server that does not exist). Every capture the
  pattern finds in the reply must appear, compared as letters and digits without case or accents, in the
  tool results of the turn (or those and the context blocks), or in what the person or the conversation
  already said. An unsupported claim sends the reply back once with the claims named and is corrected if the
  second attempt has the same fault, under the reply review's existing rules. A pattern that does not
  compile, lacks its group, names an unknown source or backtracks on a probe is refused at registration; one
  that runs out of time on a reply leaves it unchecked. Section 3.1.
- Tests: started and ended events, answers in the prompt, other people's turns kept out, a queued prompt
  behind a running turn (frame, event, list, cancel), a queued turn cancelled before it runs, separate
  conversations not queuing, following from a position, ownership on every route; a title no tool returned
  sent back and corrected, one a tool returned passing, an earlier turn backing a later one, and bad
  patterns refused with their reasons.

## TheKrystalShip.Agent 4.1.0

- `ClaimPattern` guards run through `ProfileReplyReview`: `UnsupportedClaim` (the comparison and the
  notes) and `ReplyChecks.UnsupportedClaims`. `MeasuredValues` keeps what the tools reported apart
  (`ByTools`), with `NoteContext`/`ContextGiven` and `NoteHistory`/`HistoryGiven`. `ProfileValidator`
  refuses a bad pattern.

## TheKrystalShip.Agent.Contracts 1.8.0

Versions 1.7.0 and Agent.Plugin 1.0.0-dev.7 as published carry the unfinished start of the turn events and
the claim guard: skip them and take these.

- `TurnStartedEvent` (`turn.started`), `TurnEndedEvent` (`turn.ended`), `RunningTurns` with `RunningTurn`,
  `TurnEndOutcomes`, `TurnStates`; `TurnAdmittedFrame` gains `QueuedBehind`, `Ahead` and `ConversationId`;
  `HarnessRoutes.PersonTurns`, `PersonTurnEvents` and `PersonTurnCancel`.
- `ProfileGuards.Claims`, a list of `ClaimPattern` (`name`, `pattern`, `group`, `against`,
  `caseInsensitive`, `advice`) and `ClaimSources`. Null by default and omitted when null, so a profile
  without it hashes as before.

## Agent.Plugin 1.0.0-dev.8

Takes `TheKrystalShip.Agent.Contracts` 1.8.0. Version 1.0.0-dev.7 as published carries the unfinished start
of these and is to be skipped.

- **A person's running turn, from another surface.** `GET {prefix}/events` relays `turn.started` and
  `turn.ended`; `GET {prefix}/turns` lists the person's turns that have not ended; `GET {prefix}/turns/{turnId}/events`
  and `DELETE {prefix}/turns/{turnId}` follow and cancel a turn this process never saw (one opened before a
  restart, or through another process) by asking the harness, which serves only the person who opened it. The
  turn's own `turn.started` frame carries `queuedBehind` and `ahead` when the prompt waits behind another.
- `docs/wire-contract.md` section 3.1 describes the turn events and the list, and a section on the reply
  review describes what a reviewed reply looks like to a client.
- Tests: another tab told a turn started and ended, a queued prompt, a second process following and
  cancelling only the person's own turn.

## Harness (tks-assistant) 1.4.0

Review. Takes `TheKrystalShip.Agent.Contracts` 1.7.0 and `TheKrystalShip.Llm` 4.9.0.

- **Four read-only routes, plugin-key authenticated and scoped to the calling plugin:** `GET /review/people`,
  `GET /review/conversations` (across people; filter by `person`, `from`, `until`, `deleted`; paged with
  `limit` and `offset`; newest activity first), `GET /review/people/{subject}/conversations/{id}` (the whole
  transcript: tool calls with their results, proposals with how they ended, usage and verdicts) and
  `GET /review/usage` (turns, people, outcomes, tokens, prefix reuse, verdicts, tools, days and the notes
  left with thumbs-downs, over a window). A conversation a person hid is listed flagged and read in full.
  Figures not measured are absent, never zero; token figures are the sums of each turn's closing request.
  The harness never decides who may review; the plugin does.
- `docs/harness-protocol.md` section 9.3 and `docs/harness-openapi.json` describe the routes.
- Tests: people, listing (order, hidden, person, dates, paging, bad queries), transcripts with tool results
  and proposal endings, scoping to the plugin, authentication, usage over a window.

## TheKrystalShip.Llm 4.9.0

- `IConversationStore.ListAllConversationsAsync` (every conversation of a plugin, whoever holds it) and
  `ListTurnsAsync` (the plugin's turns in a window, each with its standing verdict).
  `ConversationSummary.PositiveTurns` counts thumbs-ups.
- A conversation's last activity no longer moves when it is hidden: hiding a conversation is not activity
  in it.

## TheKrystalShip.Agent.Contracts 1.7.0

- `ReviewPeople`, `ReviewConversationList`, `ReviewConversation`, `ReviewUsage` and the types under them;
  `ReviewDeleted`; `HarnessRoutes.ReviewPeople`, `ReviewConversations`, `ReviewConversation(subject, id)`
  and `ReviewUsage`.

## Agent.Plugin 1.0.0-dev.7

Takes `TheKrystalShip.Agent.Contracts` 1.7.0.

- **`{prefix}/review/people`, `/review/conversations`, `/review/people/{subject}/conversations/{id}` and
  `/review/usage`** relay the harness's review routes behind **`IPluginReviewAccess`**
  (`AddReviewAccess<T>()`), which the plugin implements against its own permissions. With none registered
  every request is `403 forbidden`; nobody signed in is `401`. The query string reaches the harness as sent.
- **`MapAssistantSite(directory, prefix)`** serves the standalone site bundle: files as they are, the
  single-page app's `index.html` for a path with no extension that matches no file, `404` for a missing file
  that has one. Files under `assets/` and files with a content hash are `public, max-age=31536000, immutable`;
  `index.html`, `sw.js` and the manifest are `no-cache`; the rest are `public, max-age=3600`. Every file has an
  `ETag` and answers `304`; no path leaves the directory. Mapping a directory with no `index.html` fails at
  startup.
- **`PluginToolContext.ForTesting` stages and confirms.** `Proposals` lists what `Stage` left waiting;
  `ConfirmAsync(handle, by?, onProgress?)` runs the staged action as the confirming person under the same
  rules as the confirm route (only the stager, once, before it expires; an action that throws ends
  `failed`) and answers a `StagedConfirmation`; `Decline(handle, by?)` ends it without running it. A plugin's
  tests need no reflection.
- Tests: the relay with and without access, the query and transcript, the site's files, fallback, caching,
  304 and traversal, and the confirm helper.

## Harness (tks-assistant) 1.3.4, TheKrystalShip.Llm 4.8.0

- **Copied numbers come back as they were.** DRY sampling ends a run at every digit, bracket, hyphen,
  underscore and slash, as well as at llama-server's own breakers (line, colon, quote, asterisk), sent
  as `dry_sequence_breakers` on every request. A model writes a number one digit-token at a time, so a
  list of five films from 2026 or five backups from one day repeats a digit run, which DRY read as a
  loop and pushed off its digits: five titles and five backup ids copied through the harness came back
  right 6 times in 30. `LlamaCppOptions.DrySequenceBreakers` sets another list.

## Harness (tks-assistant) 1.3.3, TheKrystalShip.Llm 4.7.1, TheKrystalShip.Agent.Plugin 1.0.0-dev.6

- The native SQLite bundle is `SQLitePCLRaw.bundle_e_sqlite3` 2.1.13, the release that patches
  GHSA-2m69-gcr7-jv3q, named directly in Llm and Agent.Plugin; `Microsoft.Data.Sqlite` alone resolves
  2.1.11. A plugin taking Agent.Plugin restores the patched bundle with no advisory warning, and the
  repository no longer suppresses that advisory.

## Harness (tks-assistant) 1.3.2

Takes `TheKrystalShip.Llm` 4.7.0. No change to the routes.

- **No step can fill the context.** Every model request carries a token cap of `Llm:Context:StepFraction`
  (25 percent) of the slot's window, reasoning included. A reply that never stops, as a model repeating
  an apology does, ends at the cap in seconds and the turn finishes, instead of running until the
  context is full.
- The reply review re-prompts at most once per turn, then appends its amendment and finishes; a test
  with a reviewer that always objects holds that.

## TheKrystalShip.Llm 4.7.0

- `ContextOptions.StepFraction` and `ContextFitter.StepTokensAsync`: the most one step may write, a
  share of the window read when the step starts. `LlmAgent` sends it as `MaxTokens` on every step,
  the closing step after the iteration cap included.

## Agent.Plugin 1.0.0-dev.5

- **`PluginToolContext.ForTesting(...)`** builds a context for a plugin's own tests of a tool: the
  person (or a default), the tool name, the conversation, a progress sink and a cancellation token.
  `Stage` works against a book of its own.
- **`IPluginPeople` can refuse.** `ResolveAsync` throws `PluginSignInException.Forbidden(message)` for
  a caller who is known and not allowed (`403 forbidden`) or `PluginSignInException.UpstreamUnavailable(message)`
  when the service that vouches for callers cannot answer (`502 upstream-unavailable`); the message is
  the sentence the caller reads. Returning null stays `401`.
- **A profile the harness rejects stops the plugin starting.** Startup makes one registration attempt,
  waiting up to `RegistrationStartupWait` (10 seconds); a harness that answers `profile-invalid` fails
  the host with the harness's reasons, because the profile is a defect of the build that no retry
  repairs and a plugin that runs without its assistant is worse found late. A harness that cannot be
  reached, or is slow, is retried in the background as before; a harness that rejects the profile only
  after a restart is logged as critical.
- Tests: the test context, both sign-in refusals, the rejected profile.

## Harness (tks-assistant) 1.3.1

Takes `TheKrystalShip.Llm` 4.6.0.

- **A question ends the turn wherever it is called.** `ask_question` in the same round as other
  calls sends its `question` frame, the other calls finish and are recorded as usual, and the turn
  ends after the round with no further model step, as when the question is alone.

## TheKrystalShip.Llm 4.6.0

- `ToolOutput.EndsTurn`: the turn ends once the round is over, whatever the round's other results
  say. `Terminate` still ends it only when every result of the round sets it.

## Harness (tks-assistant) 1.3.0

Questions. `ask_question` is a base tool of the harness, offered to every plugin. Takes
`TheKrystalShip.Agent.Contracts` 1.6.0 and `TheKrystalShip.Llm` 4.5.0.

- **The tool.** One to four questions, each with two to six options, `multiple` (default false) and
  `custom` (default true: the person may answer in their own words). A set outside those bounds, an
  empty or repeated label, an empty question or a header over 30 characters is a tool result that names
  each fault and sends nothing; the turn goes on and the model asks again.
- **The turn ends after asking.** An accepted set is sent as a `question` frame `{ callId, questions }`
  before the call's `tool.success`; the tool result ends the turn with its normal `turn.final`, which
  holds no reply text. No turn is held open and no slot is held while the person thinks.
- **The answer is the next message.** `TurnRequest.Answers` is written into the user message the model
  reads, after the prompt: `Answers: <header or question>: <label>, <label>, <text>; ...`. The prompt may
  be empty when answers are given; an answer with no label and no text, or more entries than the bounds
  allow, is a `400`. The rendering puts each value on one line and is the same for the same request.
- **The questions are recorded.** The call is replayed with its result, which lists each question and
  its options, so the next turn's model reads what the answers answer.
- Base prompts gain one line on when to ask.
- **`read_file` is a plugin's to take.** The harness offers no file-reading tool, so the name is not
  reserved.
- Tests: the frame and its defaults, the end of the turn with no model text after it, the record the next
  turn replays, the rendering (empty prompt, prompt, newlines), the bounds on both sides, the offered
  definition.

## TheKrystalShip.Llm 4.5.0

- `ModelContextProjection.QuestionTool` (`ask_question`): a past call replays with its result, whatever
  its position in the turn, and context clearing leaves its result in place, as for `use_skill`.
  `ModelContextProjection.ReplaysResult(tool)` names both.

## TheKrystalShip.Agent.Contracts 1.6.0

- `QuestionFrame` (`question`, `FrameTypes.Question`) with `AskedQuestion` and `QuestionOption`.
- `TurnRequest.Answers`, a list of `QuestionAnswer` (`header`, `question`, `labels`, `text`); `prompt`
  may be empty when it is given.

## Agent.Plugin 1.0.0-dev.4

Questions. Takes `TheKrystalShip.Agent.Contracts` 1.6.0.

- **`question`** is relayed to the plugin's client unchanged in meaning: `{ id, questions }`, `id` being
  the `ask_question` call that also appears as a `tool.result`. The turn ends after it with `done`.
- **`POST /turn` accepts `answers`** and passes them to the harness; `prompt` is optional when they are
  given. A request with neither is a `400`.
- `docs/wire-contract.md` documents the frame, the field and how a client renders and answers.

## Harness (tks-assistant) 1.2.0

Web search. `web_search` is a base tool of the harness, offered to every plugin beside `fetch_url`.
No change to the routes or to any package version.

- **The tool.** Searches through Tavily (`search_depth=basic`, no provider answer) and returns up to
  `WebSearch:MaxResults` results as a `search_results` element: title, address and a snippet of at most
  `WebSearch:SnippetChars` characters. The text is data from outside; a result cannot close the element
  it sits in. A failure (status, timeout, unreadable answer) is a tool result the model reads.
- **Offered only when it can work.** With no `WebSearch:ApiKey`, or `WebSearch:MaxCallsPerDay` at zero,
  the tool is not in any profile's catalog. `web_search` joins the names a plugin may not take.
- **One daily budget.** `WebSearch:MaxCallsPerDay` (200 by default) is counted per UTC day across every
  plugin, in `web-search-calls` beside the conversation database (`WebSearch:StatePath`), so a restart
  does not hand a spent day back. A spent budget answers the model that search is unavailable until
  tomorrow, without calling the provider.
- Configuration `WebSearch:ApiKey` (env `WebSearch__ApiKey`), `WebSearch:MaxCallsPerDay`, `MaxResults`,
  `SnippetChars`, `SearchDepth`, `Timeout`, `Endpoint`, `StatePath`; documented in
  `deploy/harness/tks-assistant.env.example` and `docs/harness-protocol.md`.
- Tests: the budget (limit, restart, day rollover, damaged file, default path), the client over a stubbed
  HTTP handler (request shape and key, results, error status, bad body, timeout, spent budget) and the
  tool in a turn (results as data, spent budget, empty query, no key).

## Harness (tks-assistant) 1.1.0

Speech. The harness is the speech daemon's one client (`TheKrystalShip.Speech` 1.2.0, over its unix
socket); a plugin never meets a speech engine. Takes `TheKrystalShip.Agent.Contracts` 1.5.0. Still zero
trim and AOT analyzer warnings.

- **A turn read aloud.** `speak: true` wakes the daemon when the turn starts, cuts the reply into
  sentences as it is written and emits one `audio.delta { mime, data }` frame per sentence, in order,
  through the same numbered and replayable log as every other frame. Synthesis runs on a task of its own,
  one sentence at a time; a sentence the daemon cannot say is skipped; text frames are never held behind
  it. `turn.final` is held until the last sentence's audio is out. `speechFormat` picks `wav` or `pcm`.
- **Retained audio is bounded.** `Harness:AudioRetentionBytes` (32 MiB by default) caps the base64
  audio held in the logs of finished turns; past it the oldest finished turns are forgotten whole, as if
  their retention had expired. A running turn is never forgotten.
- **Five routes**, plugin-key authenticated: `GET /speech` (hear, speak, scan, loaded, voice, answered
  from the daemon's status without loading a model), `POST /speech/wake`, `POST /speech/transcribe`,
  `POST /speech/scan` and `POST /speech/say`. A transcription keeps three outcomes apart (words, an
  empty string for a pass that heard nothing, a status for a pass that did not happen), is primed with
  the profile's vocabulary and the live terms of `X-Speech-Vocabulary`, and answers a transcript that is
  only the priming coming back as empty. A scan is `ok`, `busy` or `unavailable`.
- **The profile's `speech`** names the voice and the fixed vocabulary. An unknown voice is refused at
  registration while the daemon's list can be read.
- **`GET /status` gains `speech`**: whether it is enabled and the daemon's socket exists, and the
  daemon as last read with `readAt`; nothing measured is reported before a read, and `/status` never asks
  the daemon itself.
- Configuration `Speech:Enabled` and `Speech:SocketPath`; `tks-assistant.service` wants and follows
  `tks-speech.socket`.
- `docs/harness-protocol.md` gains the speech section (§12) and `docs/harness-openapi.json` the routes
  and types.
- Tests: a scripted speech daemon behind `ISpeechBackend` drives spoken turns (ordered audio, the final
  frame held, pcm, a skipped sentence, no speech, replay), every route and outcome, the vocabulary header,
  voice validation and the status block.

## TheKrystalShip.Agent.Contracts 1.5.0

- `TurnRequest.Speak` and `TurnRequest.SpeechFormat`; the `audio.delta` frame (`AudioDeltaFrame`).
- `PluginProfile.Speech` (`ProfileSpeech`: `voice`, `vocabulary`), part of the content hash; a profile
  without it hashes as before.
- The speech route bodies (`SpeechCapabilities`, `SpeechTranscript`, `SpeechScanResult`,
  `SpeechSayRequest`), `HarnessRoutes.Speech*`, `SpeechFormats`, `SpeechMimeTypes`, `SpeechOutcomes`,
  `SpeechLimits`, `SpeechVocabularyHeader`, the `speech-unavailable` and `speech-failed` error codes and
  `HarnessStatus.Speech`.

## Agent.Plugin 1.0.0-dev.3

Speech. Takes `TheKrystalShip.Agent.Contracts` 1.5.0.

- **A turn that sets `speak`** (and, optionally, `speechFormat`) relays the harness's `audio.delta`
  frames to its client as `audio.delta`. Only a caller reading the stream is read to.
- **`{prefix}/speech`, `/speech/wake`, `/speech/transcribe`, `/speech/scan` and `/speech/say`** behind
  the plugin's own sign-in, relayed to the harness. A refusal keeps its meaning: `speech-unavailable` is
  `503`, `speech-failed` is `502`.
- **`ISpeechVocabulary`** (`AddSpeechVocabulary<T>()`), optional: the live terms for a person, sent with
  each transcription in `X-Speech-Vocabulary`. A client cannot supply terms of its own, and a seam that
  throws sends none.
- **`speech.json`** in the profile directory gives the profile its voice and fixed vocabulary.
- **`PluginSpeech`**, for surfaces in the plugin's own process: `CapabilitiesAsync`, `WakeAsync`,
  `TranscribeAsync` (words, an empty string, or null), `ScanAsync` and `SayAsync`. Each answers with an
  absence when the harness cannot do it.
- `HarnessClient` gains the speech calls; `ForwardAsync` takes a content type and headers, and
  `HarnessReply` carries a non-JSON content type.
- `tests/Agent.Plugin.Tests`: the notes plugin gains a voice, a vocabulary and `NoteWords`; suites cover
  the relay end to end against the in-process harness, the vocabulary seam, refusals and the client.

## Agent.Plugin 1.0.0-dev.2

Staging, confirmation, Web Push and the person's event stream. Takes `TheKrystalShip.Agent.Contracts`
1.3.0, `TheKrystalShip.WebPush` 2.0.0 and `Microsoft.Data.Sqlite`; still zero trim and AOT analyzer
warnings.

- **`PluginToolContext.Stage(verb, subject, summary, execute, ...)`.** A tool whose class is `staged`
  proposes an action instead of taking it. The package holds the action as a held action: a 32-hex
  handle from a cryptographic source, bound to the person who staged it, single-use, expiring
  (`ConfirmationLifetime`, 10 minutes), in memory. The result carries a pending-confirmation
  descriptor (`PluginToolResult.Pending`) which the pump posts with the tool's answer; a descriptor the
  harness refuses is discarded and the call is answered with an error rather than left to time out.
  `StagedRun` gives the executor the person who confirmed, their principal as resolved at that moment,
  the person who staged it, progress and a token cancelled with the plugin's shutdown.
- **`POST /confirm { handle, decision }`.** Only the person it was staged for redeems it: `403` for
  anybody else with the handle left standing, `409` for a handle already decided, `410` for one past
  its expiry, `404` for an unknown one. A confirmation runs once, streamed (`progress`, `result`,
  keep-alives) or buffered, under the plugin's lifetime so a caller that leaves does not stop it, and
  its ending (confirmed with its result, failed, declined, expired) is recorded at the harness.
  A sweep records the proposals that lapsed with nobody deciding.
- **Web Push** through `TheKrystalShip.WebPush`: `GET /push/key`, `POST`/`DELETE /push/subscribe`,
  `GET /push/devices` and the anonymous `POST /push/actions/{handle}`. Subscriptions are SQLite in
  `DataDirectory` keyed by the person's subject; the VAPID pair is a file generated once
  (`Push:VapidKeysPath`, `vapid.json` by default). A worker announces a waiting proposal once to each
  browser of its person when they have no stream open and have not had one within
  `Push:PresenceGraceSeconds`; each button is a single-use handle per device, dead with the proposal;
  Confirm runs the action detached and the outcome returns as a second push to that device. An action
  staged with `runsFromNotification: false` explains and takes nothing from a button. Sending is
  AOT-safe: the payload types are in the source-generated context.
- **`GET /events`** relays the harness's per-person event stream, mapped to browser frames, with the
  plugin's own `proposal.running` added; a turn's stream shows the proposal as a `proposal` frame.
- `HarnessClient.RecordConfirmationAsync` and `PersonEventsAsync`; `HarnessFrameStream` decodes the
  event frames.
- `tests/Agent.Plugin.Tests`: the reference plugin gains one staged tool (`clear_notes`: 19 lines of
  C#, its handler, a `Clear` on the notebook and one line of wiring, and 5 of catalog). New suites cover the proposal on the stream and in the history, a reply that claims the action
  ran, the owner confirming once with progress and the outcome recorded, a stranger refused with the
  handle left standing, a second press, decline, expiry on a press and by the sweep, authority
  re-checked at confirmation, a throwing action, a refused proposal, the VAPID file and
  subscription round trips (including across a restart), a push sent when no stream is open and not
  while one is, once, a gone subscription retired, a transient failure retried, the buttons (confirm
  once with the outcome pushed back, cancel, voided by confirming in the chat, lapsed, unknown, not
  runnable from a button), and the event stream (several surfaces, other people kept out, replay, gap,
  proposals).

## Agent.Plugin 1.0.0-dev.1

`TheKrystalShip.Agent.Plugin`: what a product needs to be a plugin of the harness that is not its
domain. References `TheKrystalShip.Agent.Contracts` and the shared framework only; annotated for
ahead-of-time compilation with zero analyzer warnings.

- **`HarnessClient`**: the harness's routes over the contract types, called with the plugin key as the
  bearer token. A refusal is a `HarnessException` carrying the harness's error code; an unreachable
  harness is the same exception with `IsUnreachable`. `HarnessFrameStream` reads a turn's SSE frames;
  `ReattachAsync` asks for the frames after a `seq`.
- **The profile from a directory.** `PluginProfileLoader` builds a `PluginProfile` from `prompt.md`,
  `tools.json` (an array in the profile's tool shape), `guards.json` and `skills/*/SKILL.md` with the
  files under each skill's `references/`. `SkillMarkdown` reads the Agent Skills frontmatter (`name`,
  `description`; plain, quoted, folded and literal scalars; nested fields skipped).
- **Registration.** `PluginRegistration` holds the profile and its hash; a hosted service registers it at
  startup, retrying with a doubling wait while the harness is unreachable. A request answered
  `409 profile-unknown` registers again and is retried once. At startup every tool in the catalog must
  have a handler and every handler must be in the catalog, or the host fails to start naming the tool.
- **The tool host.** `IPluginTool` or a delegate; `PluginToolContext` carries the person (subject,
  display name, the plugin's own principal), the conversation, `ReportProgressAsync` and a token
  cancelled with the turn. Each turn has a pump that holds the harness stream for the turn's life, runs
  `tool.called` frames in parallel, posts results with their duration, turns an exception into an error
  result naming the tool, and cancels running tools when the turn ends or is cancelled. A stream that
  breaks is reattached from the last `seq`.
- **A call runs at most once per process, and only while the harness lists it as pending.** The pump
  claims each `(turn, call)` once and asks `GET /turns/{id}/pending` before running it, so a replayed
  backlog (a reattach, or a message id re-admitted after the plugin restarted) never repeats an answered
  call. When the harness cannot say, a tool with `replay: true` runs and one with `replay: false`
  (a staged tool) is answered with an error result instead, or dropped if even that cannot be posted.
- **The relay.** `MapAssistant(prefix)` maps the turn route (SSE or one buffered answer), cancel,
  reattach, conversations, memory, commands and `/tools`. The caller is resolved by the plugin's
  `IPluginPeople`; the turn's context blocks come from `IPluginTurnContext`. A person's own stream is a
  second attachment to the harness's log, and a message id is scoped to the person before it reaches the
  harness, so one person's retry cannot reach another's turn.
- `docs/wire-contract.md` is the contract this relay serves (version 3.0).
- `tests/Agent.Plugin.Tests`: the reference plugin (a notebook with two tools, a skill and a context
  block) on a test server against a real in-process harness over a scripted model: registration,
  retry, re-registration, the tool round trip, the principal, progress, a throwing tool, cancellation
  reaching a running tool, reattach and replay, idempotent message ids, the conversation, memory and
  command relays, and the agreement check.

## tks-assistant package 1.0.0

The harness as a pacman package, built from `packaging/harness/` on the `harness-v` tag prefix: the
Native-AOT `tks-assistant` binary with its settings file and base prompts in `/opt/tks-assistant`,
`tks-assistant.service`, the env template at `/etc/tks-assistant/tks-assistant.env` and an empty plugin
key file. The release workflow publishes a Native-AOT build of `src/Harness` into the package.

## Harness (tks-assistant) 1.0.0

Deployed on the template's contract from `deploy/harness/` (`setup.sh` once, `deploy.sh` after, no
sudo): `tks-assistant.service` runs the AOT binary from `/opt/tks-assistant` as the fleet's service
account, listening on `127.0.0.1:8082`, with its config in `/etc/tks-assistant/tks-assistant.env`, its
plugin keys in `/etc/tks-assistant/plugin-keys` (read again on change), its SQLite store in the state
directory `/var/lib/tks-assistant`, `MemoryHigh`/`MemoryMax` bounding it and `Restart=on-failure`.
Listening beyond loopback is the env file's choice, with `TKS_ASSISTANT_ALLOW_FROM` admitting named
machines through ufw. The harness reaches the model server with a key of its own. The model server's
files move to `deploy/model-server/` unchanged in behaviour: its unit, env file, key file, stamp and
polkit grant keep their names and paths.

`GET /status` reports the backend's `model`, `slots` and `slotWindow` only once the backend has
answered a look at it, with `readAt`; before that they are absent rather than the configured
fallbacks. The harness looks once at start (`BackendWatchWorker`), so the figures are measured soon
after a restart without a turn.

## TheKrystalShip.Llm 4.4.0

- `IBackendTopology.LastReadAt` carries when the model server last answered a look at its `/props`,
  null until it has.

## TheKrystalShip.Agent.Contracts 1.4.0

- `StatusBackend` has nullable `Model`, `Slots`, `SlotWindow` and `ReadAt`: absent until the backend
  has answered, never a configured fallback.

Proposals and the person's event stream (added to the service below; `docs/harness-protocol.md` §6.1
and §9.1).

- **A tool result may carry `pending`**, the descriptor of an action a staged tool proposed and left
  waiting on the person. The harness validates it (only a staged tool, never on a failed result, with
  a handle, verb and subject; otherwise `400` and the call stays open), stores it with the recorded
  call, sends `tool.confirmation` after the call's `tool.success` and `confirmation.pending` on the
  person's event stream. It never holds or evaluates the action.
- **`POST /people/{subject}/conversations/{id}/confirmations/{handle}`** records how a proposal ended
  (`confirmed`, `declined`, `expired`, `failed`, with a result). The history shows it as `resolution`
  on the call's `confirmation`, the latest ending standing; recording one is not conversation activity,
  and it may land while the turn that made the proposal is still running.
- **The reply review gives a reply the pending-confirmation note** when its turn left a proposal
  waiting and the reply does not say so, so a reply cannot leave the person believing the action ran;
  worded for the ear when the turn asked for a voice style.
- **`GET /people/{subject}/events`**: a numbered, bounded (`Harness:MaxPersonEvents`), replayable
  (`?after=`, `Last-Event-ID`) SSE log of a person's conversation-level changes under the plugin:
  `conversation.started`, `.updated` (turn, compacted, feedback), `.deleted`, `.switches`, and
  `confirmation.pending` / `.resolved`. A position the log no longer holds, or that is newer than
  anything in it, is told with `log.gap`. `TurnStream` writes any numbered log, and after a gap it
  moves its cursor past the dropped frames.
- A proposal with no recorded ending whose `expiresAt` has passed reads as expired in the history.
- `docs/harness-openapi.json` describes the new routes and frames.

The central assistant service, `src/Harness`, binary `tks-assistant`. An application: nothing here is
published to a feed. The protocol is `docs/harness-protocol.md`.

- ASP.NET Core minimal APIs, ahead-of-time compiled, source-generated JSON and options binding.
  Listens on `127.0.0.1:8082` (`Harness:Listen`).
- **Plugin authentication.** A bearer key identifies the plugin; the keys are read from
  `Harness:PluginKeysPath` (`<plugin-id> <key>` per line, `#` comments) and again whenever the file
  changes. An unknown key is `401`, a route naming another plugin `403`, and `GET /health` is open.
- **Profiles.** `PUT /profiles/{plugin}` validates a `PluginProfile` with `ProfileValidator` against the
  harness's reserved tool names, stores it in memory under its content hash and answers the hash.
  Registering a hash already held changes nothing. A new profile's prompt family (`<plugin>:<hash>`) is
  warmed through the scheduler in the background.
- **Prompt composition.** `PromptComposer` builds the system prompt (the base prompt chosen by matching
  the backend's model id against `Harness:BasePrompts`, the plugin's appendix in
  `<plugin name="...">`, the skills catalog) and the tool list (base tools, then the profile's
  non-deferred tools in order), the same bytes every turn for a profile and model. `prompts/base.default.md`
  and `prompts/base.gemma.md` sit beside the binary. Per-turn content (the clock, the voice style,
  the plugin's context blocks, `IReminderSource`s) is a reminder block on the latest user message.
- **Turns.** `POST /turns` opens a turn and answers its event stream; the caller's `messageId` makes the
  request idempotent, a conversation runs one turn at a time, and an unknown profile hash is
  `409 profile-unknown`. Every frame is numbered and kept in a bounded log
  (`Harness:MaxLogFrames`, `Harness:LogRetention`); `GET /turns/{id}/events?after=<seq>` reattaches and
  replays, with `log.gap` when the log no longer holds what was asked for. The stream carries a
  heartbeat when quiet. A turn with no listener is cancelled after `Harness:DisconnectGrace`;
  `DELETE /turns/{id}` cancels it.
- **Tool calls** travel as `tool.called` frames on the turn's stream; the plugin posts the result to
  `/turns/{id}/tools/{callId}` (`text`, `card`, `isError`, `terminate`, `durationMs`) and reports
  progress to `.../progress`. Timeouts are idle-based, per tool (`timeoutSeconds`) or
  `Harness:DefaultToolTimeout`. `GET /turns/{id}/pending` lists unanswered calls. The harness's own tools
  (`use_skill`) run in process.
- `POST /complete` is a completion with no tools on the profile's prompt family.
- **Conversations are a person's under a plugin.** The store key is the plugin, the percent-encoded
  subject and the plugin's conversation id (`ConversationKeys`), so two people who use one id have two
  conversations and a person lists only their own. `/people/{subject}/conversations` lists, starts,
  reads, hides, rates a turn of, and compacts them. A subject or conversation id holding `/` is refused,
  because the routes carry them in the path.
- **Memory is one set per person, shared by every plugin**, and tagged by the plugin that wrote each
  memory: `/people/{subject}/memories` lists, writes and forgets, `GET /memories/limits` states the
  bounds. A turn's reminder carries the memory index (`MemoryIndexSource`), newest first, within
  `Harness:MemoryIndexShare` of the slot's window, naming the plugin of a memory another plugin wrote.
- **Base tools** run in process and are always offered: `remember`, `forget` and `recall` (on
  `TheKrystalShip.Agent`'s `MemoryTools`, owned by the turn's person), `fetch_url`, and for a profile
  with deferred tools `tool_search` and `tool_describe`; `use_skill` as before. `fetch_url` resolves the
  name itself and connects to the address that passed `AddressGuard` (loopback, private, link-local,
  carrier-grade, multicast and reserved ranges refused, on every redirect), reads text content types
  only up to `Harness:FetchMaxBytes`, times out after `Harness:FetchTimeout`, honours
  `Harness:FetchAllowedHosts` and `FetchDeniedHosts`, and returns a page over `Harness:FetchResultChars`
  as its start and end with a note of how much was left out. A tool described in a conversation is
  offered on later requests, and on later turns of that conversation while the describing call is in
  the replay. The descriptions state the configured limits. There is no file-reading tool.
- **Base prompts.** `prompts/base.default.md` and `prompts/base.gemma.md` hold the first full text: how
  the assistant grounds its answers, acts in the response that announces an action, sizes its replies,
  and treats the `<plugin>` block, skills, the reminder, summaries and fetched pages.
- **The base commands** `help`, `new`, `compact`, `memory` and `think` at `/commands`. `think` sets the
  conversation's switch, which a turn uses unless it sets its own.
- **Usage.** `step.ended` closes every model request with its prompt, cached and completion tokens;
  `UsageLedger` accumulates them per plugin.
- A call the per-message gate refuses is reported as `tool.failed` with `refused: true`.
- `GET /status`: the backend (model, slots, per-slot window, last restart), the scheduler (slots,
  families, evictions), each registered profile with whether its prefix is warm, and per-plugin usage
  with the prefix reuse ratio.
- `docs/harness-openapi.json` is generated from the routes and the contract types by
  `tests/Harness.Tests` and checked against the committed copy.

## TheKrystalShip.Agent.Contracts 1.3.0

- `PendingConfirmation` (`handle`, `verb`, `subject`, `target`, `summary`, `expiresAt`, `resolution?`)
  and `ConfirmationResolution`; `ToolResultPost.Pending`; `HistoryTool.Confirmation`.
- The frame `tool.confirmation` (`ToolConfirmationFrame`) and the frames of a person's event stream
  (`conversation.started`, `.updated`, `.deleted`, `.switches`, `confirmation.pending`,
  `confirmation.resolved`), with `ConversationChanges` and `ConfirmationStatuses`.
- `ConfirmationOutcomePost` and the routes `HarnessRoutes.Confirmation` and `HarnessRoutes.PersonEvents`.

## TheKrystalShip.Agent.Contracts 1.2.0

- The people routes' types: `ConversationInfo`, `ConversationList`, `StartConversationRequest`,
  `ConversationHistory` with `HistoryEntry`, `HistoryTurn`, `HistoryTool` and `HistoryFeedback`,
  `FeedbackRequest`, `CompactRequest`, `CompactionResult`, `MemoryEntry`, `MemoryList`, `MemoryWrite`,
  `MemoryLimits`, `CommandInfo`, `CommandOption`, `CommandList`, `CommandRequest`, `CommandResult`, and
  `HarnessStatus` with `StatusBackend`, `StatusScheduler`, `StatusSlot`, `StatusProfile` and
  `StatusPluginUsage`. `HarnessRoutes` builds their paths; `HarnessErrors` gains `NotFound` and
  `MemoryFull`.
- `StepEndedFrame` (`step.ended`), `TurnUsage.CachedTokens`, and `ToolFailedFrame.Refused`.

## TheKrystalShip.Agent.Contracts 1.1.0

- The harness protocol's types: `TurnRequest` (with `TurnPerson`, `ContextBlock`, `TurnSwitches`), the
  frames (`HarnessFrame` and its subtypes, named by `FrameTypes`), `ToolResultPost`, `ToolProgressPost`,
  `PendingToolCalls`, `CompleteRequest` and `CompleteResponse`, `ProfileRegistered`, `HarnessError` with
  `HarnessErrors`, and `HarnessRoutes`. `AgentContractsJsonContext` serializes all of them.

## TheKrystalShip.Llm 4.3.0

- **`PendingConfirmation` and `ConfirmationResolution`**: an action a tool proposed and left waiting on
  a person, and how it ended. `ToolOutput.Pending` carries one out of a dispatcher; the loop carries it
  on `AgentEvent.ToolPending` and into `RecordedToolCall.Pending` untouched and never acts on it.
- **`IConversationStore.RecordConfirmationAsync`** appends how a proposal ended. The store reads it
  back attached, by handle, to the recorded call that proposed it (latest wins); it is bookkeeping, so
  recording one does not move a conversation in a list or un-hide it, and a handle no recorded call
  carries yet is read by nothing.

## TheKrystalShip.Agent 4.0.0

- **Breaking:** `TheKrystalShip.Agent.Confirmations` (`ConfirmationHandle`, `HeldActions<T>`,
  `ConfirmationStager`), `StateDatabase`, `PromptLabel` and `ToolCatalogFile` are removed; held actions
  are the plugin package's.
- `ProfileReplyReview.Create` takes `staged` (how many actions the turn left waiting on the person) and
  `spoken`: a reply the turn ends on without saying something is waiting is amended with
  `PendingConfirmationNote`; a verdict that sends the turn round again is left alone, and a guard's
  amendment and the note are both appended.

## TheKrystalShip.Llm 4.2.0

- `LlmUsage.CachedTokens`: the prompt tokens the backend read from its cache. The llama.cpp parser reads
  `usage.prompt_tokens_details.cached_tokens` and falls back to `timings.cache_n`; null when the server
  reports neither. Ollama reports none.
- `AgentEventKind.StepEnded`: one event per model request that reported usage, tool rounds and the
  closing step after the iteration cap included, carrying the request's `LlmUsage`.
- `AgentEvent.ToolRefused`: a call the turn's gate turned away. It is still not `ToolIsError`, and the
  model reads the refusal as the result as before.
- `AgentTurn.ExtraTools`: tools offered beyond `Tools`, asked for before every request of the turn, for
  a host whose tools become available partway through a turn.
- `SchedulerState.WarmedAt`: when each family's prefix was last computed by a warm-up that succeeded,
  restarts' re-warms included.

## TheKrystalShip.Llm 4.1.0

- `AgentTurn.Dispatcher` runs a turn's tool calls in place of the registered dispatcher.
- `AgentTurn.Reminder` is appended to the latest user message as the model receives it and is never
  recorded.
- `ToolOutput.Terminate`: a round in which every result sets it ends the turn after that round, with the
  reply text written so far (possibly empty) as the final text.
- `ToolOutput.DurationMs` is a dispatcher's own measure of a call; the loop measures when it is null.
  `AgentEvent.ToolDurationMs` carries the duration on the tool-result event.

## TheKrystalShip.Agent.Service.Speech 2.0.0

- **Breaking:** the seams (`ISpokenReplies`, `ISpokenReply`, `ISpokenWords`, `NoSpokenReplies`,
  `NoSpokenWords`) are defined in this package, and a recording is heard for a `SpeechSubject` (the
  tks-auth subject and a display name) where it was heard for an `AssistantCaller`.
  `IAssistantSpeechVocabulary.ComposeAsync` takes the same. The package no longer references
  `TheKrystalShip.Agent.Service`.

## TheKrystalShip.Agent.Service

- Ends at 2.1.0: the package is folded into the harness. Its product-hosted seams (`IAssistantCallers`,
  `IAssistantTurnRunner`, `IAssistantTurnRequests`, `IAssistantConfirmations`, the confirm and push
  routes) are gone, and the turn registry, session and event writing are the harness's `TurnManager`,
  `HarnessTurn` and `TurnStream`. Its conversation, memory, command and speech routes were keyed by the
  product's callers and are not carried over.

## TheKrystalShip.Llm 4.0.0

- A request is fitted to its slot's window before it is sent. `ContextFitter` estimates the request's
  tokens (`TokenCalibration`: characters over a ratio learned per prompt family from the prompt sizes
  the backend reports, 3.0 until it has reported one; no extra round trip) and compares it with the
  window less a reserve for the reply. `LlmAgent` checks before the turn's first request and before
  every request after a tool round. `Llm:Context` holds `Enabled`, `ReserveFraction` (0.15),
  `TailFraction` (0.2), `CharsPerToken`, the calibration bounds and weight, `SummaryFraction`,
  `UserMessagesFraction` and the placeholder text.
- Stage 1 replaces tool outputs earlier than the latest round with a short placeholder, oldest first,
  until the request fits, without a model call. The latest round stays whole and a `use_skill` result is
  never cleared.
- Stage 2 folds the replayed history into a checkpoint when stage 1 is not enough. The summarizer
  request has its own system prompt, which forbids continuing the conversation, and no tools; it sees
  the previous summary and the turns to fold in, so a checkpoint merges into the last one, and a front
  too large for one request is folded in several, each merging into the running summary. The summary has
  the sections Objective, Important details, Completed, Active, Blocked, Next move and Relevant
  records, followed by a `User messages` section the harness appends: the person's messages word for
  word, newest kept when they do not all fit. A verbatim tail of whole turns, at most `TailFraction` of
  the window, stays behind the summary.
- A summary replays behind a short reference-only lead-in (`CheckpointRecap`) saying it is background,
  that the latest user message is what to answer and that tools remain available.
- A backend's refusal of an oversized prompt is `ContextExceededException` (llama-server's 400
  `exceed_context_size_error`; a buffered call reports `ContextExceededException.UserMessage`). The
  loop answers it once per request: it clears every earlier tool output, folds the history and sends
  the request again; a second refusal, or a refusal with nothing to reduce, ends the turn with the
  error. The refusal's prompt size calibrates the estimate.
- `IConversationCompactor.CompactAsync(plugin, conversation, family, keepTailTokens, ct)` keeps the
  newest whole turns that fit `keepTailTokens` verbatim; the overload without it keeps none and is the
  manual compaction. `ConversationCompactor` takes `ILlmContextWindow`, `TokenCalibration` and
  `ContextOptions`.
- `IConversationStore.AddCheckpointAsync(plugin, conversation, summary, replayFromTurnId, ct)` writes a
  checkpoint that keeps its tail, and `GetReplayAsync` returns the summary and the replayed turns with
  their ids. The entries table has a nullable `replay_from` column.
  `ConversationEntry.ReplayFromId` carries it. `GetModelContextAsync` is the projection of the replay.
- `AgentEventKind.Compacting` (`AgentEvent.Compacting(stage)`, stages in `CompactionStage`) is emitted
  when a request is being reduced: `clearing` after outputs are cleared, `summarizing` before the
  summarizer request runs, so a surface can show the wait. Agent.Service names the frame
  `context.compacting` (`TurnStream.Compacting`, `CompactingEvent`) and `docs/wire-contract.md` lists it.
- `ContextFitter.ClearAsync` and `SummarizeAsync` are the two stages `FitAsync` runs in turn.
- `LlmAgent` takes a `ContextFitter` and a `TokenCalibration`; `AddLocalLlm` registers them and binds
  `Llm:Context`.
- **Breaking:** `ConversationOptions.CompactAtPercent` is not read. Compaction is decided before a
  request, never after a turn.

## TheKrystalShip.Agent 3.0.0

- **Breaking:** `ContextCompaction.CompactIfFullAsync` is not part of the package. The Llm loop fits
  each request to the window before it is sent, and the manual compaction (`/compact`, the compact
  route) calls `IConversationCompactor` directly. `TurnRegistry` in Agent.Service no longer compacts
  after a turn.

## TheKrystalShip.Llm 3.3.0

- **Breaking:** `ILlmClient.ChatAsync` and `ChatStreamAsync` take an `LlmRequestOptions?` where they
  took `bool think`. The options carry think, temperature, top-p, top-k, tool choice, a token cap and
  a llama.cpp slot; each is optional, and an unset one leaves the configured default standing. Both
  backends honour them. `LlamaCppRequestBuilder.Build` and `OllamaRequestBuilder.Build` take the
  options in the same place, and a request that sets no `Think` reads `Llm:Think`.
- `IBackendScheduler` stands between the loop (and the compactor) and `ILlmClient`. A request names its
  prompt family, an opaque key, and the scheduler keeps a family-to-slot map over the server's slots:
  a family returns to the slot that holds its cached prefix, sent as `id_slot` with
  `cache_prompt: true`. When families outnumber slots the least recently used family loses its slot
  (a slot with nothing running or waiting is preferred); each eviction is counted and logged at
  Information.
- A slot serves one request at a time. The rest wait in a FIFO queue per slot, bounded by
  `Llm:Scheduler:MaxQueuePerSlot`; a request that finds it full fails at once (`BackendBusyException`
  to a stream, a failed result to a buffered call), which the loop reports as an error event. A queued
  request that is cancelled leaves the queue. A backend without slots (Ollama) admits
  `Llm:Scheduler:Concurrency` requests and ignores families.
- `WarmAsync(family, systemPrompt, tools, options)` sends the prefix plus a one-token generation on the
  family's slot, and remembers the payload. After the backend restarts, every remembered family is
  warmed again, least recently used first. `CheckBackendAsync` asks for a restart on demand, for a
  harness timer. `State` reports the slots, which family holds each, queue depths, evictions, refusals
  and when a restart was last seen.
- `IBackendTopology` is what the scheduler reads about the server: its slot count and a restart epoch.
  `LlamaCppContextWindow` implements it beside `ILlmContextWindow`, so one `GET /props` poll answers
  both. It now reads `total_slots`, and counts a restart when the server answers again after a failed
  look or answers with another window or slot count. A request that fails makes the next look
  immediate.
- Sampling per model family: `Llm:Sampling` is a list of rules (`Match`, `Temperature`, `TopP`,
  `TopK`); the first whose `Match` the model id contains, ignoring case, applies. A request's own
  options win over the rule, which wins over the backend's defaults. `AgentTurn.PromptFamily` names the
  family a turn runs under.
- `IConversationCompactor.CompactAsync` takes the prompt family of the conversation's turns, and the
  summary request runs on that family's slot, so the only cached prefix a compaction can disturb is the
  conversation's own. `ContextCompaction.CompactIfFullAsync` takes the same family.
  `Assistant:PromptFamily` (default: the plugin name) is the family a host's conversations compact under.
- `IToolSchemaSanitizer` rewrites a tool's parameter schema as it goes on the wire, per backend
  family. The registered default passes schemas through unchanged.
- Timeouts: `Llm:ConnectTimeout` bounds opening a connection, and `Llm:IdleTimeout` bounds a streamed
  request that receives no byte, from sending the request and again from every line. A stream that
  keeps producing never times out. `Llm:TimeoutSeconds` caps a buffered call as a whole, because a
  buffered response is silent until it is complete.
- `AddLocalLlm` registers the scheduler, the topology and the sanitizer, and binds `Llm:Scheduler`.

## TheKrystalShip.Agent 2.0.0

- **Breaking:** `TheKrystalShip.Agent` takes `TheKrystalShip.Agent.Contracts` and builds the harness's
  per-turn behaviour from a plugin's profile.
- `ProfileValidator.Validate(profile, baseToolNames, options)` returns every problem with a profile,
  each naming the tool or skill at fault: tool names unique, `[a-z0-9_]`, at most 64 characters and
  clear of the harness's own tools; every parameter schema a JSON object schema the call validator
  reads; tool class, result limit and timeout in range; skill names and descriptions within the Agent
  Skills specification; skill bodies and reference files within `MaxSkillBodyChars` (16,000 by
  default); reference paths relative and inside the skill; guard limits and claim verbs well formed.
- `ProfileGate` is the per-message gate of one turn. It counts calls per tool class against the
  profile's `perMessageLimits` and refuses an over-limit call with a reason the model reads. A search
  or fetch repeated with the same arguments (strings trimmed, whitespace-collapsed, case-folded) is
  refused without being counted. `Acted` says whether a staged or write call has been let through.
  Authorization is not here; a plugin refuses at execution.
- `ProfileReplyReview.Create` composes the fabricated-figures check and the unbacked-action check from
  the profile's guard data into `AgentTurn.ReviewReply`, with the re-prompt-once-then-correct semantics
  of `ReplyGuard`. Verbs are plain words matched literally; the harness supplies the correction and
  retry sentences a profile leaves empty.
- `MeasuringToolDispatcher` notes every tool result into the turn's `MeasuredValues`, so the ledger
  does not depend on a dispatcher's own code. `MeasuredValues` is safe for the concurrent tool calls of
  one round.
- Skills: `SkillCatalog.Render` writes the sorted `<available_skills>` block under a one-line lead-in.
  `SkillTools` is the base tool `use_skill(name, file?)`: it returns a body in a `<skill_content>`
  block with a line listing the skill's reference files, or one reference file's content; an unknown
  name or file answers with the names that exist. A load whose result the conversation already holds
  returns a short stub; `SkillTools.LoadedIn` reads the held results from the turns still in context.

## TheKrystalShip.Agent.Contracts 1.0.0

- The wire contract between the harness and its plugins. `PluginProfile` carries the plugin id and
  version, the prompt appendix, the tools (`ProfileTool`: name, description, JSON Schema parameters,
  class, parallel, replay, result limit, timeout, deferred), the skills (`ProfileSkill`: name,
  description, body, references) and the guards (`ProfileGuards`: the figures check switch, the
  `ActionClaimGuard` verbs and sentences, per-message limits by tool class).
- A reader ignores JSON properties it does not know, and every field added later has a default.
- `AgentContractsJsonContext` is the source-generated camelCase context; `PluginProfile.FromJson` and
  `ToJson` use it. The package is AOT-compatible and depends on nothing beyond the base class library.
- `PluginProfile.ContentHash()` is a SHA-256 over a canonical serialization (`CanonicalJson`): stable
  across property order and whitespace, and across a field left at its default.

## TheKrystalShip.Llm 3.2.0

- `ModelContextProjection.SkillTool` (`use_skill`) results replay verbatim, and every call of that
  tool replays whatever its position in the turn, so a loaded skill stays in the model's context until
  a compaction checkpoint folds the turn. Other tool results replay as the placeholder.
- `ToolSchema.Problems(schema)` lists why a schema is not a tool-argument schema the call validator
  reads: a root that is not an object schema, a keyword of the wrong shape, an unknown type, a
  required name the schema does not declare.

## TheKrystalShip.Llm 3.1.0

- Tool calls are repaired before they are gated or dispatched. A name differing from an offered
  tool's only in case is mapped to it, and the arguments are coerced against the tool's JSON Schema:
  a numeric string becomes the number for an `integer` or `number` property, `"true"`/`"false"` become
  booleans, a string holding a JSON array or object becomes it, a scalar for an `array` property
  becomes a one-element array, a number or boolean for a `string` property becomes its text, and a
  null for an optional property is dropped. A value the schema does not allow and that none of these
  fit is kept as sent. The coerced call is validated for required properties, types, `enum`
  membership, `items` and `additionalProperties`.
- A call to a tool that is not offered, one whose input still fails validation, and the third identical
  call in a row are not dispatched and never fail the turn. The model is answered with an `Error:`
  result: an unknown tool lists the tools offered, a rejected input lists each problem and asks for a
  rewrite, a repeat says it was already made. The gate sees only calls that passed.
- At `LlmAgentOptions.MaxIterations` the model is told the step limit is reached
  (`IterationLimitNote`) and takes one more step with no tools offered; its text is the reply, passed
  through the turn's reply review, and the turn is recorded as `CapHit`. `IterationLimitReply` is the
  reply only when that step says nothing or fails.
- One truncation for every tool result: whole lines within `LlmToolDefinition.ResultLimit`
  (`MaxToolOutputChars` when unset), ending in a footer that states how many characters were left out
  and that the tool can be called again for the rest.
- `ToolOutput.IsError` (and `ToolOutput.Failure`) marks a failed call. It rides
  `AgentEvent.ToolIsError` and `RecordedToolCall.IsError`, is set on every result the loop writes
  itself and on `RetryingToolDispatcher`'s give-up results, and counts as a failure in the store's
  tool statistics beside the `Error:` lead.
- The vocabulary is plugin: the central service is the harness and a product is a plugin to it.
  `AgentTurn.Plugin`, `MemoryRecord.Plugin`, the `plugin` column of the conversation and memory
  stores, and the `plugin` parameter of the store and compactor calls name whose conversation or note
  it is. The schema version is unchanged.

## TheKrystalShip.Llm 3.0.0

- One loop. `LlmAgent.RunStreamAsync` is the implementation and `RunAsync` reads its answer off the
  same stream: gating, reply review, the iteration cap, the canned replies and the recorded outcomes
  are the same for a buffered caller and a streaming one. A reply the review sent back stays in the
  answer, ahead of the re-prompted one, on both.
- **Breaking:** tool payloads are raw JSON. `ToolOutput.Data`, `AgentEvent.ToolData`,
  `RecordedToolCall.Card` and `ToolArguments` are `JsonElement`, carried untouched from a dispatcher to
  the stream and into the record. `ToolOutput.Card<T>(summary, card, typeInfo)` serializes a card of
  the host's own type through its source-generated context.
- **Breaking:** `LlmToolDefinition` carries a full JSON Schema for its parameters
  (`ParametersSchema`, `LlmToolDefinition.FromSchema`), which the llama.cpp and Ollama request builders
  send verbatim. A flat `LlmToolParameter` list builds the schema (`ToolSchema.BuildParameters`), and
  `Parameters` reads one back from any schema.
- **Breaking:** `LlmToolCall.Arguments` is the JSON object the model sent, read with `GetString`,
  `GetInt`, `GetBool` and `Has`, or built from strings with `LlmToolCall.Create`. The call carries the
  backend's id when it gives one (`Id`), `LlmMessage.ToolCallId` names the call a result answers, and
  the llama.cpp request pairs results with calls by that id, falling back to the tool name.
- **Breaking:** `IConversationStore` and `IMemoryStore` are asynchronous, and `ConversationCompactor`
  and `ContextCompaction` take the plugin. A conversation is the pair (plugin, conversation id):
  every store call names the plugin it acts for, listing, history, checkpoints, preferences,
  feedback and statistics included, and `AgentTurn.Plugin` is required.
- **Breaking:** memory is keyed by person, an opaque subject string. `MemoryRecord.Plugin` records
  which plugin wrote a note; reading a person's memories returns every plugin's, and the cap counts
  all of them.
- The conversation and memory stores serialize through a source-generated context, with enums as
  camelCase names. The database file carries a schema version in `PRAGMA user_version`: a file written
  by another schema is refused with an error naming it and is left unmodified.
- `RetryingToolDispatcher` never retries a cancellation requested by the caller's token and rethrows
  it. A failure it gives up on returns an `Error:` result carrying the cause and the attempt count.
- The package is `IsAotCompatible`: the trim and AOT analyzers report nothing, and options bind
  through the configuration binding generator.

## TheKrystalShip.Llm 2.5.0

- The llama.cpp client reports usage against the window llama-server gives one request, read from
  `GET /props` (`default_generation_settings.n_ctx`, the per-slot figure) at most once a minute, so a
  server shared between assistants, on another machine or restarted with other slots, needs nothing
  configured beside each assistant. `Llm:ContextWindow` stands until the server has answered once, and
  a server that stops answering leaves its last answer standing. `ILlmContextWindow` exposes the
  figure; Ollama's is the configured value, which it takes per request.

## tks-model-server 1.0.0

The organization's model server, deployed from `deploy/model-server/` and packaged from `packaging/model-server/`
on the `model-server-v` tag prefix: llama.cpp's `llama-server` holding the chat model every assistant
talks to, loaded at boot and never unloaded. Two slots of 16,384 tokens (one per assistant's prompt
family), no prompt cache in host RAM, the multi-token-prediction draft head on.

## TheKrystalShip.Agent.Service 2.1.0

- The surface that asks for a streamed turn is attached as its first watcher before the turn begins
  running (`ITurnRegistry.AdmitWatched`, `TurnWatch`), so it receives every frame the turn produces. A
  frame produced before a watcher attaches reaches it only through the `turn.attach` snapshot, which
  does not restate a product's own frames, `audio.delta` or `progress`.

## TheKrystalShip.Agent.Service.Speech 1.0.0

The voice plugin, from the KGSM assistant's speech adapters: `AddAssistantSpeech(socketPath)` reads a
turn aloud sentence by sentence while it is written and hears recordings, through a speech daemon
reached by the `TheKrystalShip.Speech` client. `IAssistantSpeechVocabulary` is the host's priming text,
read again every two minutes; a transcript that is only that priming coming back answers as an empty
room.

## TheKrystalShip.Agent.Service 2.0.0

An assistant as an HTTP service, extracted from the KGSM assistant so every TheKrystalShip assistant runs
the same engine. Routes, bodies, frames and refusals are the KGSM assistant's, byte for byte.

- **Breaking:** `IAssistantCallers` gains `OwnChat` (the caller's own chat an id names, never a shared
  one) and `ChatsOf` (the prefix the caller's own chats are stored under).
- The turn engine (`AddAssistantTurns()`, `MapAssistantTurns()`): `POST /turn`, `DELETE /turns/{id}`,
  `GET /events` and `POST /events/attach`. A turn is a session with up to three waiting behind it per
  conversation, every surface of its person can watch it, a late or lagging watcher is handed the turn
  so far, a turn whose person has left is stopped, and a nearly full context is compacted before the
  next turn. The host's `IAssistantTurnRunner` produces the frames; a product's own frames pass through.
  `IAssistantTurnRequests` reads a request beyond the standard fields and answers a buffered one; without
  it a buffered turn runs through the engine and is answered with `TurnAnswer`.
- The standard frames and the wire's JSON options (`TurnWire.cs`, `AssistantWire.Json`).
- `MapAssistantConversations()`: `GET /conversations`, `GET` and `DELETE /conversations/{id}`, turn
  feedback and `/compact`, with `IAssistantPendingProposals` restating what still waits.
- `MapAssistantConfirm()` over the host's `IAssistantConfirmations`: refused cleanly, answered whole,
  or streamed with its steps, a keep-alive and a terminal `result`.
- `MapAssistantSpeech()`: `/speech` and `/transcribe` over `ISpokenReplies` and `ISpokenWords`, which an
  assistant without the voice plugin answers as one that neither hears nor speaks.
- `IAssistantStreamGuard`: whether an open event stream's caller may still hold it, checked on every
  heartbeat.
- With the bus registered, a command's changes reach the caller's other surfaces through it, in place of
  the default that announced nothing.

## TheKrystalShip.Agent.Service 1.1.0

- A conversation the host gives an empty memory owner keeps no memory: `/memory` answers that nothing
  is remembered there, naming a shared conversation as the reason when it is one, and the memory routes
  answer `409` `Nothing is remembered in this conversation.` rather than reading or writing under a key
  every such conversation would share.
- `AssistantPushOptions.ConfirmUnavailable`: for a host whose actions run only with a credential the
  approving person presents, which a notification's button does not carry. Confirm answers the
  sentence and takes nothing, so the action keeps waiting where it was staged; Cancel still works.
- `docs/wire-contract.md` states both.

## TheKrystalShip.Agent.Service 1.0.0

What every TheKrystalShip assistant offers a person around the conversation, over HTTP, extracted from
the KGSM assistant so the MovieBot assistant stands on the same code. Routes, bodies and refusal
sentences are the KGSM assistant's, byte for byte; `docs/wire-contract.md` documents them.

- `IAssistantCallers`, the seam every route stands on: who the caller is, which conversation a request
  addresses and whose memory that is, which actions they hold, and who somebody is again from what was
  recorded with an action they staged. The package decides none of it, so a cluster session and a
  token's actions both sit behind it.
- `MapAssistantMemory()`: `GET /memories`, `GET /memories/limits`, `PUT` and `DELETE /memories/{key}`.
- `AddAssistantCommands()` and `MapAssistantCommands()`: `GET /commands`, `POST /commands/{name}` and
  `GET /tools`, over a catalog the host composes, with the bodies of the baseline commands (`help`,
  `tools`, `compact`, `new`, `memory`, `think`) and the host's own beside them. A listed command
  without a body answers `501`.
- `AddAssistantPush<T>()` and `MapAssistantPush<T>()`: the device and button stores, the worker that
  announces a held action once its owner has walked away, the runner of an action approved from a
  notification, and the routes, the button route anonymous. Generic over the host's held action through
  `IConfirmationPushHost<T>`. The notification tag's prefix and the interrupted-run sentence are
  options, so the package names no product.
- Built on `TheKrystalShip.WebPush` 2.0.0.

## TheKrystalShip.Agent 1.1.0

- `Memory`: `MemoryTools` — `remember`, `forget` and `recall` under the capabilities `memory.write`,
  `memory.forget` and `memory.read`, refusing in the words the model is shown the other tools by — and
  `MemoryOwner`, the ambient owner of a turn's memory. Moved from the KGSM assistant unchanged in
  behaviour.
- `Commands`: `ChatCommand`, `ChatCommandCatalog` (filtering by held actions, case-insensitive lookup,
  the on/off switch reading) and `BaselineCommands`, the six every assistant offers, needing the host's
  chat action.
- `Confirmations.ConfirmationStager` and `Storage.StateDatabase`, the shared state file the stores of
  `TheKrystalShip.Agent.Service` open.
- `docs/wire-contract.md`: the assistant wire contract is the organization's, gaining the memory,
  command and notification routes.

## TheKrystalShip.Discord.Voice 3.0.0

The trigger is heard in the middle of conversation. In a channel of open microphones nobody pauses,
so an utterance ended by silence ran to its ceiling. Live on hotbox, "Hey MovieBot. Pause." arrived
inside 12.7 s of one person talking, the tone never played, and the pause landed after the run ended.
Each speaker is now scanned: every 500 ms of new speech, the last 3 s is read on the speech daemon's
scan lane (`ISpeechToText.ScanAsync`, unprimed, never waiting, behind any command). Finding the
trigger plays the listening tone, stops the bot mid-answer, and starts capturing the command from the
end of the word before the trigger (`SpeechScan.StartOf`). The command ends after `CommandQuietMs` of
quiet measured in the audio, at `MaxCommandSeconds`, or early through a host's
`IVoiceCommandCompleteness`. Early means the longest leading part of the request, up to a boundary
the recogniser punctuated, is whole, and two readings in a row agree on it. The other speakers'
windows are handed out one at a time per channel, to whoever has waited longest. A speaker the bot is
waiting on (`VoiceAttention`, a bare trigger, a request cut at the ceiling) is captured from their
first sound without a trigger.

Measured with the two-bot harness, three rounds each, against hotbox's P2000 and hotrod's RTX 3060:
- The trigger said 5 s into 14 s of unbroken talk followed by "pause it": tone at +200 to +395 ms on
  hotbox, and "pause it" dispatched at +1.35 to +1.74 s while the talk ran on.
- The same with another speaker holding the recogniser: tone at +400 to +660 ms, "pause it" at +1.1 to
  +1.4 s.
- 17 s of chat with no trigger: no tone and no command in 99 scans.
- No tone was cut off in any run.

Completion needed the punctuation boundary: judged on the whole request, no two readings on the P2000
ever agreed, because each already held the next sentence.

Breaking:
- `ISpeechToText.TranscribeIfIdleAsync` and `IdleReading` are replaced by `ScanAsync` and `VoiceScan`.
- `IVoiceUtteranceSink` gains `OnScanAsync`, `IsAttending` and `IsCompleteAsync`.
- `UtteranceAssembler` and `UtteranceLimits` are replaced by `SpeakerListener` and `ListeningLimits`.
- `DiscordVoiceOptions` loses `SilenceGapMs`, `MinUtteranceMs`, `MaxUtteranceSeconds` and
  `EarlyTriggerMs`, and gains `ScanWindowMs`, `ScanStrideMs`, `CommandQuietMs` and
  `MaxCommandSeconds`.
- `VoiceCounts` counts scans, busy scans, triggers, captures, recognised, addressed, answered, early
  completions and echoes.
- `VoiceSession.Utterances` is `Captures`.
- The package depends on `TheKrystalShip.Speech` 1.2.0 for `SpeechScan`.

## TheKrystalShip.Discord.Voice 2.0.0

The listening tone is no longer cut off by the trigger it answers. Tones went through the same path
as spoken answers, so `StopSpeaking` could find them, and the whole reading of a sentence stopped the
tone its own opening had started: on hotbox, "hey moviebot, pause" logged the tone stopped part-way
through, 806 ms after the speaker finished. Tones now play through `IVoiceSessions.PlayToneAsync`,
which nothing stops. `SpeakAsync` loses its `waitAtMost` parameter, which only tones used. A sentence
whose opening already carried the trigger also no longer stops the bot a second time when read whole.

An opening the recogniser was too busy to read is read on a later offer instead of being lost.
`ISpeechToText.TranscribeIfIdleAsync` returns `IdleReading`, which tells a busy recogniser apart from
a clip that held nothing; the session offers the opening again every 250 ms of speech, for 2 s, one
look at a time per speaker, and the sink reads each sentence's opening at most once. Measured with
two bots in a channel against hotbox's recogniser held busy by another speaker: no tone in 5 of 5
before.

The listening tone is a recorded notification cut tight — its first audible sample within the first
20 ms frame and 0.54 s long — instead of the synthesised rising note. The working tone is unchanged.

## TheKrystalShip.Discord.Voice 1.4.1

Leaving a voice channel leaves it. A session ended by stopping its audio client, which closes the
media connection without telling Discord, so `/voice leave` reported success while the bot stayed
listed in the channel. It now disconnects through the channel, which sends the voice state that
leaves.

A session whose keys are wrong is rebuilt. libdave passes the Opus silence packet through without
decrypting it, and that silence was counted as a frame getting through, so a session that decrypted
no speech at all never looked broken while anybody was talking. Only a frame carrying sound counts:
`VoiceDecryptHealth.Received(ReadOnlySpan<byte>)` and `VoiceDecryptHealth.IsSilence`.

## TheKrystalShip.Discord.Voice 1.4.0

A sentence whose opening carried the trigger is answered even when the whole sentence comes back
without it. Whisper reads the opening and the whole as two clips and can spell the same sound
differently in each: "Hey MovieBot" was read early as the trigger, which played the listening tone,
and in full as "How you movie bought?", which matched nothing, so the person was told they were
heard and nothing answered. The request is found by where the opening's request begins in the whole
sentence, or is the whole sentence when there is nothing to find it by. `WakeWordDetector.Recover`.

## TheKrystalShip.Agent 1.0.0

The harness around the agent loop, drawn from what kgsm-llm's assistant and MovieBot's had each
written: both read a prompt directory per turn, validated a `tools.json` against their own
implementation, minted 32-character handles for proposals, and compacted a conversation off the
backend's reported usage. Where the two copies differed, the package keeps KGSM's measured behaviour
and MovieBot's shape.

- `PromptDirectory` and `PromptLabel`.
- `ToolCatalogFile` and `RequireAgreement`, naming both directions of a disagreement in one message.
  The file is read through a source-generated context, whose defaulted properties are settable.
- `FabricatedFigureClaim`, `MeasuredValues`, `UnbackedActionClaim` over a host's `ActionClaimWords`,
  `PendingConfirmationNote`, and `ReplyGuard` with the built-in `ReplyChecks`.
- `ContextCompaction`.
- `ConfirmationHandle` and `HeldActions<T>`.

What stays with each host: its dispatcher, its authority model, its persisted confirmation kinds, and
KGSM's streaming turn session, which only one of the two has a surface for.

## TheKrystalShip.Llm 2.4.0

Published from this repository. The package id, the namespaces and the public surface are the ones
kgsm-llm published up to 2.3.0, so a consumer changes its pin and nothing else.

`AgentTurn.Context` carries what is true at the moment a turn runs. It is sent as a system message
after the replayed history and immediately before the prompt, and never recorded. The system prompt
is rendered ahead of the tool catalog, so state written into it changed every request before the
catalog and the whole conversation: measured on llama-server, a first request with a changed prefix
took 1,093 ms against 241 ms for a repeat.

## TheKrystalShip.Discord.Voice 1.3.0

libdave's own messages go through the host's logging under `Discord.LibDave`. Left alone it writes
them to standard output, where nothing can filter them, and it reports every silent frame it skips —
seven lines in ten of a real session's journal. Its verbose output arrives as trace and its info as
debug, so a host at Information hears only libdave's warnings and errors, and
`Logging:LogLevel:Discord.LibDave=Debug` brings the detail back. `AddDiscordVoice` sets it up.

## TheKrystalShip.Discord.Voice 1.2.0

`VoiceCommand.EndedAt` says when the speaker stopped talking. That is the moment a person waits
from — the utterance closes a silence gap later and recognition finishes later still — so it is the
only honest zero for measuring how long a request took to act on.

`VoiceDecryptHealth.Observe` reads a Discord.Net log line for a decrypt failure and counts it. The
library reports one only as a log message, so every host was matching the wording itself; the
wording is the library's, and matching it belongs with the health that counts it.

## TheKrystalShip.Discord.Voice 1.1.0

`AddDiscordVoice` registers the pipeline's own object graph. Three of those registrations are
factories breaking a cycle — the session owns the connection, so answering out loud goes back
through it, while recognising sits downstream of the session and answering downstream of
recognising. A host copying that wiring by hand copies the reasons too, and the second copy drifts.

Four seams stay the host's: a `DiscordSocketClient`, `ISpeechToText`, `ISpeechEngine`, and the
`IVoiceCommandHandler` that decides what a spoken request means.

## TheKrystalShip.Discord.Voice 1.0.0

Listening and speaking in a Discord voice channel: utterance assembly from per-speaker streams, the
silence-gap boundary, wake-word matching against a transcript, the attention window, 48k stereo to
16k mono decimation, the output pad that stops a short sound wedging a stream, recitals, and the
model-free three-valued spoken yes/no reader.

Three seams are the host's to fill — `ISpeechToText`, `ISpeechEngine`, `IVoiceCommandHandler` — and
`DiscordVoiceOptions` carries the transport settings as plain properties.
