# The harness's native interface

`libtksharness.so` (`src/Harness.Native`) is the harness for an app's own process: `TheKrystalShip.Harness.Core`
behind a C interface, compiled ahead of time. `scripts/build-android.sh` builds it for Android
(`linux-bionic-arm64`) with the SQLite library its conversation store opens and the OpenSSL its TLS uses (web
search, page fetch), and copies out the base prompts. A `harness-native-v*` tag publishes the four libraries and
the prompts as `tks-harness-android-arm64-<version>.tar.gz` on the tag's release, with its SHA-256 beside it
(`.github/workflows/android.yml`). It carries no web framework; content hashes are managed SHA-256
(`src/Shared/Sha256.cs`). On Android it checks certificates against the system's roots
(`/system/etc/security/cacerts`), and it draws no pictures: the image tools are never offered.

The calls are the harness protocol's (`docs/harness-protocol.md`) made in process: the same contract types
(`TheKrystalShip.Agent.Contracts`), the same refusal codes (`HarnessErrors`). What is said in a conversation goes by the Agent
Client Protocol, as on a site's page (below). What the front does
over HTTP the embedding app does here through one entry point; what differs is only how the bytes travel. The app
is its own front and its own agent: it names its person, runs its own tools (the agent has no server, so the app takes the calls
with `calls.next`, below, those of the hidden storage tools of a mount its profile declares among them: `files_read` and
`files_bytes` are answered with their JSON as the text; outside a turn the host answers the same calls through its files function, below) and decides who may do what. A request's `plugin` is the id of the agent the call acts for.

## Exports

Strings are UTF-8 and NUL-terminated. What the harness returns, the host frees with `tks_harness_free`.

| Export | What it does |
|---|---|
| `void tks_harness_set_engine(EngineFunctions*)` | Gives the host's model engine. Called once, before `tks_harness_open`. |
| `void tks_harness_set_reader(ReaderFunctions*)` | Gives the host's image reader of its own (below, The image reader). Optional, and called before `tks_harness_open`; a harness given none has the language model read pictures, when it reads them. |
| `void tks_harness_set_embedder(EmbedderFunctions*)` | Gives the host's embedding model (below, The embedder). Optional, and called before `tks_harness_open`; a harness given none finds the memory by its words alone. |
| `void tks_harness_set_files(FilesFunctions*)` | Gives the host's files (below, The files). Optional, and called before `tks_harness_open`; a harness given none cannot reach the app's files outside a turn. |
| `void tks_harness_set_directories(DirectoryFunctions*)` | Gives the host's directories (below, The directories). Optional, and called before `tks_harness_open`; a harness given none reads a directory added to the knowledge from the filesystem. |
| `char* tks_harness_open(const char* open)` | Opens the harness with a `NativeOpen`; null, or why it could not. Opening again, between turns, replaces the harness with one built from the new settings, and closes every reader and connection. |
| `char* tks_harness_call(const char* method, const char* request)` | One call (below): its JSON request in, its JSON reply out. Never null. |
| `void tks_harness_engine_chunk(int64_t send, const char* chunk)` | A chunk of the engine's answer to send `send`, given while the host's `send` runs. |
| `void tks_harness_free(char*)` | Frees what the harness returned. |

`NativeOpen` is `{ stateDirectory, promptsDirectory, contextWindow, settings?, jobs?, embedsPictures? }`: the conversation store is
`harness.db` in the state directory, the base prompts are read from the prompts directory, and `settings` holds
any setting by its configuration key (`Harness:…`, `LlmAgent:…`, `Llm:Model`), as `appsettings.json` would. `jobs`
names the jobs the app fills itself, outside the harness (its own speech recognition and voice), each a `ModelJobStatus`
as the app measured it when it opened the harness; `models.list` reports those in place of the harness's own
(`docs/harness-protocol.md` §14.1). `embedsPictures` says the host's embedding model also embeds pictures, which its embed
function is then asked for (below, The embedder); `models.list` reports it as the embedding job's `pictures`.
The model provider is LiteRT-LM (`Llm:Provider`), on the host's engine. `Harness:FixedTime`, an ISO-8601 instant
with its offset (`2026-11-20T16:05:00+01:00`), is what every clock of the harness reads as now: the time a turn is told,
the times it records, and the time the monitors and notices are fired as of. It stands still, so a behaviour suite's
turns read the same time on every run; waits and timers still run on the system's time.

## Calls

Each reply carries its value, or an `error` (a `HarnessError`) in its place. A reply also carries `error` with
`not-open` before `tks_harness_open`, `unknown-method` for a method it does not know, and `native-failed` when a
request could not be read.

