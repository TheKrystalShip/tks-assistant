# The harness's native interface

`libtksharness.so` (`src/Harness.Native`) is the harness for an app's own process: `TheKrystalShip.Harness.Core`
behind a C interface, compiled ahead of time. `scripts/build-android.sh` builds it for Android
(`linux-bionic-arm64`) with the SQLite library its conversation store opens and the OpenSSL its TLS uses (web
search, page fetch), and copies out the base prompts. A `harness-native-v*` tag publishes the four libraries and
the prompts as `tks-harness-android-arm64-<version>.tar.gz` on the tag's release, with its SHA-256 beside it
(`.github/workflows/android.yml`). It carries no web framework; content hashes are managed SHA-256
(`src/Shared/Sha256.cs`). On Android it checks certificates against the system's roots
(`/system/etc/security/cacerts`), and it draws no pictures: the image tools are never offered.

The calls are the plugin protocol's (`docs/harness-protocol.md`) made in process: the same contract types
(`TheKrystalShip.Agent.Contracts`), the same frames, the same refusal codes (`HarnessErrors`). Everything a
plugin does over HTTP it does here through one entry point; what differs is only how the bytes travel.

## Exports

Strings are UTF-8 and NUL-terminated. What the harness returns, the host frees with `tks_harness_free`.

| Export | What it does |
|---|---|
| `void tks_harness_set_engine(EngineFunctions*)` | Gives the host's model engine. Called once, before `tks_harness_open`. |
| `char* tks_harness_open(const char* open)` | Opens the harness with a `NativeOpen`; null, or why it could not. Opening again, between turns, replaces the harness with one built from the new settings, and closes every reader. |
| `char* tks_harness_call(const char* method, const char* request)` | One call (below): its JSON request in, its JSON reply out. Never null. |
| `void tks_harness_engine_chunk(int64_t send, const char* chunk)` | A chunk of the engine's answer to send `send`, given while the host's `send` runs. |
| `void tks_harness_free(char*)` | Frees what the harness returned. |

`NativeOpen` is `{ stateDirectory, promptsDirectory, contextWindow, home, settings? }`: the conversation store is
`harness.db` in the state directory, the base prompts are read from the prompts directory, `home` is the install's
id, the name this harness gives itself in a conversation's `moved` entries (`Harness:Home`,
`docs/harness-protocol.md` §9.6), and `settings` holds
any setting by its configuration key (`Harness:…`, `LlmAgent:…`, `Llm:Model`), as `appsettings.json` would.
The model provider is LiteRT-LM (`Llm:Provider`), on the host's engine.

## Calls

Each reply carries its value, or an `error` (a `HarnessError`) in its place. A reply also carries `error` with
`not-open` before `tks_harness_open`, `unknown-method` for a method it does not know, and `native-failed` when a
request could not be read.