| Method | Request | Reply | Protocol |
|---|---|---|---|
| `profiles.register` | `{ plugin, profile: PluginProfile }` | `{ hash }` | registers the agent's profile in process (`docs/harness-protocol.md` §3); an agent with a server has its definition read from it instead |
| `acp.open` | `{ plugin, opening: AcpOpening, connection? }` | `{ connection }` | `GET /acp` (§5.12), with `mayManageKnowledge` and `watches` always set. With `connection` the opening of one that stands is said again, such as when the person is in another time zone; `not-found` when it stands no more |
| `acp.send` | `{ connection, message }` | `{}` | one message of the client's, as the protocol has it |
| `acp.next` | `{ connection, waitMs }` | `{ messages: [string], ended }` | the messages for the client since the last read |
| `acp.close` | `{ connection }` | `{}` | the connection closed; no turn stops with it |
| `calls.next` | `{ plugin, waitMs }` | `{ calls: [HostCall] }` | what the running turns ask of the app (below), each handed out once |
| `work.start` | `{ plugin, work: QueuedWork }` | `{ turnId }` | the turn of an input that waits, as `work` lists it (`docs/harness-protocol.md` §7.1). An input a turn has taken is answered with that turn; `input-unknown` when none is held |
| `tools.answer` | `{ plugin, turnId, callId, result: ToolResultPost }` | `{}` | the app's answer to a call (§6) |
| `tools.progress` | `{ plugin, turnId, callId, text }` | `{}` | a step of a running call, as `tool.progress` |
| `tools.ask` | `{ plugin, turnId, callId, ask: PermissionAskPost }` | `{ decision: PermissionDecision }` | a running call's ask of the person (§6.2) |
| `permissions.reply` | `{ plugin, subject, turnId, requestId, reply: PermissionReplyPost }` | `{}` | `POST /people/{subject}/turns/{turnId}/permissions/{requestId}` |
| `conversations.compact` | `{ plugin, subject, conversationId, profileHash }` | `{ compaction: CompactionResult }` | `POST /people/{subject}/conversations/{id}/compact` |
| `conversations.branch` | `{ plugin, subject, conversationId, branch: BranchConversationRequest }` | `{ conversation: ConversationInfo, created }` | `POST /people/{subject}/conversations/{id}/branches` |
| `conversations.list` | `{ plugin, subject }` | `{ conversations: ConversationList }` | `GET /people/{subject}/conversations`: the person's conversations under the agent; hidden ones are included and marked `hidden` |
| `conversations.read` | `{ plugin, subject, conversationId }` | `{ conversation: ConversationHistory }` | `GET /people/{subject}/conversations/{id}`: one conversation's history and its branches; an id with no history is an empty one |
| `conversations.warm` | `{ plugin, subject, conversationId }` | `{ warm: ConversationWarming }` | `POST /people/{subject}/conversations/{id}/warm`: `{ warming }`; the host calls it as the person starts to write or speak, or opens a conversation. An empty `conversationId` reads a new conversation's opening. The warm-up runs after the answer and opens the engine's conversation with `prefill` (below) |
| `context.breakdown` | `{ plugin, subject, conversationId }` | `{ context: ContextBreakdown }` | `GET /people/{subject}/conversations/{id}/context`: what is in the conversation's context window now, itemized (`countAvailable` is false, with no lines, when the model file's tokenizer cannot be counted exactly or the engine cannot render); `agent-unavailable` before the agent's profile is registered |
| `turns.rate` | `{ plugin, subject, conversationId, recordId, feedback: FeedbackRequest }` | `{}` | `POST /people/{subject}/conversations/{id}/turns/{recordId}/feedback` |
| `attachments.upload` | `{ plugin, subject, name?, bytes }` (`bytes` base64) | `{ attachment: AttachmentInfo }` | `POST /people/{subject}/attachments?name=` |
| `memories.list` | `{ plugin, subject }` | `{ memories: MemoryList }` | `GET /people/{subject}/memories` |
| `memories.write` | `{ plugin, subject, key, write: MemoryWrite }` | `{ memory: MemoryEntry }` | `PUT /people/{subject}/memories/{key}` |
| `memories.forget` | `{ plugin, subject, key }` | `{}` | `DELETE /people/{subject}/memories/{key}` |
| `memories.read` | `{ plugin, subject, key }` | `{ memory: MemoryEntry }` | `POST /people/{subject}/memories/{key}/read` |
| `models.list` | `{}` | `{ models: ModelJobList }` | `GET /models`: the jobs the assistant's models do and what fills each |
| `memories.embed` | `{ plugin, subject, limit }` | `{ embedded, waiting }` | embeds up to `limit` (32 when absent) of the passages of the agent's entries that have no vector of what they say now, newest first, through the host's embedder, and answers how many it embedded and how many still wait; `limit` 0 only counts them. An entry is one passage unless it is longer than one. It embeds none while the embedder answers `unavailable` |
| `past.read` | `{ plugin, subject }` | `{ past: PastConversations }` | `GET /people/{subject}/past-conversations` |
| `past.set` | `{ plugin, subject, on }` | `{ past: PastConversations }` | `PUT /people/{subject}/past-conversations` |
| `past.index` | `{ plugin, subject, limit }` | `{ indexed, waiting }` | one bounded pass over the person's stored conversations with the agent: puts about `limit` (32 when absent) turns that are not in the search yet into it, a whole conversation at a time, embeds up to `limit` of the turns' passages that have no vector through the host's embedder, and answers how many it embedded and how many still wait, the turns not read yet among them; `limit` 0 only counts them. While the embedder answers `unavailable` it embeds none, and what it read is found by its words. The host calls it when its embedder is loaded and the phone is idle, as it calls `memories.embed`. A turn that ends is put into the search as it is recorded and waits here only for its vector |
| `knowledge.list` | `{ plugin }` | `{ sources: KnowledgeSourceList }` | `GET /knowledge`: the agent's folder first, then the directories added (`docs/harness-protocol.md` §10.3, §10.4); the knowledge belongs to no person, so no call names a subject, and the phone's one person is its operator |
| `knowledge.browse` | `{ plugin, path? }` | `{ browse: KnowledgeBrowse }` | `GET /knowledge/browse`: the directories the host's functions list (below, The directories) |
| `knowledge.add` | `{ plugin, add: KnowledgeDirectoryAdd }` | `{ source: KnowledgeSource }` | `POST /knowledge/directories`; `bad-request` for a path the host does not read as a directory, `conflict` naming the source it overlaps |
| `knowledge.removeSource` | `{ plugin, source }` | `{}` | `DELETE /knowledge/sources/{source}`: the directory is untouched |
| `knowledge.read` | `{ plugin, source, path? }` | `{}` | `POST /knowledge/sources/{source}/read`: marks the source, or one file, to be read again; the next pass reads it |
| `knowledge.entries` | `{ plugin, source, path?, offset?, limit? }` | `{ entries: KnowledgeEntryList }` | `GET /knowledge/sources/{source}/entries` |
| `knowledge.document` | `{ plugin, source, path }` | `{ document: KnowledgeDocument }` | `GET /knowledge/sources/{source}/document` |
| `knowledge.labels` | `{ plugin, source, labels: KnowledgeLabels }` | `{}` | `PUT /knowledge/sources/{source}/labels` |
| `knowledge.remove`, `knowledge.putBack` | `{ plugin, source, path }` | `{}` | `POST /knowledge/sources/{source}/remove` and `/put-back`: the file stays where it is |
| `knowledge.describe` | `{ plugin, source, description: KnowledgeDescription }` | `{}` | `PUT /knowledge/sources/{source}/description` |
| `knowledge.forgetDescription` | `{ plugin, source, path }` | `{}` | `DELETE /knowledge/sources/{source}/description` |
| `knowledge.newFolder` | `{ plugin, path }` | `{}` | `POST /knowledge/folder/folders`; `conflict` when taken |
| `knowledge.newDocument`, `knowledge.edit` | `{ plugin, write: KnowledgeDocumentWrite }` | `{ document: KnowledgeDocumentRow }` | `POST` and `PUT /knowledge/folder/documents` |
| `knowledge.upload` | `{ plugin, folder?, name, bytes }` | `{ document: KnowledgeDocumentRow }` | `POST /knowledge/folder/upload`; `bytes` is base64 on the wire; `conflict` when the name is taken |
| `knowledge.drafts` | `{ plugin }` | `{ drafts: KnowledgeDrafts }` | `GET /knowledge/drafts` |
| `knowledge.write` | `{ plugin, key, write: KnowledgeWrite }` | `{ section: KnowledgeSection }` | `PUT /knowledge/drafts/{key}`: a draft the person changes; `not-found` for a key that is no draft |
| `knowledge.confirm` | `{ plugin, id, folder? }` | `{ document: KnowledgeDocumentRow }` | `POST /knowledge/write-ups/{id}/confirm`; `not-found` for a write-up with no draft, or a folder that is not there |
| `knowledge.discard` | `{ plugin, id }` | `{}` | `DELETE /knowledge/write-ups/{id}` |
| `knowledge.run` | `{ plugin?, pictures? }` | `{ embedded, described, waiting }` | one bounded pass of the runner (§10.3) over the agent's sources, or every agent's: it reads what changed, embeds the passages that wait and describes at most `pictures` pictures that wait (0 describes none); the host calls it when its embedder is loaded and the phone is idle, as it calls `memories.embed` |
| `memories.proposal` | `{ plugin, subject, key, accept }` | `{ memory: MemoryEntry }` | `POST /people/{subject}/memories/{key}/proposal`: the person's answer to the day a reading proposed (`proposedDay`); accepted, a `reminder` notice falls due the day before |
| `memories.file` | `{ plugin, subject, key, fileId }` | `{ mimeType, bytes }` (`bytes` base64) | `GET /people/{subject}/memories/{key}/files/{fileId}` |
| `memories.sealed` | `{ plugin, subject, key }` | `{ sealed: { body?, files: [{ id, bytes }] } }` (bytes base64) | a private entry's text and files as the app sealed them, for the app to open (below); `not-found` for no such entry, `bad-request` for one that is not private |
| `memories.open` | `{ plugin, turnId, callId, opening: { body?, pictures?: [{ id, bytes }], refused? } }` | `{}` | the app's answer to a turn that asks to open an entry (below); `call-unknown` for a call that asked nothing, `call-closed` once answered or ended, `bad-request` for an answer with neither `body` nor `refused` (`declined` or `away`) |
| `person.read` | `{ plugin, subject }` | `{ person: PersonProfile }` | `GET /people/{subject}/profile` |
| `person.write` | `{ plugin, subject, key, write: PersonFactWrite }` | `{ fact: PersonFact }` | `PUT /people/{subject}/profile/{key}` |
| `person.clear` | `{ plugin, subject, key }` | `{}` | `DELETE /people/{subject}/profile/{key}` |
| `work` | `{ plugin }` | `{ work: PluginWork, polls: [MonitorPoll] }` | what the agent's conversations hold for the host to start: running turns, unfinished conversations and due queued messages, a monitor's wake and sub-agents' reports among them (`docs/harness-protocol.md` §7.1; reports told together are one entry, whose `source.reports` lists them), and the monitors' polls now due, each `{ plugin, monitorId, subject, conversationId, tool, arguments, zone }`, which the app calls as the person and answers with `monitors.answer`; the harness over HTTP starts this work itself |
| `monitors.answer` | `{ plugin, monitorId, result: WorkCheckPost, at? }` | `{}` | what the app's call of a monitor's poll returned: the harness wakes the conversation when it meets the monitor's condition, and sets the next poll; `at` is the time it answers as, the harness's now when absent |
| `monitors.round` | `{ plugin, at }` | `{ polls: [MonitorPoll], nextAt? }` | one round of the monitors as of `at`, for a behaviour suite whose clock stands still: clocks and ends due by then fire, and the polls due are handed out |
| `monitors.list` | `{ plugin, subject, conversationId? }` | `{ monitors: MonitorList }` | `GET /people/{subject}/monitors`, or `GET /people/{subject}/conversations/{id}/monitors` when it names a conversation; a monitor's change is heard as `clock.changed` |
| `monitors.stop` | `{ plugin, subject, monitorId }` | `{}` | `DELETE /people/{subject}/monitors/{monitorId}`; a monitor the person holds no standing one of is `not-found` |
| `tools.switches` | `{ plugin }` | `{ switches: ToolSwitchList }` | `GET /tools/switches`: on a phone the person is the operator; an agent with no profile registered is `not-found` |
| `tools.switch` | `{ plugin, subject, tool, on }` | `{ switches: ToolSwitchList }` | `PUT /tools/switches/{tool}`, switched by `subject`; the profile is registered again and the next turn of each conversation takes it; a tool the model is never offered is `not-found`, a fixed one `bad-request` |
| `hooks.list` | `{ plugin }` | `{ hooks: HookList }` | `GET /hooks`: on a phone the person is the operator; an agent with no profile registered is `not-found` |
| `hooks.set` | `{ plugin, subject, name, on }` | `{ hooks: HookList }` | `PUT /hooks/{name}`: from each conversation's next turn; an unknown hook is `not-found` |
| `hooks.write` | `{ plugin, subject, hook: HookWrite, name? }` | `{ hooks: HookList }` | `POST /hooks`, or with `name` `PUT /hooks/{name}/text`; a hook that could not work is `bad-request` with the reason, and every one is where `Harness:Hooks:Scripts` is off |
| `hooks.remove` | `{ plugin, subject, name }` | `{ hooks: HookList }` | `DELETE /hooks/{name}`: one the person wrote; the harness's own is `bad-request` |
| `clock.tick` | `{}` | `{ nextAt? }` | one round of the hosted harness's monitor and notice clocks as of now: fires the monitors' times and ends that are due as queued wakes (a time that passed while nothing ran fires once, late) and holds their due polls for `work`, says each due notice is due, signals `work.changed` when a wait of sub-agents' reports has ended, and answers when the next monitor, notice or end of such a wait falls due; absent when none does |
| `signals.next` | `{ waitMs }` | `{ signals: [{ type, plugin?, subject?, noticeId?, kind?, conversationId?, turnId? }] }` | what changed since the last call (below); waits up to `waitMs` when nothing has |
| `notices.list` | `{ plugin, subject }` | `{ notices: NoticeList }` | `GET /people/{subject}/notices`: what the harness owes the person that is due now (decision 0148) |
| `notices.told` | `{ plugin, subject, noticeId }` | `{}` | `PUT /people/{subject}/notices/{id}/told`; a notice the person does not have is `not-found` |
| `inbox.list` | `{ plugin, subject, conversationId }` | `{ inbox: ConversationInbox }` | `GET /people/{subject}/conversations/{id}/inbox` |
| `inbox.change` | `{ plugin, subject, conversationId, inputId, delivery }` | `{}` | `PATCH .../inbox/{inputId}`; an input the inbox no longer holds is `input-unknown`, and a sub-agent's report stays as it is |
| `inbox.cancel` | `{ plugin, subject, conversationId, inputId }` | `{}` | `DELETE .../inbox/{inputId}`; a sub-agent's report stays |
| `voice.open` | `{ plugin, subject, open: VoiceOpen }` | `{ session: VoiceSession }` | `PUT /people/{subject}/voice`: opens the person's voice session, or moves it (`docs/harness-protocol.md` §12.1) |
| `voice.get` | `{ plugin, subject }` | `{ session }` | `GET /people/{subject}/voice`; none open is `voice-closed` |
| `voice.close` | `{ plugin, subject }` | `{}` | `DELETE /people/{subject}/voice` |
| `voice.utterance` | `{ plugin, subject, utterance: { text?, language?, continues?, endOfTurn?, audioMs?, unheard?, muted? } }` | `{ outcome: VoiceOutcome }` | `POST /people/{subject}/voice/utterances` with text, a settle (`{ continues }`) or unheard speech (`{ unheard: true }`): the app hears with its own recogniser, so the harness takes no audio. In a session opened with `endpointing: "client-verdict"` a spoken segment carries the app's verdict on the utterance's joined audio (below). A turn it opens (`turnId`) is followed with `turns.follow`; no session is `voice-closed`, none of `text`, `continues` and `unheard` is `bad-request` |
| `approvals.list` | `{ plugin, subject }` | `{ permissions: PermissionList }` | `GET /people/{subject}/permissions` |
| `approvals.remove` | `{ plugin, subject, id }` | `{}` | `DELETE /people/{subject}/permissions/{id}` |

**An app's voice session judges where a turn ends on its own verdict.** The app owns the microphone and hears with its own
recogniser, segment by segment, and runs the end-of-turn model (Smart Turn's fp32 build, the one the host's speech daemon
runs) on its own audio. It opens the session with `endpointing: "client-verdict"` and is answered `endpointing:
{ stopMs, fallbackMs }`. Each segment is `voice.utterance` with `text`, the segment's own words, and `endOfTurn` and
`audioMs`, the verdict and the length of the utterance's audio from the segment that began it to this one, which the app
joins itself; a segment that continues a `provisional` outcome names it in `continues`, and `fallbackMs` of quiet after one is
a settle. The harness applies every rule as it does to the daemon's verdict (`docs/harness-protocol.md` §12.1, "Endpointing").
`endpointing: "harness"` asks for the daemon's verdict, which an app has none of, so it is answered no endpointing and every
utterance is whole.

**While the person is muted by voice the app sends `{ text, muted: true }`** for each thing its recogniser reads, with no verdict and
no `continues`, and nothing for speech with no words. `mute` is the outcome that begins it, and the app settles what is open if that
outcome is `provisional`; `unmute`, or the person's own press, ends it (`docs/harness-protocol.md` §12.1).

**Speech the app's recogniser put into no words is sent as unheard.** When the app's voice detector or its recogniser heard
the beginning of speech and the recogniser returned no match, the app sends `voice.utterance` with `{ unheard: true }` and
nothing else. Where an answer is awaited (an ask waits, or the last turn ended with a question) the outcome is `unclear` with
a `say` that asks the person to say it again; anywhere else it is `empty`. It changes nothing the session holds
(`docs/harness-protocol.md` §12.1, "Unheard speech").