| Method | Request | Reply | Protocol |
|---|---|---|---|
| `profiles.register` | `{ plugin, profile: PluginProfile }` | `{ hash }` | `PUT /profiles/{plugin}` |
| `turns.start` | `{ plugin, request: TurnRequest }` | `{ turnId, held? }` | `POST /turns`; a request with `resume` continues the conversation's unfinished turn, and one with `continue` picks up its last turn (`docs/harness-protocol.md` §5.6). `held` is the `input.held` frame of a message the conversation's inbox holds, and `turnId` then the turn taking input there (§5.7) |
| `turns.follow` | `{ plugin, turnId, after }` | `{ reader }` | `GET /turns/{turnId}/events?after=` |
| `turns.next` | `{ reader, waitMs }` | `{ frames: [{ seq, event, json }], finished }` | the stream's next frames |
| `turns.close` | `{ reader }` | `{}` | the stream closed |
| `turns.cancel` | `{ plugin, turnId }` | `{}` | `DELETE /turns/{turnId}` |
| `tools.answer` | `{ plugin, turnId, callId, result: ToolResultPost }` | `{}` | `POST /turns/{turnId}/tools/{callId}` |
| `tools.progress` | `{ plugin, turnId, callId, text }` | `{}` | `POST …/tools/{callId}/progress` |
| `tools.ask` | `{ plugin, turnId, callId, ask: PermissionAskPost }` | `{ decision: PermissionDecision }` | `POST …/tools/{callId}/permission` |
| `permissions.reply` | `{ plugin, subject, turnId, requestId, reply: PermissionReplyPost }` | `{}` | `POST /people/{subject}/turns/{turnId}/permissions/{requestId}` |
| `conversations.compact` | `{ plugin, subject, conversationId, profileHash }` | `{ compaction: CompactionResult }` | `POST /people/{subject}/conversations/{id}/compact` |
| `conversations.branch` | `{ plugin, subject, conversationId, branch: BranchConversationRequest }` | `{ conversation: ConversationInfo, created }` | `POST /people/{subject}/conversations/{id}/branches` |
| `conversations.move` | `{ plugin, subject, conversationId }` | `{ conversation: ConversationInfo }` | `POST /people/{subject}/conversations/{id}/move`; takes the conversation to this install (§9.6) |
| `conversations.list` | `{ plugin, subject }` | `{ conversations: ConversationList }` | `GET /people/{subject}/conversations`: the person's conversations under the plugin, each with its home; hidden ones are included and marked `hidden` |
| `conversations.read` | `{ plugin, subject, conversationId }` | `{ conversation: ConversationHistory }` | `GET /people/{subject}/conversations/{id}`: one conversation's history, its home and its branches; an id with no history is an empty one |
| `conversations.hide` | `{ plugin, subject, conversationId }` | `{}` | `DELETE /people/{subject}/conversations/{id}` |
| `turns.rate` | `{ plugin, subject, conversationId, recordId, feedback: FeedbackRequest }` | `{}` | `POST /people/{subject}/conversations/{id}/turns/{recordId}/feedback` |
| `attachments.upload` | `{ plugin, subject, name?, bytes }` (`bytes` base64) | `{ attachment: AttachmentInfo }` | `POST /people/{subject}/attachments?name=` |
| `memories.list` | `{ subject }` | `{ memories: MemoryList }` | `GET /people/{subject}/memories` |
| `memories.write` | `{ plugin, subject, key, write: MemoryWrite }` | `{ memory: MemoryEntry }` | `PUT /people/{subject}/memories/{key}` |
| `memories.forget` | `{ subject, key }` | `{}` | `DELETE /people/{subject}/memories/{key}` |
| `person.read` | `{ plugin, subject }` | `{ person: PersonProfile }` | `GET /people/{subject}/profile` |
| `person.write` | `{ plugin, subject, key, write: PersonFactWrite }` | `{ fact: PersonFact }` | `PUT /people/{subject}/profile/{key}` |
| `person.clear` | `{ plugin, subject, key }` | `{}` | `DELETE /people/{subject}/profile/{key}` |
| `work` | `{ plugin }` | `{ work: PluginWork }` | `GET /work` |
| `inbox.list` | `{ plugin, subject, conversationId }` | `{ inbox: ConversationInbox }` | `GET /people/{subject}/conversations/{id}/inbox` |
| `inbox.change` | `{ plugin, subject, conversationId, inputId, delivery }` | `{}` | `PATCH .../inbox/{inputId}`; an input the inbox no longer holds is `input-unknown` |
| `inbox.cancel` | `{ plugin, subject, conversationId, inputId }` | `{}` | `DELETE .../inbox/{inputId}` |
| `approvals.list` | `{ plugin, subject }` | `{ permissions: PermissionList }` | `GET /people/{subject}/permissions` |
| `approvals.remove` | `{ plugin, subject, id }` | `{}` | `DELETE /people/{subject}/permissions/{id}` |
| `rules.list` | `{ plugin, subject, conversationId }` | `{ rules: ConversationRuleList }` | `GET /people/{subject}/conversations/{id}/rules` |
| `rules.set` | `{ plugin, subject, conversationId, rule: { permission, allowed } }` | `{ rules: ConversationRuleList }` | `POST /people/{subject}/conversations/{id}/rules` |
| `sync.conversations.pull` | `{ plugin, subject, after, limit? }` | `{ page: ConversationSyncPage }` | `GET /people/{subject}/sync/conversations?after=&limit=` (`docs/harness-protocol.md` §10.2) |
| `sync.conversations.push` | `{ plugin, subject, push: ConversationSyncPush }` | `{ result: SyncWriteResult }` | `POST /people/{subject}/sync/conversations` |
| `sync.memory.pull` | `{ plugin, subject, after, limit? }` | `{ page: KeyedSyncPage }` | `GET /people/{subject}/sync/memory` |
| `sync.memory.push` | `{ plugin, subject, push: KeyedSyncPush }` | `{ result: SyncWriteResult }` | `POST /people/{subject}/sync/memory` |
| `sync.profile.pull` | `{ plugin, subject, after, limit? }` | `{ page: KeyedSyncPage }` | `GET /people/{subject}/sync/profile` |
| `sync.profile.push` | `{ plugin, subject, push: KeyedSyncPush }` | `{ result: SyncWriteResult }` | `POST /people/{subject}/sync/profile` |
| `sync.approvals.pull` | `{ plugin, subject, after, limit? }` | `{ page: ApprovalSyncPage }` | `GET /people/{subject}/sync/approvals` |
| `sync.approvals.push` | `{ plugin, subject, push: ApprovalSyncPush }` | `{ result: SyncWriteResult }` | `POST /people/{subject}/sync/approvals` |

**The sync calls** carry the entries one harness holds after a cursor and write the ones another lacks: the install's harness is the phone's side of the exchange, the server's the other, and `subject` is each side's own person for it (the install's fixed person here, the signed-in person's tks-auth subject on the server). `after` is a row id of the install's database and a caller keeps, per server, the last `next` it has written to the server.

**A reader is the person following.** While a turn has a reader open it counts as followed, as it counts an open
stream; a turn runs to its end whether or not it has one. `turns.next` answers every frame after
the last one read, waiting up to `waitMs` when there is none yet; each frame is its event name (its `type`), its
position and its JSON, exactly as the stream would send it. `finished` says the turn has ended and nothing more
will come. A gap in the log (frames dropped past its bound) comes first as a `log.gap` frame.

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
    void  (*free)(char*);                                   // frees what open returned
} EngineFunctions;
```

`send` returns once the host has given every chunk of the answer to `tks_harness_engine_chunk` under the send's
id: text as it is written, the reasoning as it is written when the host opened the conversation thinking
(`thinking`, apart from `text`; the turn streams it as `thinking.delta`), the tool calls made, and last a chunk
that is `done` with the prompt and response token counts, or that names a `failure` (`unreadable_tool_call`,
`engine_failed`). The harness calls the engine
on its own threads, one request at a time.