## The Agent Client Protocol

An app holds its conversations by messages of the Agent Client Protocol, version 2, as a page and an editor do (`docs/harness-protocol.md` §5.12): it sends messages,
is told the turns, answers asks, stops a turn, and reads and changes what a conversation may do unasked. `acp.open` names the
person and answers a connection. Each message the app's client writes is an `acp.send`, given in order. `acp.next` answers every message told since the last read, waiting up to
`waitMs` when there is none yet, and `ended` says that nothing more will come. With `surface: true` a turn is told whole, and a conversation's history is read with
`conversations.read`. One connection serves every conversation. A turn that something else began (`work.start`, a voice session) is told once `session/resume` names it.

**A connection that stands says nothing of the person being there.** It is opened for the app's process, so what an answer's end owes the person (`notices.list`) is owed though the
connection was told of it; the app tells it, or records it told when the conversation is on its screen. Opening the harness again ends every connection.

## What a turn asks of the app

The protocol has no word for a tool that the client runs, so the app takes those calls beside the connection. `calls.next` answers every call that waits, in the order they were made,
waiting up to `waitMs` when there is none:

```json
{ "turnId": "t_…", "callId": "tc_0", "tool": "send_text", "arguments": { }, "answers": [ ], "resume": { } }
{ "turnId": "t_…", "callId": "tc_1", "open": { "key": "policy", "summary": "Car insurance policy." } }
```

The first asks for a tool of the app's to run, and is answered with `tools.answer`; meanwhile the app may say what it is at (`tools.progress`) or put it to the permission rules
(`tools.ask`), whose answer the connection tells. `answers` and `resume` are there when the call goes on after the person answered a question it asked (`docs/harness-protocol.md`
§6). The second asks for a private entry to be opened, and is answered with `memories.open`. A call whose turn is over, or is being stopped, is handed out to nobody.

## Private entries

The harness in an app keeps private memory entries (`docs/harness-protocol.md` §10, Private entries): the app seals them
with a key of the device's that the harness never holds, and opens them when `recall` asks. Opening sets
`Harness:PrivateMemory`, which the harness over HTTP leaves off.

- **Sealing** is the app's, before the write: `memories.write` with `private: true` carries the sealed text in
  `sealedBody` and each sealed file in `sealedFiles`. `memories.list` lists the entry with `private: true` and an empty
  `body`; `memories.sealed` gives its sealed text and files back, which the app opens for its own Memory page, and
  `memories.file` gives one file's sealed bytes.
- **Opening for a turn.** `recall` of a private entry's key asks the app through `calls.next`
  (`open: { key, summary }`), and its call waits until the app answers with `memories.open` or the turn ends. The app
  reads the sealed bytes with `memories.sealed`, opens them as its key allows (the person's unlock, asked on screen),
  and answers `{ body, pictures }` with the text and the pictures in clear, or `{ refused: "declined" }` when the person
  refused or cancelled and `{ refused: "away" }` when nothing of the app is on screen to ask. What it answers is shown to
  the model for that turn and never written back to the memory.

## Clocks, signals and notices

The harness on a host runs three background services for this: a driver that runs the monitors, a clock that says when a
notice falls due, and a driver that starts queued work. The harness in an app runs none of them: the process is frozen or ended
between uses, so a timer in it would be the wrong shape. The app drives the same work itself.

- **Opening and ringing.** After `profiles.register` (a monitor whose agent has no profile waits for it), the app calls
  `clock.tick` when it opens and whenever its alarm rings, then `work` to start what is queued. `nextAt` is when to arm one
  exact alarm; absent, there is nothing to arm. A harness that was not running fires what fell due meanwhile once.
- **`signals.next`** is the one way the harness pushes: the app keeps a call open on a thread of its own, as it does for
  `acp.next` and `calls.next`. Each signal names what to read again and carries no content:

  | `type` | When | The app |
  |---|---|---|
  | `work.changed` (`plugin`) | a turn ended, a wake was held in an inbox, or a wait of reports ended | reads `work` and starts what is queued |
  | `clock.changed` | a monitor was made, looked, woke or ended, a notice with a time ahead was made, or a sub-agent's report began to wait | calls `clock.tick` and arms the alarm for `nextAt` |
  | `notice.due` (`plugin`, `subject`, `noticeId`, `kind`, `conversationId`, `turnId`) | a notice became due | calls `notices.list`, tells what is due, then `notices.told` |
  | `voice.opened` (`plugin`, `subject`, `conversationId`, `sessionId`, `session`) | the person's voice session opened | shows the voice overlay |
  | `voice.closed` (`plugin`, `subject`, `conversationId`, `sessionId`, `reason`) | it ended: `button`, `spoken` or `moved` | closes the overlay |
  | `voice.heard` (`plugin`, `subject`, `conversationId`, `sessionId`, `outcome`) | an utterance was heard and what it became | shows the exchange |

  Signals of a kind wait together while unread: `work.changed` once per agent, `clock.changed` once, `notice.due` once per
  notice. A `voice.*` signal is one frame of the session and carries it (`session`, `reason`, `outcome`), since the session
  is not a list to read again; the app's process is the session's life, so none ends as `gone`. A signal is a hint to read, never the record: the lists (`work`, `notices.list`) are what to act on.
- **Notices** are what the harness owes the person: an ask that waits on them, the end of a run that has something to
  say, and a reminder of a memory entry whose proposed day they accepted (`reminder`, `{ key, summary, day }`, of no
  conversation). The harness tells nothing itself; the app is the deliverer, tells what is due (a notification) and
  records it told. A notice settles when its ask is answered or lapses, when the person opens its conversation
  (`conversations.read`, or a message they send in it), or, for a reminder, when its entry is forgotten. A reminder is made
  with its time ahead, so `clock.changed` follows it and `nextAt` holds it until it falls due: the app's alarm rings for it
  as for a monitor.
- **A monitor's poll** is decided as on a host (`docs/harness-protocol.md` §5.8), with one step the app supplies. `work` hands
  out each poll that is due once, in `polls`. The app runs the named tool of its own, outside any turn and with nobody to ask: a
  tool that would ask the person first is not run and answers as an error. It then calls `monitors.answer` with the
  monitor's id and the tool's result text (`isError` true when it failed or was refused). The harness holds a wake in the
  conversation's inbox when the result meets the monitor's condition, for the app to start with `work.start`; a failed call wakes nobody and the monitor watches on. A poll that is not answered is handed out again after
  `Harness:Monitor:PollTimeout`.
- **Sub-agents** run through the same calls. The `subagent` tool puts each child's task in its own conversation's inbox,
  which `work` lists as queued input; the app starts its turn with `work.start`. A child's end puts a report
  in its parent's inbox. The reports are due in `work` once none of the parent's children works any more, or ten minutes after
  the first (`docs/harness-protocol.md` §5.10), which `clock.tick` answers as `nextAt`: the alarm rings for it as for a
  monitor. The one entry of `work` starts the turn that tells them all; the `source` its first state names lists every report,
  those that came since `work` was read included, where an inbox row holds one. The app has one model engine: turns
  that run at once take it one at a time, in the order they ask, and none is refused as busy (`Llm:Scheduler:MaxQueuePerSlot`
  is raised for it). The engine's one conversation is reopened when the turn it serves changes, so alternating turns cost a
  prompt read each time they switch.
- **An answer's `source`** (`PermissionReplyPost.source`, decision 0149) is what the app names its surface as; the harness
  records it with the answer, on `permission.replied` and in the history.

## The engine

The host's engine is a LiteRT-LM engine (`ILiteRtLmEngine`, the provider's own interface): it holds one
conversation, opened with its instruction, tools and history, and is sent one message at a time. The records
are `LiteRtLmJsonContext`'s.

```c
typedef struct {
    int   (*pictures)(void);                               // tokens one picture costs, 0 when none are read
    char* (*open)(const char* conversation);               // LiteRtLmConversation; null, or an error to free
    void  (*send)(int64_t send, const char* message, int maxTokens);  // LiteRtLmMessage; maxTokens -1 for none
    void  (*cancel)(int64_t send);                          // stop that send's answer
    void  (*free)(char*);                                   // frees what open, describe and render returned
    char* (*describe)(void);                                // LiteRtLmReading: the model file and a rendering fingerprint
    char* (*render)(const char* request);                   // LiteRtLmRenderRequest -> LiteRtLmRendering, to free
} EngineFunctions;
```

`open` gives the conversation to hold: its `systemInstruction`, `tools` and `messages`, and `prefill`. With `prefill`
true the engine reads all of it as it opens, so the next `send` reads only its own message; the harness sets it on a
warm-up (`conversations.warm`), which is the one open made ahead of a send. With `prefill` false the engine reads the
conversation with the next message. `sampling` is the top-k, top-p and temperature its answers are sampled with; absent, the
engine keeps its own. With `withoutThinking` true the model does not reason in the conversation, whatever the person chose: the
harness sets it on its own work, such as a summary, whose few tokens the reasoning would take. `keep` true says later conversations are expected to open the same way: the host may
read the opening once, leave that conversation untouched and answer in a copy of it. The harness keeps one opening, and changes
it only when another comes a second time.

`describe` says what the engine reads with: the path of the model file it loaded (whose tokenizer counts the
prompt's tokens), a fingerprint that changes with the model and the reasoning choice, which change the text a
request renders to, `heldTokens`: the engine's own count of the conversation it holds (`getTokenCount()`, the
messages it prefilled and every token it decoded), omitted when it holds none or is answering, and `open`: whether a
conversation is open in the engine. A host that lets its model go, or puts an opening off to the first message, answers
`open` false until the next `open`: `conversations.warm` then has the conversation read again, where it skips one that the engine
still holds. A host that omits `open` is taken to hold what it was sent. `render` opens a scratch conversation from the request's conversation (its instruction, tools and
history, with constrained decoding left off, which only a send needs), renders what the engine would prefill for the
request's last message (the whole prompt, since nothing is prefilled yet), and closes it; with no last message it
renders the conversation's opening. The open conversation is untouched, and the host runs `render` on the engine's
thread between its other work. Its answer is `{ "text": ... }` or `{ "error": ... }`.

`send` returns once the host has given every chunk of the answer to `tks_harness_engine_chunk` under the send's
id: text as it is written, the reasoning as it is written when the host opened the conversation thinking
(`thinking`, apart from `text`; the turn streams it as `thinking.delta`), the tool calls made, and last a chunk
that is `done` with the prompt and response token counts, or that names a `failure` (`unreadable_tool_call`,
`engine_failed`). The `done` chunk's `promptTokens` is what the conversation held when the answer began, the message
just sent included, and `responseTokens` what it decoded. It also carries `prefill`, the text the conversation
prefilled for that message, rendered by the conversation itself just before the message was sent (the whole prompt for
a new conversation, the message alone when it goes on), and `reopened` when the host opened the conversation again from
every message sent to it before answering (a changed thinking choice, a reloaded engine). The harness counts the
conversation the engine holds from these: a message's tokens are the growth between two sends, a reply's the tokens
decoded, and `prefill` counted by the model's tokenizer is the check that the growth is what the engine rendered. The harness calls the engine
on its own threads, one request at a time.

## The embedder

The host's embedding model turns a text into a vector that places it by meaning, so the harness finds the memory's
entries that bear on a request across wordings and languages (`docs/harness-protocol.md` §5, the reminder; §10). The
harness keeps each entry's vector beside the entry; the host only embeds.

```c
typedef struct {
    char* (*model)(void);                 // the model's id, known without loading it; null when the host has none
    char* (*embed)(const char* request);  // { kind, text, mimeType?, data? } -> { model, vector } or { unavailable }
    void  (*free)(char*);                 // frees what model and embed returned
} EmbedderFunctions;
```

`kind` is `query`, the words a person asks with, or `document`, a text embedded in the background. `text` is already
phrased as the model's family words a query or a document (tks-embedding's families; a model no family knows gets its
text as it is), and the host embeds it as it is sent; `kind` only says whether a person waits for it, so a `query` may
load the model for itself. `vector` is the normalised vector as a JSON array of numbers, and `model` the id of the model that
made it, which every vector of the entries is kept under: a vector of another model is never compared, and when the id
changes the entries wait to be embedded again. `unavailable` says no embedder is loaded now; the harness then finds the
memory by its words alone and embeds nothing.

A model that also embeds pictures (`NativeOpen.embedsPictures`) is asked for them in the same function: `kind` is
`picture`, `text` is empty, and `mimeType` and `data` (base64) are the picture as the mount answers it, at most 2048
pixels on the longer side. Its vector lies in the same space as its texts, so a picture is compared with a `query`, and
the model id is the one the picture's vector is kept under. A host whose model embeds no pictures never sets the flag
and is never asked; its pictures are found by name, day, folder and place, and by their descriptions when the person
turned those on.

The harness embeds a turn's message as it composes the turn's reminder, and an entry only through `memories.embed`: the
host calls it when its embedder is loaded and nothing else needs it, as an app's idle pass does after its readings. The
agent's knowledge is read and embedded the same way, through `knowledge.run`.

## The files

An app whose agent declares a mount answers the mount's hidden storage calls (`files_read`, `files_bytes`, `files_content`,
`files_write`, `files_glob`, `files_grep`) during a turn as calls of `calls.next`. Outside any turn the host gives one more
function, which answers the same calls with the same bodies:

```c
typedef struct {
    char* (*call)(const char* request);   // { plugin, subject, tool, arguments } -> { text, isError? }
    void  (*free)(char*);                 // frees what call returned
} FilesFunctions;
```

`tool` is one of the hidden storage tools, `arguments` the JSON text of its request, and `text` the JSON text of its answer
(`FilesBytesAnswer` for `files_bytes`), or, with `isError`, a sentence in words. The harness calls it on its own
threads.

## The directories

A directory an app adds to an agent's knowledge is one the process cannot reach by path (the phone's shared storage), so the
app lists, states and reads its files itself. The host gives one function:

```c
typedef struct {
    char* (*call)(const char* request);   // { op, path } -> { exists, directories?, files?, bytes? }
    void  (*free)(char* answer);
} DirectoryFunctions;
```

`op` is one of:

- `directories`: `path` is a directory; the answer lists the directories under it (`{ name, path, files? }`), or
  `exists: false` for a path that is none the host reads. `knowledge.browse` and `knowledge.add` ask it.
- `files`: `path` is the root of an added directory; the answer lists every file under it as `{ path, version, kind, size?,
  day?, place?, mimeType? }`: `path` absolute under the root, `version` a string that changes when the file's bytes do, `kind`
  one of `text`, `document`, `picture`, `video` and `other`, `day` as `yyyy-MM-dd`. The harness applies the source's rules
  (a hidden name and what an operator removed are left out) and reports what changed since the last pass.
- `read`: `path` is a file the host listed; the answer's `bytes` (base64) are its bytes, or `exists: false` when it is gone.

The agent's own folder under the state directory is read from the filesystem whether or not the host gives the function.

## The image reader

An image reader of its own reads a picture into words, which the language model is given in the picture's place: a
language model that reads no pictures still answers about one, and a person may choose a reader over the language
model's own eyes. Given one, every picture goes through it: a turn's attachments, a tool's pictures (`recall`'s,
`view_image`'s) and the memory's readings (`memories.read`), at the one point where pictures join a request
(`PictureReading` in `TheKrystalShip.Llm`); each picture is then shown to the model as
`[<name>, as the image reader read it: <words>]`. A reading is kept by the picture's hash and the reader's model while
the harness runs, so a picture a conversation replays is not read again.

```c
typedef struct {
    char* (*model)(void);                 // the reader's model id, known without loading it; null when the host gives none
    char* (*read)(const char* request);   // { mimeType, bytes (base64), instruction } -> { text } or { unavailable }
    void  (*free)(char*);                 // frees what model and read returned
} ReaderFunctions;
```

`instruction` is the harness's, the same for every reader: copy the picture's text exactly, line by line, then say what
it shows. `unavailable` says the picture could not be read now, and the model is told so in its place. `models.list`
names the image reader `host`, with the reader's model, while one is given.

