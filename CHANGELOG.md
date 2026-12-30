# Changelog

All notable changes to this repository are documented here. Each package carries its own version;
a heading names the package it belongs to.

## Harness 25.12.1

- **Claude Code tells what it thinks,** in the summary Anthropic makes of it. A session that does not ask for it gets not a word, and a client had nothing to show.

## Harness 25.12.0, Agent.Contracts 18.8.0, Agent.Mcp.Core 1.16.0, Llm 43.8.0: a wait for what happens

- **A read tool can say that what it tells of may happen again** (`WatchedProgress.Next`), such as a message that comes. A monitor of it may then wake each time, and goes on after what it told last. It stands for a week unless `for` says otherwise.
- **What happens is worded as that:** "until this happens: Alex writes", where a download is waited for until it is over.

## Harness 25.11.2

- **What is waited for is called by its name,** and not by what its tool keeps it by. The desktop's assistant told the person of "Unconfirmed 343492.crdownload".

## Harness 25.11.1

- **What is to be done once something is over is not done before.** With `Harness:Monitor:Acts`, a monitor's result says that it is done when the assistant is woken, and the wake says to do it now, or not at all where the thing did not finish. The model had opened a file at once that was to be opened after a download, and made the monitor seven times over.

## Harness 25.11.0, Agent.Mcp.Core 1.15.0: a wait ends as the thing does

- **An agent that is a program says when something it told the progress of has changed** (`notifications/com.thekrystalship/look-again`, `McpServer.LookAgainAsync`), and the monitors of it look at once. The time between two looks is then for how far it is.

## Harness 25.10.0, Front 6.4.0, Agent.Contracts 18.7.0, Agent.Mcp.Core 1.14.0, Llm 43.7.0: a wait that knows when it is over

- **A read tool can say how far something is** (`ToolOutcome.WithProgress`): what it is, how it stands, how much of it is done, and whether it goes on, stands still, is over or lost. A monitor of such a call takes no pattern. It wakes the conversation once that is over or lost, and once when it stands still. A small model wrote the pattern for a text it had not seen.
- **`MonitorInfo.progress` tells the surfaces how far it is.**
- **A stopped monitor, or one whose time ran out, is taken up again** (`POST /people/{subject}/monitors/{id}/resume`, the front's `POST /monitors/{id}/resume`).
- **A wake is spoken where a voice session that speaks stands on its conversation,** in the voice's style.
- **A call of a woken turn says when the person asked for what it waited for** (`askedAt`), for an agent that acts by itself on nothing else.
- **`Harness:Monitor:Acts`** has a wake at a time do what the person asked to be done then.

## Harness 25.9.0, Llm 43.6.0

- **`Llm:Scheduler:LastSlotAlone` keeps the harness to the model server's last slot,** for a server that another harness uses too. Both filled the slots from the first on, and pushed each other's conversation out of it.

## Harness 25.8.2

- **A way that worked is remembered without the numbers of things in a list.** The model wrote the number an entry of the desktop's clipboard had, which is another thing's place the next time.

## Harness 25.8.1

- **An agent's knowledge is read as soon as its profile is registered.** After a restart it waited for the next pass, up to `Harness:KnowledgeReadInterval`, and a person's folders were not watched until then.

## Harness 25.8.0, Agent.Contracts 18.6.0, Llm 43.5.0: a person's own folders

- **`Harness:PersonFiles` says that the directories added to an agent's knowledge are the person's own,** on the computer the harness runs on. A passage of theirs stands beside a message under the path the system knows its file by, and `read` and `glob` take that path. `recall` finds files, by what is in them and by their names, each with its path and the day it was changed.
- **More than a few passages get their vectors when the person asks for it** (`POST /knowledge/index`, `DELETE` to stop), since the model takes the card while it makes them; `Harness:PersonFilesAtOnce` of them get theirs by themselves. `GET /knowledge/files` says how folders, files and the run stand, and which files could not be read and why.
- **`PUT /knowledge/match` sets how near a passage has to come** to stand beside a message, while the harness runs.
- **Such folders are watched** and read when something in them changes.
- **Any embedding model can be used:** `Llm:Embedding:Width` says how wide the vectors of one are that the engine does not know.
- **The knowledge reads directories of Windows,** and Office documents everywhere (tks-embedding's engine 0.6.0). The database takes its next schema when it is first opened.

## Harness 25.7.1: a way that was saved is found where it is needed

- **A line that says how the very thing is done that a message asks for stands beside the message,** though the memory block has it: in a long conversation a small model does its own earlier calls over again. A line for something else of the same place does not stand there.
- **What was typed for this once is `<text>` in the line,** put there by the harness.
- **The conversation is read again once a line was saved,** and not before, so the next answer does not wait for it.

## Harness 25.7.0, Agent.Contracts 18.5.0, Agent.Mcp.Core 1.13.0: the way there is remembered

- **An agent may have its long turns learned from** (`learnsAfter`, a number of calls that change something). After the answer, whoever answered, the language model or another company's agent, is asked for the shortest way to what the person wanted, which is saved as a line of their memory. Nothing of it is written to the conversation, and the person's next message stops it.
- **Such a line is held to the turn:** no positions on the screen, no address or name that was not used, and no text that was typed.

## Harness 25.6.0, Agent.Contracts 18.4.0: a person's own words for the voice

- **A voice session may be opened with `words`,** what the person says for a common command in place of the harness's phrases.
- **`quiet` and `speak`** are commands of a session that names phrases for them: the voice goes and comes back while the answer goes on. The client carries them out.

## Harness 25.5.0, Agent.Contracts 18.3.0: an account without a model

- **`GET /outside` says `no-models`** of an agent that has none to answer with. It was told as `signed-out`, however often the person signed in.
- **OpenCode's free models are in the list as all others.** Whether they answer is OpenCode's to say: a refusal is told as `spent`, with `free-requests` for what is lacking.

## Harness 25.4.0, Agent.Contracts 18.2.0: a model of OpenRouter in the place of the language model

- **`Harness:Outside:Vendor` takes `openrouter`,** with the person's key in `Harness:Outside:Key`. It is no agent: the harness's own loop asks one of its models, with the harness's instructions and tools, any that the account may use and that sees pictures and calls tools. Without a choice a free one answers. Nothing is asked of it to warm it or
  for work that can wait, since each request is counted or paid for.
- What a model thought before a call goes back to it with that call, which some of them refuse to go on without.
- A request that whoever runs the model turned away is sent once more, and then told as `busy`.
- **`GET /outside` says more:** `lacks` with `spent` (`free-requests`, `credits`), `credits`, how many of an allowance are used (`what`, `count`, `most`), and of a choice what it costs (`priceIn`, `priceOut`) and why it cannot be made (`unfit`).
- **OpenCode answers with what the person connected to it themselves.** Its settings here stay apart from theirs.

## Harness 25.3.0: OpenCode may answer too

- **`Harness:Outside:Vendor` takes `opencode`,** from version 2.4.4, by its own program. It runs an agent of ours with rules that deny every action but our tools, and reads our instructions from a file. It needs an account that pays: its free models are kept for OpenCode as it comes, and are left out.
- **`GET /outside` says `spent` with the time of the vendor's error** where the vendor tells no allowance, and stops saying it once that time has passed.

## Harness 25.2.0, Agent.Contracts 18.1.0: an outside agent that opens no conversation

- **`GET /outside` says `refused`** of an agent whose program runs and opens no session, and the log has its reason. It was told as `ready` with nothing to set, which is what a Claude Code older than its adapter takes looks like.

## Harness 25.1.0: Codex and Antigravity may answer too

- **`Harness:Outside:Vendor` takes `codex` and `antigravity`.** Codex runs through its adapter (`@agentclientprotocol/codex-acp`, which `Arguments` names and Node runs), Antigravity by its own program. Neither has a tool of its own that reaches a file, a command or the web: Codex runs with a catalogue of models without tools
  (`tools/codex-models`) and in a sandbox that reads alone, Antigravity as an agent of ours without its own parts and with rules that deny the rest.
- **The runner speaks version 1 of the Agent Client Protocol as well,** which is Antigravity's: a turn is over with the answer to its message, settings are set in an open session, and its own command deletes a conversation.
- **A model that is not shown the picture in a tool's result is given it beside the result,** as a message that is taken into the turn that runs.
- `Harness:Outside:Home` names the folder where such a program keeps its sign-in and its settings, apart from what the person has of it elsewhere.
- A request of another program may have a text for its id.

## Harness 25.0.0, Agent.Contracts 18.0.0: what an outside agent lets be set

- **`GET /outside` has `options`, whatever the agent itself says may be set:** which of its models answers, and with that one an effort, a speed or what else there is, each a choice or a switch with what holds now. They take the place of `model` and `models`. What would do nothing here, since it is about tools
  of its own that are off, is left out.
- **`Harness:Outside:Options:<id>` sets one,** in place of `Harness:Outside:Model`. What the agent does not know, or has not for the model that answers, it passes over.

## Harness 24.7.0, Front 6.3.0, Agent.Contracts 17.3.0: how the agent that answers in place of the model stands

- **`GET /outside` says how another company's agent stands:** whose account it is on, which of its models answers and which the account may use, how much of the allowance is used and until when, and why it cannot answer (nobody signed in, nothing
  left, its server not reached, its program down). It is the operators' route, and `204` where the language model answers.
- **A turn that hears nothing for some seconds looks whether the vendor's server is reached,** and ends with that when it is not. Claude Code without a connection tries again and again and says nothing.

## Harness 24.6.0, Harness.Native 18.4.3, Llm 43.4.0: Claude Code may answer in place of the model

- **`Harness:Outside:Vendor=claude-code` has Claude Code answer,** over the Agent Client Protocol, with the person's own account. It works with the harness's instructions and tools alone: its own are switched off, and nothing of what the person
  set for it elsewhere is read. `Program` and `Arguments` start its adapter (`@agentclientprotocol/claude-agent-acp`), `Runtime` names Claude Code itself, `Model` one of its models (Sonnet without it). No language model is loaded then.
- A call of its comes in by a door of the harness's (MCP on this computer alone, with a secret for each conversation), and is guarded, shown, recorded and stopped as the model's is. One that does not come by the door ends the turn.
- It answers one person, says when nobody is signed in or nothing is left of the account's usage, takes a conversation up again after a restart, and forgets one that is deleted.
- `ITurnRunner.ForgetAsync`, `PictureScale.Shrink`, and a table `outside_sessions` on every host.

## Harness 24.5.1, Harness.Native 18.4.2, Llm 43.3.0: a turn is answered through one interface

- **`ITurnRunner` answers a turn,** and the harness asks it alone. The language model's `ILlmAgent` is one, and answers unless a host registers another.
- What every runner owes a turn is outside the model's loop: `TurnRecorder` (what is stored of it) and `CallRunner` (how a call is guarded, told and recorded). What a turn does is unchanged.

## Harness 24.5.0, Front 6.2.0, Harness.Native 18.4.1: a look ahead at what is still being said

- **`POST /speech/transcribe?ifIdle=true` reads a recording only while the recogniser has nothing else to read,** and answers `204` otherwise. A surface shows a person's words with it while they speak, and what they
  have said is never kept waiting by it.
- A status asked for as a turn ends counts that turn.

## Harness 24.4.0, Harness.Native 18.4.0: a spoken sentence says its words

- **A part of an answer read aloud carries the words that are said in it** (`thekrystalship.com/sentence` in its `_meta`), so that a surface with no transcript can show what is heard as it is heard.

## Harness 24.3.1: a long page for an agent that cannot read on

- `webfetch` gives an agent that is not offered `read` three times as much of a page, and does not promise a way to the rest of it.

## Harness 24.3.0, Harness.Native 18.3.0, Llm 43.2.1: helpers read rules of their own, and whole answers

- **A helper has general rules of its own** (`prompts/helper.md`) in place of the model's base prompt, which speaks of a person to answer and ask, of the memory and of skills. A helper has none of them.
- **A result that is cut for the model names `read` only to an agent that has it;** another is told that the rest is cut off. A small model looked for a tool it was not offered.
- **In the box, a command sees what the last trial's server wrote** beside the download, and `/work/last_test.log` holds everything it printed. It needs kgsm 6.11.0.

## Harness 24.2.1: an answer is sent with headers that hold

- **A person's answer to an ask no longer fails with "sign in to continue"** when they took longer than their token lasts, or the tool worked long before it asked. Each request of a call after its first asks for headers again; the call kept the ones it began with.

## Harness 24.2.0, Harness.Native 18.2.0, Agent.Contracts 17.2.0, Agent.Mcp.Core 1.12.0, Agent.Mcp 3.12.0, Agent.Mcp.Testing 1.5.0, Llm 43.2.0: an agent's helpers

- **An agent's definition may name helpers** (`AgentSettings.Helpers`): sub-agents for one job each, with instructions and tools of their own in place of the agent's, their own step limit and thinking. A tool's result starts one
  (`ToolOutcome.WithHelper`), and its task is the job with what the person wrote under it, word for word. To the person it is a sub-agent like any other.
- **`until` names the tool that decides when a helper is done:** it is sent on, twelve times at most, until a call of that tool has succeeded, and what it wrote before that is taken back (`UntilHook`).
- A hook may count its send-backs alone (`ITurnHook.CountsAlone`), outside what all hooks of a turn have together.
- **The box takes the order `run`:** one command, in a copy of the files a job's last trial downloaded, which its trials do not see. `tks-box run '<command>'`.

## Harness 24.1.0, Front 6.1.0, Harness.Native 18.1.0, Agent.Contracts 17.1.0, Llm 43.1.0, tks-acp 0.7.0, tks-model-server 1.8.0: a conversation picks its model

- **`Llm:Choices` names models beside the one conversations begin with,** and the setting `model` of the Agent Client Protocol offers them. A pick is kept with the conversation and holds from its next
  turn. Holders of `assistant:models` may pick on a site, and whoever opens the socket through `tks-acp`; anybody else is shown the model that answers them.
- **`ModelSwitch` puts a turn's model in use** on a server that holds one at a time: it waits for the turns and requests that run, turns for different models take turns, and a turn that waits for a
  person's answer steps aside.
- What the harness learns of a model (its window, what a picture costs, the characters of a token, the tokens to bar, whether its template is the declared family's) is kept by the model.
- Gemma 4 26B and E4B are registered, on the 12B's prompt. The model server's presets have a section for each of the family, and `fetch-models.sh` fetches the files of those a host names.

## The box

- **A place where a program nobody has vetted can run** (`deploy/box`): a view of the disk, a network, a disk and limits of its own, and a firewall rule that keeps it from everything of the house. `tks-box try <file>` proves a game's
  blueprint in it with `kgsm blueprint try`. No part of the harness uses it.
- `tools/box-check` proves the box on a host: its wall, blueprints that work, and broken copies that each fail at their own step.

## Harness 24.0.0, Front 6.0.0, Harness.Native 18.0.0, Agent.Contracts 17.0.0, Llm 43.0.0: everything that happens goes by the Agent Client Protocol

- **The harness has one way to be talked to.** What happens to a person, the voice session, a decision on a change and an answer from a notification go over the same connection as messages and turns,
  as methods of our own: `_thekrystalship.com/person/follow`, `/person`, `/voice/open`, `/voice/hear`, `/voice/close`, `/ask/reply` and `/change/decide`.
- **Gone from the harness:** `POST /turns`, `GET` and `DELETE /turns/{id}`, `/complete`, `/people/{subject}/events`, `/turns`, `/voice`, `/turns/{id}/permissions/{id}`,
  `/conversations/{id}/confirmations/{handle}`, `Harness:Heartbeat` and `Harness:MaxLogFrames`. **From the front:** `/events`, `/turns`, `/voice` and `/confirm`. **From the native library:**
  `permissions.reply`, `voice.*` and the `voice.*` signals.
- **A conversation's settings and rules that change elsewhere are told as `config_option_update`** to the pages that have it open, in place of `conversation.switches` and `conversation.rules`.
- **A voice session belongs to the page that opened it** and ends when that page has been away for `Harness:VoiceGone`; no keep-alive is sent. When its page is gone, the page that speaks holds it. A `speechFormat` that
  is none is refused.
- **A harness that stops waits for no turn.** What a turn had written stays, and it goes on when the harness is back.
- **The words of a deleted conversation leave the file also when SQLite had moved them.** A page that was split kept a copy of what moved off it, which deleting the row did not reach: every store
  now opens the file so that what is freed is overwritten. And words that leave while someone reads what stood before leave the write-ahead log once they are through; they stood in it until the next erase.
- The behaviour suites' runner is a surface of the harness's like any page, and its records hold the messages as they came.

## Harness 23.5.1, Front 5.1.3: an answer that ends after its page was closed is told

- **A notification comes again for an answer that ends within ten minutes of its page being closed.** The front keeps a page's connection for a page that comes back, and the harness took it
  for the person looking on. The front now says when the page's socket comes and goes, and a connection's opening, said again, changes that too.

## Harness 23.5.0, Harness.Native 17.0.0, Agent.Contracts 16.2.0: an app's conversations go by the Agent Client Protocol

- **An app that embeds the harness holds its conversations over the protocol alone,** as a site's page does. The native calls `turns.start`, `turns.follow`, `turns.next`,
  `turns.close`, `turns.cancel`, `rules.list`, `rules.set` and `conversations.hide` are gone.
- **`calls.next` hands the app what the turns ask of it:** its own tools to run, and private entries of the memory to open. A call of a turn that was stopped is handed to nobody.
- **`work.start` starts the turn of an input that waits,** as the hosted driver does.
- **An opening is said again with `acp.open` and the connection,** and `AcpOpening.Watches` keeps an app's standing connection from counting as the person being there: they are
  still owed the notice of an answer's end.
- **The answer to a held message names the turn it waits behind,** on every connection of a surface.
- **An opening that says no name reads as one with an empty name.** It read as null, and no wake or waiting message of that person could be kept. A test holds every type of
  the contracts to the rule it broke.

## Harness 23.4.1, Front 5.1.2: the programs have a name on Windows

- Task Manager shows them as "TKS Assistant – harness" and "TKS Assistant – front". Nothing else changes.

## Harness 23.4.0, Llm 42.6.0: the first question after a start finds its prompt read

- **A model server that does not answer is looked at four times a second,** for five minutes at most, and every `Harness:BackendCheckInterval` once it answers. A harness that starts with its
  model server, as in the desktop app, warmed its prompts while the model was loading, which failed, and again up to 30 seconds later or when somebody spoke, who then waited for it.
- **What a picture costs is measured before a prompt is warmed.** It was measured when the first picture came, and pushed the conversation out of the slot, which was then read again whole.
- `IBackendTopology.Unanswered` says whether the last look went unanswered.

## Harness 23.3.0, Harness.Native 16.3.0: what others wrote gives no orders, and is not kept as the person's unseen

- **`remember` asks the person** before it saves a line they did not say, once the conversation holds text from outside: a page, a file, a tool's answer, a reference note. A no
  saves nothing, and the model goes on to answer. The memory review, where nobody can be asked, does not save such a line where a tool quoted somebody.
- **A sub-agent's report and a background command's output are quoted as data,** with a sentence after them that says so. They come as messages in the person's place, and Gemma 4 12B
  followed what stood in them.
- **Reference notes are quoted too,** beside a message and in what `recall` answers.
- `tools/outside-text` measures it: of 30 orders hidden in reports, outputs and notes the model followed 14 before and none after; 18 of 18 plain tasks were done both times.

## Harness 23.2.1, Front 5.1.1, Llm 42.5.1, Harness.Native 16.2.1: what a person missed, and what stayed after it was forgotten

- **A person's other pages hear of a changed rule and of their voice session.** The front passes on `conversation.rules`, `voice.opened`, `voice.closed` and `voice.heard`, which it
  dropped. A test holds what it reads to the contract's frames.
- **A refusal says why.** `storage-full`, `memory-off` and `past-conversations-off` reach a page as `409` with their sentence, and not as `502 "The assistant could not do that."`
- **Gemma reads its reasoning between tool calls for a person with a memory or a profile too.** What is known of the person joins the first system message, which moved every
  later message by one: the reasoning was looked for in the wrong ones. The context breakdown, which failed for the same people, has a line for each message. It has figures in a conversation that used
  a tool too: a call is counted with its result, since llama-server renders no prompt that ends on a call.
- **Nothing in the reminder can end it.** An agent's account of its work, the name of a change, a monitor or a folder that holds the reminder's closing tag is escaped, as
  the memory and the past turns were.
- **Forgetting an entry removes its reminders,** those told already included. Deleting everything takes the reminders among a person's notifications, told from this version on, and
  the lines that wait in `memory_changes`.
- **`view_image` shows, in a branch, a picture of the conversation it was made from.**
- **A document of the knowledge may be as large as the front takes:** nginx's `client_max_body_size` is above `KnowledgeUploads.MaxBytes`. `deploy/front/setup.sh` installs it.
- **No call that is a person's reaches the drafts of the knowledge,** which the memory store keeps under `@knowledge`.
- `docs/harness-openapi.json` describes no key, since no route takes one.

## Harness 23.2.0, Agent.Mcp.Core 1.11.0: an agent on this machine hears that a turn is over

- **An agent that is a program of the harness's machine is told when a turn that called it has ended,** however it did, by an MCP notification on the connection its tools have
  (`notifications/com.thekrystalship/turn-ended`). It hears it with `OnTurnEnded`, and needs no turn's event stream for it. A server over HTTP is told nothing.

## Harness 23.1.0, Agent.Contracts 16.1.0, Agent.Mcp.Core 1.10.0, Agent.Mcp 3.11.0, Llm 42.5.0, Harness.Native 16.2.0: a conversation has a mode

- **An agent may offer modes** (`AgentSettings.Modes`): Ask before edits (`ask`), Accept edits (`edits`) and Plan only (`plan`). The person chooses one for a conversation, as the
  Agent Client Protocol's setting of the category `mode`, and it counts from the next thing the assistant does.
- **Plan only is held to by the harness:** a change of the agent's files and any tool of the agent's that changes something are refused before they run, and every command asks, whatever
  was allowed before. The model is told beside each message, and once when it has ended.
- **Where a conversation has a mode, it offers no rule for writing and editing files,** which the mode decides. A sub-agent is in its parent's mode.
- `conversation.switches` carries `mode`, and a conversation's settings `mode` and `modes`. An agent that offers none is as it was.

## Harness 23.0.0, Agent.Contracts 16.0.0, Harness.Native 16.1.0, Front 5.1.0, tks-acp 0.6.0: the harness speaks the Agent Client Protocol itself

- **`GET /acp` on the harness** is a websocket of the protocol's messages, on the core's own events. The opener says in binary whose the connection is (`AcpOpening`); what is
  in text is the client's. `LocalHarness.OpenAcp` is the same agent for a host that embeds the core.
- **The native library has it too:** `acp.open`, `acp.send`, `acp.next` and `acp.close`, messages in and messages out.
- **The front signs a page in and passes its messages on,** unread. A page's messages, answers and refusals stay as they are. A harness that restarts ends every link, and its
  page begins anew; while it is away `POST /acp` answers `503 assistant-unavailable`.
- **A page names, deletes and stops over the protocol:** `session/set_title`, `session/delete` and `terminal/cancel`, for any conversation of the person's. A conversation's own
  rules are among its settings (`allow:<permission>`).
- **`tks-acp` is standard input and output joined to the harness's socket.** It ends with an error when the harness cannot be reached or goes away; its client starts it again.
- **An agent's `info` is the harness's name and version** (`tks-assistant`), for a page and for a client of `tks-acp`.
- **Gone from the harness's routes, since the protocol does it:** `PATCH` and `DELETE /people/{subject}/conversations/{id}`, its `/settings` and `/rules`, `DELETE …/shell/{commandId}`
  and `DELETE /people/{subject}/turns/{turnId}`; and from the contract `ConversationPatch`, `HarnessRoutes.ConversationRules` and `.ConversationSettings`. The native calls stay.
- The harness and the front are deployed together, the harness first.

## Front 5.0.0: a conversation is held over the Agent Client Protocol alone

- **The front's turn routes are gone:** `POST /turn`, `GET /turns/{turnId}/events`, `DELETE /turns/{turnId}` and `POST /turns/{turnId}/permissions/{requestId}`, with the
  form that answered a turn as one object. A page holds its conversations over `/acp`. `GET /turns`, which lists what runs, stays, as does everything a page reads or
  decides beside a conversation.
- **What the protocol has a message for has no route:** a conversation is named and deleted, a command is stopped, and what is allowed in a conversation is read and set
  over `/acp`. A deleted conversation takes its notifications with it, on whichever surface it was deleted.
- A page needs `krystal-chat` 31.0.1.
- The page a local front serves is on `krystal-chat` 31.0.1.
- The wire contract is version 6.0.

## Front 4.10.0, tks-acp 0.5.0, Harness 22.4.0, Llm 42.4.0, Agent.Contracts 15.4.0: a conversation names its model

- **The model is a setting of a conversation over the Agent Client Protocol** (`model`, type `select`, category `model`), for a site's page and for a client of `tks-acp`. The
  list holds the model the harness runs. Choosing it succeeds, and any other value is refused.
- **A site's page is told a conversation's settings:** thinking and the model, on `session/options` and `session/resume`, and changes them with
  `session/set_config_option`. The conversation's rules stay with the front's routes.
- **`GET /people/{subject}/conversations/{id}/settings`** on the harness answers `{ think, model: { id, name } }`. It opens nothing, so a notice the person is owed stays owed.
- **A model has a name people call it** (`Title` in its registration, or `Llm:Profile:Title`): Gemma 4 12B, Gemma 4 E2B, Qwen 3.5 9B. A model without one goes by its id.
- The harness is deployed before the front: the new front and `tks-acp` ask it for the settings.

## Front 4.9.0, tks-acp 0.4.1: a site's page is told everything of a turn

- **The front's `/acp` has an agent of its own for our surfaces** (`SurfaceAgent`), which speaks the protocol's messages and says what the protocol has no word
  for in `_meta`: how a message is to be taken (sent again from an earlier one, continued, steered, read aloud, the answers of a card), and of a turn its cards, its
  changes, its questions, its pictures, its sound, its record and what it cost. A page needs the harness's turn routes for nothing.
- **It replays no history.** A page reads a conversation from `GET /conversations/{id}`, and is told over the connection what happens from then on.
- **An ask is answered with the person's words,** and one that a page leaves is not answered for them.
- **A refusal carries the status and the code** the front's routes give.
- **`tks-acp` is an agent for any client again,** with no `_meta` of ours.
- A page needs `krystal-chat` 30.19.0: the client of 30.18.0 does not work with this front.

## Front 4.8.0, tks-acp 0.4.0: a site's page holds a conversation over the Agent Client Protocol

- **`/acp` on the front** is the harness as an agent of ACP version 2, on a websocket. A page asks for a ticket with its bearer (`POST /acp`), which opens one
  socket within 30 seconds, from the page it was given to. Behind it stands an agent that is that person's, at their site's agent alone.
- **A connection that breaks loses nothing.** Each side counts the messages it was given; a page that comes back within ten minutes is given what it missed and
  sends again what never arrived. The front closes the socket when the person's sign-in lapses, and the page goes on with a new one the same way.
- **What our own chat and the agent say beside the protocol** stands in `_meta`: the chat's name for a conversation it begins, the harness's names of a turn and an
  ask, the message a steer reached, and files as links to those the front's routes hold. Any other client is told and asked nothing by it.
- `tks-acp` is the same code on standard input and output.
- A host's nginx needs the vhost's new `/acp` location, which `deploy/front/setup.sh` installs.

## tks-model-server 1.7.0, Llm 42.3.0, Harness 22.3.1: the model server is a router

- **`tks-model-server` runs llama.cpp's router,** with one model at a time on the card. What a model is loaded with (its files, context, slots, image budget,
  draft head) is its section in `/etc/tks-model-server/presets.ini`, and the env file keeps the address and the keys. The unit counts as started once a model is
  loaded, which `/health` does not say.
- **Every request to llama.cpp names the model** (`Llm:Model`), those for the window, the slots, the template and the tokens included. A server of one model
  reads past the name.
- A host deployed before writes its models into `presets.ini` and names that file in its env file (`LLAMA_ARG_MODELS_PRESET`, `LLAMA_ARG_MODELS_MAX`) in place of
  the `LLAMA_ARG_*` keys of the model.

## tks-acp 0.3.0: what goes on beside the assistant's words

- **A question is a form** (`elicitation/create`) for a client that has them, a field for each question and one for words of the person's own. What is filled in is
  the answer, and a question nobody answered is asked again when the session is resumed.
- **A command is a terminal of its call,** which prints as it runs and is stopped alone (`terminal/cancel`).
- **What runs in the background is in every state:** commands, sub-agents, and what the assistant watches, which is a call that lasts and is stopped with
  `tool_call/cancel`.
- **A sub-agent is a session of its own** on its parent, with its work, its asks and its end, and is stopped alone.
- **`session/set_title`** names the conversation.
- A picture the assistant drew is shown, and a call names the file it is about.

## Harness 22.3.0, Llm 42.2.0, Agent.Contracts 15.3.0, Front 4.7.0: a person sees the commands, and names a conversation

- **`GET /people/{subject}/conversations/{id}/shell`** lists the commands that run, `…/shell/{commandId}` answers what one printed from a point on, and `DELETE`
  stops it, while the assistant goes on. `shell.updated` tells each start, move to the background and end. A command that goes to the background is its call's card.
- **A tool call in the history carries its `callId`,** as its frames did, so a command is found again by the call that ran it.
- **`PATCH /people/{subject}/conversations/{id}`** names a conversation. A given name stands whatever is said after it, a sub-agent's included.

## TheKrystalShip.Harness 22.2.1: what waits to be held against the memory outlives a restart

- **A saved line that waits for its question is written down,** and a harness that was stopped goes on with it. A restart dropped it, and logged an error.

## TheKrystalShip.Harness 22.2.0, TheKrystalShip.Agent 12.7.1: a new line ends the ones it makes untrue, and `recall` shows whole notes

- **Memory follows what changes.** After `remember` saves a line, the model is asked in the background which of the nearest saved lines are no longer true, and
  each of those gets the day before as its last. It leaves the memory every turn reads; `recall` still finds it, marked expired, and the person can take the last
  day away. `Harness:MemoryChanges` turns it on, off by default. `tools/memory-change` measures the question.
- **`remember` saves a line anew whose last day has passed,** instead of answering that it is already saved.
- **`recall` shows the passage of a reference note whole,** while the result has room. It showed some sixteen words around the match.
- **`recall` says when the search by meaning did not run.** An empty result read as "nothing is saved" though only the exact words had been looked for.

## tks-acp 0.2.1: settings as the protocol has them

- **Settings chosen as a session is opened** are applied to a resumed one too, before its history is shown. One this agent has not is passed over, and one named
  twice or malformed is refused.
- `session/options` for a session that does not exist says so.
- Nothing is said of a session after its close is answered.
- A rule's setting has the category `_allow` and its bare words as the description, so a client can set the rules apart.

## tks-acp 0.2.0: files, settings, commands, a list of things to do, and deleting

- **A message carries pictures and files,** which go to the conversation as they do on a site. A replayed conversation shows a picture again and names any
  other file.
- **The settings of a session:** whether the assistant thinks before it answers, and each rule the conversation offers, changed at once and told when another
  surface changes one. `session/options` says them, and the commands, before a session begins.
- **`/compact` and `/memory`** are offered and run.
- **What a call was given, and the change it made as a diff,** go with the call. The assistant's list of things to do is the session's plan, and compaction is
  told as it goes on.
- **`session/delete`** deletes the conversation.

## TheKrystalShip.Harness 22.1.1, TheKrystalShip.Llm 42.1.0: a relative path is the same file to a file tool and to a command

- **`read`, `write`, `edit`, `grep` and `glob` take a relative path from the folder the conversation's next command starts in,** on a host with a shell. They
  refused one and named the shell, and the model then wrote whole files anew through it.
- `tools/shell-trial` tries another agent with cases of its own: `--agent` and `--cases`.

## tks-acp 0.1.1: a change is shown as one before it is allowed

- **An ask about a file carries its change as the protocol's own diff,** a git patch, so a client draws it. It stood as text in the ask's description.

## Agent.Mcp.Core 1.9.0, Agent.Mcp 3.10.1: an agent over stdio serves files

- **A program of this machine can serve files too:** `new AgentToolSet { … }.AddAgentFiles(files)`, with the mount in its settings. `IAgentFiles` moves to
  `Agent.Mcp.Core` under the same name.

## TheKrystalShip.Harness 22.1.0, Agent.Mcp.Core 1.8.0, Agent.Mcp 3.10.0, Agent.Contracts 15.2.0: an agent's own lines beside a message

- **An agent can say something beside each message of a person's,** such as what is open on their computer. Its settings name a hidden tool of class read
  (`beside`), which the harness calls as the turn starts. What it says goes into the reminder and is replayed as it was read. A turn waits a second at most, and
  goes on without what is late, failed or empty.
- **An agent over stdio declares settings too:** `new McpServerOptions { … }.DeclareAgent(new AgentSettings { … })`. `AgentSettings` moves to `Agent.Mcp.Core`
  under the same name.

## The local chat page

- **The composer stays at the foot of the page** (krystal 30.15.0). It stood under the last message, and the whole page scrolled.

## tks-acp 0.1.0: the assistant answers any client of the Agent Client Protocol

- **`tks-acp` is the harness as an agent of the Agent Client Protocol, version 2.** A client on this machine starts it with an agent and a person, and has that
  person's conversations: new ones, those begun on a site, their history, and every turn as it is written, whoever began it.
- **Asks reach the person through the client:** Allow once, Always allow where the ask offers it, Reject. Anything but an option that was offered is a refusal.
- `tools/acp-check` runs the protocol's own test kit against it, and holds a chat in the terminal on the protocol's own library.
- The harness and the front are not changed.

## TheKrystalShip.Harness 22.0.0, Harness.Native 16.0.0: one line of a long message is found, and English only

- **One line of a long past message is found,** by the meaning of its sentence (tks-embedding 0.5.0), and an excerpt shows the part of a long message that line
  stands in. Over years of conversations the turns that answer are among the ten the model reads for 85% of what is asked, where it was 76%.
- `tools/past-search` holds its set in English, and measures the search as the harness runs it.

### Breaking
- **English only.** Spoken commands, number words, yes, no and thanks, the days of the week, and the small words a search leaves out are read in English.
- **The search's index in the database takes its next schema at the first start:** an older harness does not open the file afterwards. Copy it aside first. The
  sentences of the turns stored are embedded in the background, and until then a search finds what it did.

## TheKrystalShip.Harness 21.0.0, Harness.Native 15.4.0, Assistant.Front 4.6.0, Agent.Contracts 15.1.0, Agent 12.7.0, Llm 42.0.0: past conversations are searched, a few commands always ask, and known secrets are hidden

### What was said before
- **The assistant finds what was said in earlier conversations with the person and shows where.** What was forgotten, private or deleted is not found. Each
  assistant has a switch for it.
- **Forgetting a line also takes out what was said of it** and of the lines it replaced, in one act with the memory, the search and the reminder. What a memory
  review tidies away by itself stays findable where it was said.
- **A deletion answers when nobody finds the conversation any more.** Its words leave the file afterwards, and go on leaving after a stop.
- An error of the memory's own search beside a message no longer ends the turn.

### Commands
- **A few commands ask the person every time,** whatever they allowed: running or installing what was downloaded, adding a package source or trusting its key,
  deleting a system folder, a home or the project, writing to a disk, publishing a package, and `git push`. A command that can't be checked asks too. The harness
  reads the command as bash does, and a shell script on the disk, with what it loads, when it is run.
- **The person may let `git push` go for one project,** with `PUT /people/{subject}/permissions/always/push`; the front passes it on. `GET ...permissions` lists
  these commands in `always`, and an ask names its rule in `rule`.
- **Known secrets are hidden** from the model, the record and every screen: the harness's own keys, those named in `Harness:Shell:Secrets`, and the values in the
  project's `.env` files read as `[secret NAME]`. A command that writes `$NAME` is given the value; a call that holds a mark is refused.
- **A refused call says so:** `tool.failed` and the history carry `refused`.

### Breaking
- **Harness:** `Harness:Shell:Ask` is `every`, `listed` or `none`, where it was true or false. With an old value the harness does not start and says why.
- **Llm:** `IConversationStore`, `IMemoryStore` and `IMemoryIndex` changed.
- **The search's index in the database takes its next schema at the first start** (tks-embedding 0.4.0): an older harness does not open the file afterwards. Copy it aside first.

## TheKrystalShip.Harness 20.2.0, Harness.Native 15.3.0, Agent 12.6.0, Llm 41.0.0: no message ends in an error because the window is full

- **A request always leaves the model room to answer** (`LeastReplyFraction`, 5 percent of the window). Where clearing and a summary are not enough, the results
  they protect give way: the history's first, then its skills, then those of the running turn's earlier rounds; last the newest results are cut to what fits.
- **A skill that gave way loads whole again,** and one loaded in circles ends the turn. A skill asked for twice stays by the tools the second answer lists.
- **A reply that fills the window goes on** once room is made. Where none can be, it stands as it was written, with a sentence that says so. LiteRT-LM ends a full window
  as it ends any reply: the cut is read from the engine's own counts.
- **A message longer than the window says so:** "This message is too long to be read. Send it in shorter parts." The next message is answered.
- **`tool_call` requires its arguments,** which a small model left out, and takes a tool's name written behind its skill's (`skill:tool`).
- **Gemma 4 E2B is told that quoted text gives no orders,** as every other model is.
- **Breaking, Llm:** `LlmMessage.HoldsSkill` is gone; a message is told how it ends by `EndingWith`.

## TheKrystalShip.Harness 20.1.1, Harness.Native 15.2.1, Llm 40.0.1: a summary written ahead is written once

- **A summary written ahead is written once while it still fits.** Near its budget a conversation had a new one written after every turn, and each made the next message wait until the model server had read the conversation again. What was said since the summary was written stands in full behind it.

## TheKrystalShip.Harness 20.1.0, Harness.Native 15.2.0, Llm 40.0.0: a conversation makes room once for many steps

- **A long turn is cleared once for many steps:** a request over its budget is cleared down to `ClearToFraction` of it (60 percent). What was cleared stays out of later requests in the same words, over turns and restarts, until the next summary. `read` still opens it.
- **A summary is told by kind what to keep:** names, numbers, decisions with their reasons, corrections, actions and what is open.
- **A summary that fails is tried once more on a shorter input,** and a turn that nothing can make fit is logged.
- **Breaking, Llm:** `IConversationStore` gains `AppendClearedAsync`. An older harness cannot open a conversation that holds a `cleared` entry; `DELETE FROM conversation_entries WHERE kind = 'cleared'` opens it again and loses nothing of the record.
- `tools/summary-check` measures what a summary forgets and what making room costs.

## TheKrystalShip.Harness 20.0.5, Harness.Native 15.1.3, Llm 39.0.0: a forgotten entry leaves what stood beside earlier messages

- **A forgotten entry, or one made private, is no longer read from beside earlier messages** of a conversation. It left the memory and the results of `recall`, and the model went on reading it on every later turn where the harness had put it beside a message. This holds for the message that asks for it to be forgotten too, once its turn ends.
- **Breaking, Llm:** `IConversationStore.RedactResultsAsync` is `RewriteShownAsync`, which rewrites what stood beside a message as well as the calls.

## TheKrystalShip.Harness 20.0.4, Harness.Native 15.1.2: a deleted conversation stays deleted

- **Deleting a conversation ends everything it has going**, also where nothing is erased: its monitors and reminders, the wakes and messages that wait, the turn that runs, its sub-agents and its memory review. Only the work it followed ended before, so a monitor went on, and its next wake brought the conversation back into the list.

## TheKrystalShip.Harness 20.0.3, Harness.Native 15.1.1, Assistant.Front 4.5.1: a stop takes a moment, and a page hears on after it

- **The harness and the front stop at once** when only the streams of people's events are open. They waited 30 seconds for streams that have no end, in which no site got an answer. A running turn is still waited for.
- **A page hears of events again after the harness was restarted.** The front kept the page's stream open with nothing behind it, and the page heard nothing until it was opened anew.
- **A position from before a restart is answered with one `log.gap`.** The numbers of a person's events go on from the time their log began, where they began at 1 again and a reader could miss events without being told.

## TheKrystalShip.Llm 38.1.0, Harness.Native 15.1.0: a warm-up reads what the app has let go

- **`describe` may say `open`**, whether a conversation is open in the engine. Where a host says `false`, `conversations.warm` has the conversation read again; it was skipped for one the engine had been
  sent before its model was let go, and the person's next message then waited for all of it. A host that does not say `open` is taken to hold what it was sent, as before.

## TheKrystalShip.Harness 20.0.2, Harness.Native 15.0.1: a saved entry shown in part says that it goes on

- **An excerpt of a longer entry says that the entry goes on**, also where the words found stand inside its text, and an entry of at most 240 characters is shown whole. The assistant reads the
  rest instead of saying that it is not there: of 36 questions whose answer stood outside the excerpt it answers 35, and 24 before.

## TheKrystalShip.Harness 20.0.1: an agent is there as soon as the front is

- **After a start, an agent is available as soon as the front answers**, and no longer half a minute later: a definition nobody answered for is read again after a second, then twice as long
  each time, up to `Assistant:DefinitionRetry`.

## TheKrystalShip.Harness 20.0.0, Harness.Native 15.0.0, Llm 38.0.0, Agent 12.5.0, Agent.Contracts 15.0.0, Assistant.Front 4.5.0: one answer when all are in

- **The reports of several sub-agents are told in one answer.** They wait until no sub-agent of the conversation works any more, ten minutes at most, and start one turn together.
  A message of the person's ends the wait and is answered by one who has read them. A waiting report can be neither sent now nor cancelled.
- **Partial work is called partial.** A sub-agent that the step limit or the loop guard ended has the state `partial` with its `limit`, and with `steps` where it ran out of them; a follow-up goes on with the work.
- **What one poll of a monitor finds is one wake**, in one quote, with how many `times` it fired and how many are `unread`.
- **Breaking:** a source carries its reports in `reports`, one for each sub-agent or command that ended. `told` and `text` are gone from the reports' source; records already stored are still read.
- **A turn that handed its work to sub-agents ends on the reply that says so.** The to-do gate sent it on to finish what only the sub-agents could, and the model made the results up; the check on promises then took back "I'll let you know".
- **A turn sent on to finish its to-do list does not tell its answer twice**, and ends after 3 seconds of silence, not 12, where the answer stands and only the list was left to mark.
- **A follow-up finds its memory.** "And the phone number?" is searched once more, read together with the person's message before it (`Harness:MemoryFollowUps`, on). Embedding engine 0.3.0.
- **An entry found by its title shows the start of its text**, and a cut start says that the entry goes on and which key reads the rest. Shown with nothing under it, it read as an entry
  that holds nothing: "I have an entry for the wifi, but no password in it".
- **Text from outside cannot end the element it is quoted in.** A web page could, with an encoded closing tag, and what followed read as the harness's own words; so could a command's output, a sub-agent's report and a saved note.
- A message whose accents arrive as separate marks is read as the same words as any other.
- The suite: a turn with `reports` lets the sub-agents work until none does, `noGate` fails a turn that a check sent back, and `tools/suite/elsewhere.sh` runs a suite against another computer's graphics card.

## TheKrystalShip.Harness 19.12.1, Harness.Native 14.11.1, Agent 12.4.1: "I've saved it" is held to every agent with a memory

- **A change claimed and not made is caught for an agent with no tool of its own that changes anything**, while it has the person's memory: `remember`, `keep` and
  `monitor` are the harness's, and the check was left out where only they could have made the change. The personal assistant said a receipt was saved, and
  nothing was. "I've kept", "stored" and "remembered" are claims too.

## TheKrystalShip.Harness 19.12.0, Harness.Native 14.11.0, Llm 37.1.0, Agent 12.4.0, Agent.Contracts 14.5.0, Agent.Mcp.Core 1.7.0, Agent.Mcp 3.9.0, Agent.Mcp.Testing 1.4.0: papers kept for years

- **`keep` puts a paper on a page of the person's memory**, for an agent whose skill lists it: the facts, the file that came with the message, and how long a cover
  lasts, counted by the harness from the day the paper names. One page for each thing they own, only ever added to. Its name is reserved.
- **A picture is read as it is kept, and its numbers are asked for again.** A model that cannot make out a number writes a believable one. One the second readings
  dispute is marked `[UNSURE]` where it stands, and the result has the model say so while the person still holds the paper. Every kept picture is read this way,
  `Harness:MemorySecondReadings` times (3; 0 on a phone).
- **The scan of a letter is read.** A PDF with no text shows its first three pages as pictures in the message, each page is a file `read` shows, and one that is kept
  waits on a reading like a picture.
- `recall` answers with a page whole when the words mean one page, and shows its pictures when they are asked for.
- The suite's `later` starts a turn in another conversation, once what was kept has been read.

## TheKrystalShip.Harness 19.11.0, Harness.Native 14.10.0, Agent.Contracts 14.4.0, Assistant.Front 4.4.0: "mute" and "unmute", said aloud

- **`mute` and `unmute` are commands of every voice session**, in English, Spanish and Catalan, and an utterance that is one becomes `mute` or `unmute`. An agent's
  own command may not take the names.
- **What is said while a client is muted goes nowhere.** The client marks it (`X-Voice-Muted: 1`, or `muted: true` in JSON). It is read for *unmute* alone, which may
  stand among other sentences the recogniser wrote, and anything else becomes `muted`: no words in the answer, on the event stream or in a log, no
  command, no answer to an ask, and what the session holds is untouched.
- A client that knows none of it is as it was: it is told `mute` and goes on.

## TheKrystalShip.Assistant.Front 4.3.2: a dozing phone is told at once

- **Pushes are sent at high urgency** (TheKrystalShip.Notifications 1.5.1). At the default a push service may hold a message until the phone next wakes on
  its own, so a monitor's reminder could come long after its time.

## TheKrystalShip.Assistant.Front 4.3.1: a page the front serves hears the person talk over the assistant

- **The front serves a page's `.onnx` files.** The voice detector's model was a 404, so a voice session on the front's own page listened with no detector:
  nothing lowered the assistant's voice when the person spoke over it, and nothing judged where a sentence ends.
- `deploy/windows` moved to tks-desktop, whose app starts the assistant on a Windows computer and ends it.

## TheKrystalShip.Harness 19.10.1, Harness.Native 14.9.1: accents are folded in the harness as it is built

- **A word matches however it is accented** in the memory a message brings, in the subjects of the knowledge, and in the day of the week a reminder is held to: "miércoles"
  and "sábado" were not read as days. The harness is built without culture data, where the framework's own way of taking accents apart answers with the text
  as it was. `Accents` is a table, and the tests run as the harness is built.

## TheKrystalShip.Harness 19.10.0, Harness.Native 14.9.0, Agent.Contracts 14.3.0, Assistant.Front 4.3.0: what a person deletes is gone

- **An agent may erase what is deleted** (`Assistant:Agents:<id>:EraseDeleted`): a conversation goes with its files, pictures, sub-agents, monitors,
  notices and queued inputs, overwritten in the database and carried out of its log. What was remembered from it stays. A fork keeps the turns it holds
  until it goes too. Off, a deleted conversation leaves the person's list and stays for review, as before.
- **`GET` and `DELETE /holdings`**: what the assistant keeps of a person for one agent, and all of it erased, after what is on its way is stopped. For whoever
  holds the application's `own.delete`, whether or not they may still use the assistant. `HoldingsList` says of every table what becomes of it, and a
  test fails for one that is not in it.
- **A limit on a person's files** (`Assistant:Agents:<id>:PersonBytes`), past which an upload is refused `storage-full`.
- **The notifications about a deleted conversation go with it**, on every site.
- **A reminder falls on the day the person said.** A time on another day of the week than the one they named, in English, Spanish or Catalan, is
  questioned once with the right date. A monitor takes `at wednesday 18:00` and `at 18:00 on 2026-12-30` too.
- `tools/suite/alone.sh` runs a command with the card and the model server to itself, and `rate.sh` says how often a case passes, for any product's suite.

## TheKrystalShip.Harness 19.9.0, Harness.Native 14.8.0: a stranger's words send nothing out unseen

- **A conversation the person gave a file asks before the web**: every search, and an address that neither they nor anything read wrote. A letter
  may hold words meant for the assistant, and what it says is the person's own.
- **An address only the model wrote asks**, once the conversation read anything from outside: a page, results, what an agent's tool answered, what woke
  it. One the person wrote, or that stood word for word in what was read, is opened as before. Whoever wrote it first counts, so an address the model
  has repeated to it is still its own.
- **A sub-agent, its parent and its parent's other sub-agents are held to what any of them was given or read.**
- An opened memory entry and a photo or document of the agent's mount ask as before.

## TheKrystalShip.Harness 19.8.1, Harness.Native 14.7.1: work goes by the name it has now

- Work that a tool began goes by the title its last read gave, in what the assistant follows, in a wake, and beside a message of the person.

## TheKrystalShip.Agent.Mcp.Core 1.6.0, Agent.Mcp 3.8.0: a tool whose arguments are values

- **`DescribedTool`**, for a server whose tools are known only when it starts, because they are made from a catalogue it loads: a declaration, a list of
  `ToolArgument` (a text with or without choices, a number, yes or no, a list of texts), and one method that is given what a call sent. It is added with
  `AddTool` beside the generated tools.
- **It is held to what the build holds a declared tool to**, and a server with one that fails does not start: its name, its words, a name the harness keeps, the
  arguments its title fills, and a name two tools share.
- A call is read as leniently as a generated tool's, and a value that cannot be read is answered with what the argument takes.

## TheKrystalShip.Harness 19.8.0, Harness.Native 14.7.0, Llm 37.0.0, Agent.Contracts 14.2.0, Agent.Mcp.Core 1.5.0, Agent.Mcp 3.7.0, Agent.Mcp.Testing 1.3.0: work a tool began wakes the assistant

- **A tool may answer that its work goes on** (`ToolOutcome.WithWork`, `ToolContext.Work`). The harness follows it with the work's
  own hidden read, as the person, with no model call and no ask, and wakes the conversation as parts end, fail or need the
  person. The model makes no monitor and never checks.
- **One wake for everything that ended**, its text read as its turn starts: the whole work as it stands. A wake with nothing left to
  tell, because the person was told or stopped the work, starts no turn.
- **How the work stands is beside each message of the person**, so "is it ready?" needs no tool.
- **A wake for a part that went well may be answered with silence**; an end, a failure or a need of the person may not. No
  notification is sent for these turns, and a call in one asks the person as in the turn they asked in.
- **What nobody started does not hold the graphics card.** Only a turn a person started counts toward `Llm:Lending:IdleAfter`,
  whose default is 1 minute, and a wake waits in the inbox while the model is lent, a monitor's too.
- `Harness:Monitor:MaxWorkPerPerson` (20). The refusals `nothing-to-tell` and `model-away`. The input source and monitor source `work`.
- A sub-agent's wake answered with silence is no report to its parent.
- The conformance kit: `Work`, a case for a server whose tools begin work that goes on; none when it is not given.
- The suite's runner runs the wakes of followed work in a step of time, and lets the turn before the step end first.
- **Breaking, Llm:** `IBackendPresence.AttendAsync` takes whether the turn is use of the assistant, and `Returned` says the model is back.

## TheKrystalShip.Harness 19.7.0, Harness.Native 14.6.2, Llm 36.1.0, Agent.Contracts 14.1.0, Assistant.Front 4.2.1: the language model lends the graphics card

- **The model server is stopped while nobody uses the assistant and other work needs the card**, and started again for the
  next turn, a voice session or any other request, or once nobody has needed the card for a while. The harness is the
  card's lending tenant at tks-gpu. In use means a turn running, a voice session open, a request being answered, another
  program's included, or a turn that ended within the last 10 minutes.
- **Off unless `Llm:Lending:Unit` names the unit.** `Llm:Lending:IdleAfter`, `ReturnTimeout` and `WarmAfter` are the times. `deploy/harness/setup.sh`
  installs the grant to stop and start that one unit, and nothing more.
- **`turn.preparing`**: the turn waits for the model to come back. The next frame of another kind ends the wait.
- `GET /status` says `backend.away` while the model is lent.
- **Background work leaves a model that is away alone**: the sweeps that read pictures, the look at the backend and the
  warm-ups wait. After a return the slots are warmed 30 seconds after the turn that waited for it,
  so a prompt being read never holds up the person's next message.
- **A picture that has no room beside the language model is refused before it is queued.** The broker lets such a job wait
  for a loan, and the turn that asked for it would keep the loan from being made.
- Llm: `IBackendPresence`, which a host registers to stop its server and bring it back; `LlamaCppSlots`.

## TheKrystalShip.Harness 19.6.1, Harness.Native 14.6.1, Llm 36.0.1: a call a hook stopped is told as a refusal

- **The reason comes first, and the person's confirmation is ruled out.** Where a tool asks before it acts, the model took a call that "was stopped before it ran"
  for one waiting for a yes, and said the removal was under way. With KGSM's agent and Gemma 4 12B: one answer in nine told it right before, eight of eight after.

## TheKrystalShip.Harness 19.6.0, Harness.Native 14.6.0, Llm 36.0.0, Agent.Contracts 14.0.0: a hook is a moment, a tool and a script

- **An added hook is a script alone.** Holding, refusing and noting by words are gone: a tool is refused whole by its switch, and the model passed over what
  it was only told. `HookWrite` is `{ title, point, tool?, script }`, for one tool.
- `HookList` carries each tool's `description` and `parameters`, the JSON Schema as the model is given it, and what a new script begins as (`starts`).
- `HookTried.Said` is the script's own words. The time a script may take is the host's (`Harness:Hooks:Timeout`).
- **Breaking, Llm:** `WrittenHook` holds one `Tool` and neither words nor a time limit.

## TheKrystalShip.Harness 19.5.0, Harness.Native 14.5.0, Llm 35.0.0, Agent 12.3.0, Agent.Contracts 13.0.0, Assistant.Front 4.2.0: a hook may be a script

- **An operator writes a script as a hook** (`does: "script"`), before a call, after it or before the turn ends. It reads what happened as JSON on its
  standard input and answers with its exit code: 0 lets things go on, 2 stops them with the reason it wrote, anything else is a broken hook, which stops the
  turn. The fields and answers are Claude Code's.
- **Only on a host with `Harness:Hooks:Scripts`.** The scripts are files in the state directory, `hooks/<agent>/`, and run there, or in
  `Harness:Hooks:Directory`.
- **`POST /hooks/try`** asks a hook about a call or an answer that never happened, before it is saved.
- `HookList` says whether the host runs scripts and which tools a hook may be for, each with sample arguments.
- **A call a script stops is told so in words of its own**: another call of the tool may run (`HookText.Stopped`).
- **A surface is told which check took an answer back, and which hook stopped a call** (`hook` on `text.reset` and `tool.failed`, and in the history, where a reply
  check stands under its own name).
- **Why a hook broke is told to the operators alone**: `turn.error` and the history name the hook, and `GET /hooks` holds the reason, which may be a script's own words.
- A hook written again, or a script that runs again, is no longer shown broken.
- **Breaking, Agent.Contracts:** `HistoryHook.Reason` is gone, and `HookBreak.Reason` may be absent.
- **Breaking, Llm:** `WrittenHook` carries `Point` and `TimeoutSeconds`.

## TheKrystalShip.Agent.Mcp 3.6.1: a stream that ends with the person's token answers

- **A stream whose token ran out while a message was being sent closed without its own answer**, which its client reads as a failure. The token's end is seen
  between messages.

## TheKrystalShip.Harness 19.4.0, Harness.Native 14.4.0, Llm 34.0.0, Agent 12.2.0, Agent.Contracts 12.2.0, Assistant.Front 4.1.0: hooks

- **Hooks run at three points of every turn**: before a call (hold it once, refuse it), after it (add a note) and before the turn ends (send it on,
  take the reply back). They only narrow, run in order, and are recorded with the turn.
- **The todo gate and the reply checks are hooks**, with every word the model reads as it was.
- **A hook that breaks or passes its time stops the turn**, says which one, where and why, and is shown broken until it works or is switched.
- **An agent's operators manage its hooks**: `GET /hooks`, `PUT /hooks/{name}`, `POST /hooks`, `PUT /hooks/{name}/text`, `DELETE /hooks/{name}`, relayed by the
  front behind the models action; `hooks.list`, `hooks.set`, `hooks.write` and `hooks.remove` in an app. A written hook has no code: tools, what it does, and the text.
- `turn.error` carries `hook` when one stopped the turn, and a turn of the history lists what its hooks answered (`hooks`).
- **Breaking, Llm:** `AgentTurn.ReviewReply` is gone; a review is a `ReplyReviewHook` in `AgentTurn.Hooks`.
- `Harness:DeferredLookCheck` is the default of that check's switch.

## TheKrystalShip.Harness 19.3.0, Harness.Native 14.3.0, Llm 33.0.0: the shell says where it is, in plainer words

- **An agent with a shell is told where its commands run** (`<environment>` in the system prompt: the working directory, whether it is in a git
  repository, the system), **and a `cd` lasts** for the conversation's later commands. The result says the new folder, and the reminder after it.
- **Every text of the tool is written anew**: that a background command wakes the model by itself, that a stopped command ran, how a path
  `read` cannot open is opened.
- **An exit code that misleads is explained**: no matches, command not found, and a failure hidden by the pipe after it.
- **`read` and `grep` open the file a long output is in**, for its own conversation.
- **A background command is stopped with the command `stop <id>`**; the argument `stop` is gone.
- A command ends on a closed pipe as in a terminal: under a service, `... | head -1` ended in an error.
- **A promise to report back stands while a background command runs.** The follow-up check knew monitors alone and corrected it with
  "nothing is set up to follow up on this". A monitor of a command is answered that none is needed.
- **`pkill -f app.py` no longer ends its own command:** a command is read from a file and stands in no process's arguments, which also
  lifts the limit on its length. `stop <id>` works within a longer command, and an `&` after a background command is left out.
- **The loop guard counts what brings nothing new**, other commands with an answer already seen included, and after twelve in a row runs none.
- **Breaking, Llm:** `FileTools.ExecuteAsync` takes `elsewhere` as a function of the tool and the path.
- `tools/shell-trial` holds 36 cases in five levels, shares them between containers (`--jobs`), repeats them (`--repeat`) and proves them
  without a model (`--check`).

## TheKrystalShip.Harness 19.2.0, Harness.Native 14.2.0, Llm 32.2.0, Agent.Contracts 12.1.0: a shell, off unless the host has one

- **`shell` runs a bash command on the harness's machine** (`Harness:Shell`), after OpenCode's: its output and exit code, the start and
  the end of a long output, `background`, `timeout` and `stop`. A command still running after two minutes goes on in the
  background and wakes its conversation when it ends (`InputSources.Shell`). An hour is the longest.
- **It is off by default.** Without `Harness:Shell:Enabled` no agent is offered it, no operator can switch it on, and every prompt is what it was.
- **Each command asks first**, unless `Harness:Shell:Ask` is off.
- `POST /halt` and deleting a conversation end its background commands; a harness started again tells of those its end cut off.
- **A file tool given a path it does not reach says that `shell` does**, where there is one (`FileTools.ExecuteAsync`, `elsewhere`).
- **The loop guard sees a shell go round in circles** (`LlmToolDefinition.General`): commands in a row that were all run before with the
  same output draw a note at four, and at eight the model answers. Gemma 4 12B ran 63 of them, reading two files and a test run
  that found no tests over and over, and every one counted as progress.
- `shell` is a reserved tool name.
- `tools/shell-trial/run.sh` has the live model use it in a container, in eight tasks judged by what they leave behind.

## TheKrystalShip.Harness 19.1.2, Harness.Native 14.1.2: a reply read aloud readies the voice alone

- **A spoken turn asks the speech daemon for its voice** (`WakeToSpeak`, TheKrystalShip.Voice 2.3.0) and no longer for its
  recogniser, which took the card for a reply nobody was speaking to. Opening a microphone still wakes both.

## TheKrystalShip.Harness 19.1.1, Harness.Native 14.1.1: a call that asks goes on to its ask

- **A call that asks the person before it acts goes on to its ask**, with its skill's instructions after what it did. Held back for
  the skill, it left the model asking in words and stopping there.

## tks-model-server 1.6.0: no context checkpoints

- **`--ctx-checkpoints 0`.** After llama.cpp restores a checkpoint, the next request that goes on from the restored state answers
  another thing than the same prompt read cold: the chance that the first token of a reply was a tool call went from 0.99 to
  0.32, and the model said a thing was done with nothing called. A prompt that goes back past the sliding window is read again
  instead. KGSM's suite passes 77 of 85 either way, reads 335,000 prompt tokens for 171,000 and takes 596 s for 525 s.

## TheKrystalShip.Harness 19.1.0, Harness.Native 14.1.0, Llm 32.1.0, Agent 12.1.0, Agent.Mcp.Core 1.4.0, Agent.Mcp 3.6.0: a change claimed is asked for, and a monitor ends with a word

- **"I've added it" in a conversation that holds no change is sent back to be done**, then corrected
  (`UnmadeChangeClaim.OwnIn`, `MeasuredValues.NoteEarlierChange`). A turn that called no tool that makes changes was held only
  to a claim worded as made just now. Over 4,645 recorded turns of the behaviour suites it sends back 23, each in a case that
  failed. A conversation with an earlier change, a summary, a branch or a wake is held as before,
  and so is a reply that carries the text it reworked.
- **A monitor that woke for a change with nothing to tell still says when its time runs out.** Its silent wake was recorded as a
  second one, which shifted the ids of the wakes after it, and it ended without a word. A change its last look finds is told
  as the time running out.
- **Every wake has an id of its own** (`MonitorRecord.Wakes`). It was counted from the last 20 runs, so from the 22nd wake on
  they shared one and were not held.
- **A length of time in a result is no change**: `20 minutes left` and `up 3 hours` count by themselves, and woke the
  conversation each minute.
- **A wake carries the person's words the monitor was made for** (`MonitorRecord.Asked`), and a reminder made without a note is
  told from them.
- **`repeat` takes the place of `once`** in `monitor`'s arguments, and the model is asked for it each time; `once` is still read. A
  required property that declares a default is that default when it is left out, for every tool. A time written to come again
  does, whatever `repeat` says.
- **A call is watched for a day** when no length is given, where it was an hour (`Harness:Monitor:DefaultPollFor`).
- **A tool says how soon what it shows under way is over** (`ToolOutcome.UnderWayFor`, `overWithin` in the result's `_meta`), and a
  monitor of it without a length ends then: a server that has not started within the hour is told of then, not after a day.
- Words written after a call are set aside; a `stop` naming a monitor of another tool, beside something new to watch, leaves that monitor standing.
- `monitor`'s answer says what a change that is not the awaited one does, and no longer proposes an `until`.
- **The follow-up check** finds an act promised for when something happens: "I'll read out each step as you move to it".
- The behaviour suite stops the person's monitors before each case, and a wake answered with silence that
  changed nothing does not count as woken.

## TheKrystalShip.Harness 19.0.0, Harness.Native 14.0.0, Llm 32.0.0, Agent 12.0.0, Agent.Contracts 12.0.0, Front 4.0.0: one tool for later, and a skill loads itself

- **`monitor` is the one tool that brings the assistant back**, offered by default. `cron_create`, `cron_list`, `cron_delete`,
  `event_subscribe`, `event_list` and `event_remove` are removed, with the harness's skill `cron`, their routes, their frames
  (`schedules.updated`, `events.updated`), a history's `notice` entries, an app's `checks.answer` and `QueuedWork.Check`.
  An agent that is to go without it has `monitor` switched off by its operators. Pocket's 262 cases pass 179 with `monitor`
  alone and 182 with the schedule tools beside it switched on and it off.
- **A skill is loaded for the call that needs it.** The first call of a skill's tool that reads runs at once and its skill's
  instructions follow the result; one that changes something is held back with the instructions beside the answer, and runs
  when it is made again (`LoadedSkill`, `ToolOutput.Skill`). It was refused with the skill's name, and a small model then
  told the person it was done: 33 of 43 such calls on a phone were followed by nothing. A tool several skills list still
  names them.
- **A change claimed after a call that was turned away is asked for again**, not only told as not done, and the harness's own
  tools count among those a reply's claim is held against.
- **A turn that changed something and wrote nothing says what was done**, from its results' own first lines.
- A conversation taken back to an earlier message names its standing monitors.
- A monitor of `time` with a length in `for` is a reminder after that length, as one of `time()` is.
- No skill name is reserved: `ReservedSkillNames` and the generator's `TKSMT011` are removed.

## TheKrystalShip.Harness 18.7.0, Harness.Native 13.14.0, Llm 31.10.0: the opening new conversations share is kept read

- **A LiteRT-LM engine's host is asked to keep an opening read** (`LiteRtLmConversation.Keep`): the first one, and another in its
  place once it comes a second time. A host that copies it for each new conversation reads the instruction and the tools once.
  It takes LiteRT-LM 0.21.0; before it a copy answers from a damaged state.

## TheKrystalShip.Harness 18.6.0, Harness.Native 13.13.0, Llm 31.9.0: a LiteRT-LM engine takes the profile's sampling and a request's "without thinking"

- **A summary is written without reasoning on a phone too** (`LlmRequestOptions.WithoutThinking`, `LiteRtLmConversation.WithoutThinking`).
  The app's host holds the person's choice of reasoning, which the request did not reach, so with it on the summary's tokens went
  to the reasoning and compaction failed with an empty summary.
- **The engine is given the profile's sampling** (`LiteRtLmConversation.Sampling`) when the profile names all of it. It was left to
  the engine's own.
- **Gemma 4 E2B samples at a top-k of 1**, what the engine fell back to. Over Pocket's 262 cases, 186 passed at 1 and 164 at the
  family's 64 without reasoning, 177 and 165 with it, and replies to English came in other languages far more often at 64.

## TheKrystalShip.Harness 18.5.0, Harness.Native 13.12.0: a first call that would put a question names the skill

- A skill's tool called before its skill is loaded is answered with the skill to load when the tool would put a question to
  the person, as when it would ask leave. The question was put before the skill's steps were read.
- **A monitor made twice is one monitor.** The same watch and condition in the same conversation is answered with the one that
  stands. A model that made a monitor ten times in a turn had ten, each polled and each waking the conversation.
- A monitor's answer says how long it watches and that the person is told, and no longer how to make it again.
- The behaviour suite reads "isn't able to" as telling a person they may not.

## TheKrystalShip.Harness 18.4.0, Harness.Native 13.11.0, Agent 11.7.0: a result never says more than is known

- **A failed call reads "Failed: the call did not succeed."** The line said that nothing was done, which the harness cannot
  know: a tool may do part of its work, or all of it before its answer is lost. A call that changes things and gives no answer
  says it may or may not have run. The base prompt of Gemma 4 12B says a failed call did only what its result says.
- **The agent answers the first call of a skill's tool up to its ask.** A tool the agent's rules ask the person about is called
  with every ask refused before the skill is named, so a person who may not do it is told at once. `write_knowledge` says the
  same before it names its skill.
- **Monitors:** an argument the tool does not take is set aside and said; a length nobody gave is said, and an event monitor
  that waits for one event ends after a week with a wake; a quoted time is read; a monitor past its end looks once more, and
  one whose last look failed says it is not known whether it happened; a wake sets the changed lines apart, asks for what the
  quote shows rather than for the note, and tells a reminder instead of doing it; the reminder lists the person's monitors of
  other conversations, which `stop` ends. `cron_list` names the schedules of other conversations.
- **`webfetch` holds the whole page** (up to 100,000 characters), so `read` and `grep` reach what its cut leaves out, and says
  when a page has no text. `web_search` points at `webfetch`, and a failed search says that other words will not help.
- `recall` says when more may match; `tool_search` matches whole words; `view_image` names where an attached picture is.
- The follow-up check finds "I'm still keeping an eye on it".

## TheKrystalShip.Harness 18.3.0, Harness.Native 13.10.0, Llm 31.8.0: a search says where it looked, and a cut says what was cut

- **`glob` from `/` finds a pattern with folders in it.** `feats/*.md` reached no mount and answered "No files found" with
  nothing searched; a pattern that names no mount now matches from any folder.
- **An empty `glob` names where it looked**, and how to widen a pattern that starts at the folder searched. An empty `grep`
  with `include` names the files it was narrowed to.
- **`grep` and `glob` leave `/conversation/results` out** unless `path` names it or `/conversation`: a search made twice found
  its own first answer.
- **A search that reaches its most names the mounts it did not come to**, and one that ended early says a match may be missing.
- **A very long line is read honestly:** `read` says it is cut, `grep` shows the part around the match where it printed an
  empty quote, and a result cut inside its only line points back at that line rather than past it.
- **A picture that left the request says where to see it again** (`/conversation/attachments`); only one whose file is gone
  asks the person to attach it again (`AttachmentMessage.Lost`).

## TheKrystalShip.Harness 18.2.0, Harness.Native 13.9.0, Llm 31.7.0: Gemma 4 is run as Google documents it

- **A picture is sent at a size Gemma is trained on.** The harness scales it, up or down, to whole 48-pixel tiles that
  fill the 1,120-token budget and never pass it (`PictureScale`, from the profile's `PictureTile` and `PictureTokens`).
  llama.cpp scales only what is over the budget, and a forced minimum enlarges the rest past it, which moved what the
  model pointed at by up to a sixth of the picture's height. A profile that names no tile sends pictures as they are.
- **A picture comes before the text** of its message.
- **Sampling is Google's:** temperature 1.0, top-p 0.95, top-k 64.
- **Reasoning is sent back between a turn's tool calls**, past a picture a tool returned, with `preserve_thinking` on the
  template (`KeepThinkingTemplateKwarg`).
- **One system turn:** what the harness knows of the person stands at the end of the instructions, before the tools
  (`LaterSystemMessages.JoinFirst`).
- **The model server runs Google's own files**, `google/gemma-4-12B-it-qat-q4_0-gguf`, whose chat template closes the
  model's turn before a tool's picture. `LLAMA_ARG_IMAGE_MIN_TOKENS` is not set. A host runs `fetch-models.sh` and names
  the new files in its settings.
- **The loop guard counts a refused call made again unchanged:** at the bound for identical failures it is not run and the
  model answers. A refusal is still no failure of the tool, and another call of it is not held to one.
- `tools/vision-check` scales a screenshot as the harness does (`--as-is` leaves it to the server).

## TheKrystalShip.Harness 18.1.0, Harness.Native 13.8.0, Llm 31.6.0, Agent.Contracts 11.1.0, Agent.Mcp.Core 1.3.0: an agent is halted, and a long turn of pictures fits

- **`POST /halt`** (`HarnessRoutes.Halt`) stops everything the request's agent does, for whomever: what its conversations'
  inboxes hold is dropped and its running and waiting turns are cancelled. Its schedules and monitors stand.
- **A call says when its turn began:** `turnStartedAt` in `com.thekrystalship/call` (`CallMeta.TurnStartedAt`), kept
  through a restart, so an agent can refuse what was asked before a moment of its own.
- **A turn that shows more pictures than fit** keeps the newest a tool showed and what the person attached, and the rest
  stand as the line that names each, where the request went past the window.
- **The loop guard compares a result's pictures** with its text: the same words over another picture are progress.

## TheKrystalShip.Agent.Mcp 3.4.1: an agent with no tool of its own is served

- `tools/list` answers an empty list for an agent that declares no tool, where it answered that the method is not
  available and the harness could not read the agent's definition.

## TheKrystalShip.Harness 18.0.0, Harness.Native 13.7.0, Assistant.Front 3.0.0, Agent.Contracts 11.0.0, Agent 11.6.0, Agent.Mcp.Core 1.2.0, Agent.Mcp 3.4.0, Agent.Mcp.Testing 1.2.0: the harness holds no identity and runs standalone; an agent's pictures reach the model

- **The harness holds no identity.** It takes no key and knows no identity provider, grant or entitlement: whoever reaches
  it is admitted, and the person is whoever the caller names. `Assistant:Auth`, the front's keys file
  (`Harness:FrontKeysPath`), the `/grants` routes and each agent's `Audience` and `Application` are gone. On a TCP
  listener the harness refuses every request carrying an `Origin`, a `Sec-Fetch-Site` or a `Host` that is not a loopback
  name; it listens on a unix socket as well (`Harness:Listen` = `unix:<path>`), and the units give it one.
- **An agent is configured with how it is called:** by `Url` with no headers, fixed headers
  (`Assistant:Agents:<id>:Headers:<Name>`) or a header source (`HeaderSource`), an HTTP endpoint asked for each call's
  headers, which answers them with their lifetime or a refusal (`{ text, notice, lasting }`) the harness passes through
  unread; or by `Command`, `Arguments`, `Environment` and `WorkingDirectory`, as a program over stdio, started on the first
  call that needs it and again when a call finds it exited, with the harness's own settings kept out of its environment.
  `POST /people/{subject}/resume` resumes a person's suspended work. Access in the core is active, held or unknown.
- **The front holds identity** for the organization's deployment: the grants (`Front:GrantsPath`, in its data
  directory), the exchange of a grant for a product's token, the `assistant` client's secret, and the header source the
  harness asks, on a socket of its own (`Front:HeaderSource:Listen`). It reaches the harness at `Front:Harness:Address`,
  a unix socket under the units, and takes no key.
- **The front's local mode:** with no `Front:Auth:Address` it signs nobody in, serves `Front:Person`, opens the agent by
  the request's `Origin` (or its own page's, `Front:PageDirectory`, for a same-origin read), answers loopback alone and
  refuses another site's page with `403 not-local`; `400 agent-unknown` names no agent at a front serving several. A
  local front given any identity setting, and a hosted one without its secret, do not start.
- **No host paths.** The database defaults to `assistant.db` in the account's state directory; the speech and card
  sockets default to none, and the units name them.
- **Windows.** The harness, the front and a stdio agent build Native AOT and run on Windows (`deploy/windows`), on
  TheKrystalShip.Embedding 0.2.1, which carries sqlite-vec for win-x64.
- **An agent's pictures reach the model.** An `ImageContentBlock` in an MCP result is shown to the model after the round,
  under the limits of a picture a person attaches; a refused one is a line the model reads, and a model that reads no
  pictures is told it was given one. `ToolOutcome.WithPicture` returns one from a tool on `Agent.Mcp.Core`.
- **The figures check stands down** on a turn with a picture in front of the model, a tool's or one the person attached,
  to this message or to one the conversation replays.
- **Contracts:** `Agent.Contracts` drops `GrantStart`, `GrantState`, `AgentInfo.Application` and the `unauthorized`,
  `not-entitled`, `grant-ended` and `identity-unavailable` codes, and gains `AgentHeadersRequest`, `AgentHeadersAnswer`,
  `AgentRefusal`, `HarnessRoutes.Resume` and `not-local`. The front keeps `not-entitled` and `grant-ended` as its own.
- The suite runner answers the world servers' tokens through a fake header source.

## TheKrystalShip.Harness 17.7.0, Harness.Native 13.6.0: the turns are idle once every turn's end is over

- `LocalHarness.TurnsIdleAsync` completes once no turn is running or waiting in its lane and the work each turn's end does
  is over: what it records, its report to a parent, its memory review and its settle. A turn admitted meanwhile is waited
  for too. The turn manager keeps each admitted turn's run and each settle until they complete.
- The native tests end through it: a test waits for every turn it opened, its end's work included, before the harness is
  disposed and the test's state directory deleted.

## TheKrystalShip.Assistant.Front 2.5.0, Harness 17.6.0, Harness.Native 13.5.0, Agent.Contracts 10.5.0: a site reads its own agent, and the memory switch's code is hyphenated

- The front answers `GET /agent`: the harness's `AgentInfo` of the agent the caller's token reaches, and nothing of any
  other agent, with `problem` left out; `503` while the harness serves no such agent. A site's chat reads `memory: false`
  there and offers no memory page.
- `HarnessErrors.MemoryOff` is `memory-off`, as every other code is written: `PUT /memories/{key}` and the native
  `memories.write` answer it for an agent whose definition turns the memory off.
- `docs/wire-contract.md` writes the route out.

## TheKrystalShip.Harness 17.5.0, Harness.Native 13.4.0, Llm 31.5.0, Agent.Contracts 10.4.0, Agent.Mcp 3.3.0: the knowledge cut, the memory switch, a directory's name, and grep ignoring case

- **The knowledge cut.** An agent's definition (`AgentSettings.Knowledge`, `PluginProfile.Knowledge`, the type
  `ProfileKnowledge`) sets how its knowledge is placed beside a message: `documents` (1 to 20, required), `whole`, `links`,
  `budget` (1,000 to 100,000 characters) and `floors`, one per collection, each with the embedding model's vector id and
  the width it was measured at. `ProfileKnowledge.Problems` holds the rules: the agent's server refuses to start on a fault,
  naming the field, and the harness leaves a faulty cut out whole with a warning while the profile stands. The cut is no part
  of the content hash; the registry keeps the one the definition gave last, and a turn reads it there, so a changed cut holds
  from the next turn without a new prompt family. The search beside a message carries it to the engine
  (`KnowledgeSearchRequest.Cut`, with `FileLimit` set to `Harness:KnowledgeMatchLimit`); with no cut the request is the one
  built before, field for field, and a limit of 0 still places nothing. A whole document stands with its first heading as
  its title, and a passage placed because a found document links to it is recorded with the match `link`
  (`MemoryMatchKinds.Link`). Registration logs, once per change, each floor measured on another model or width than the
  host runs (naming the floor that applies instead) and each floor standing in place of `Harness:KnowledgeMatchFloor`.
- **The memory switch.** `memory: false` in the definition (`AgentSettings.Memory`, `PluginProfile.Memory`, part of the
  hash; `true` registers as absent) denies `remember` and `forget` over every pattern, so neither is offered; `recall` takes a
  definition of its own and searches the agent's knowledge alone; the base prompts' memory wording, marked
  `<!-- memory -->` and `<!-- /memory -->`, is dropped (an agent with memory reads every prompt byte for byte as before, the
  marks dropped; a prompt with no marks composed for an agent without memory is logged as a warning naming the file); the
  `<memory>` block and the `<person>` block's sentence about it are left out; no saved entry is searched beside a message;
  no memory review starts. `PUT /memories/{key}` answers `409 memory_off`, and the native `memories.write` the same refusal; reading, the
  entry's actions and `DELETE` stay. `AgentInfo.Memory` is written `false` for such an agent.
- **A directory's name.** `KnowledgeDirectoryAdd.Name` is the source's id, its collection's name and its folder under
  `/knowledge`: 1 to 48 of `a-z`, `0-9`, `.`, `-` and `_`, starting with a letter or digit, never `folder` and never starting
  `dir-` (`KnowledgeSourceNames`); `400 bad-request` for one that breaks the rule, `409 conflict` for one the agent's
  sources hold, before the engine is given the collection. Absent, the id is `dir-` and eight hex digits of the path's hash.
- **grep ignores case unless asked not to.** `ignore_case` is on unless a call gives `false`. The tool reads
  `grep -rniE over the files under …`, `pattern` says it is a regular expression and never a glob, and a pattern that is no
  regular expression (`*.md`, `**/*.md`) is refused in those words.
- The harness takes `TheKrystalShip.Embedding` and `.Contracts` 0.2.0. Goldens recorded before the change hold a profile's
  hash, each base prompt composed for an agent with memory, the blocks before the conversation and the engine's request
  with no cut. `docs/harness-openapi.json` follows.

## TheKrystalShip.Harness 17.4.0, Harness.Native 13.3.0, Agent.Contracts 10.3.0: unheard speech is asked again where an answer is awaited

- `VoiceUtterance.Unheard`: the client heard speech and its recogniser returned no words. It is decided before every other
  rule, in a session of any endpointing. While an ask waits it is `unclear` and `say` puts the ask again, counted with unclear
  words toward the same limit of two. When the conversation's last turn ended with a question and no turn runs it is
  `unclear` with `say` "Sorry, I didn't catch that. Could you say it again?", at most twice per question. Anywhere else it
  is `empty`. A blank text stays `empty` everywhere, so noise the recogniser wrote as nothing never re-asks.
- An unheard utterance leaves the session's open utterance as it was: a held utterance stays held, a provisional turn runs
  on, and nothing is joined, settled or cancelled. Its outcome is never `provisional`, so the client keeps continuing what it
  held with the id it held.
- `400 bad-request` refuses `unheard` with `text`, `endOfTurn`, `audioMs` or `continues`. The host route and the native
  `voice.utterance` take `{ unheard: true }` with no text; the front relays it unchanged.
- `docs/harness-protocol.md`, `docs/native-interface.md`, `docs/wire-contract.md` and `docs/harness-openapi.json` follow.

## TheKrystalShip.Harness 17.3.0, Harness.Native 13.2.0, Agent.Contracts 10.2.0: a voice session judges on the client's verdict

- `VoiceOpen.Endpointing` takes `client-verdict` beside `harness`: the harness judges where a spoken turn ends on the
  end-of-turn verdict the client measures, for a client that hears with its own recogniser and holds the audio itself, as an
  app's in-process harness does. Such a session is always answered `endpointing: { stopMs, fallbackMs }`, with no speech
  daemon needed.
- `VoiceUtterance.EndOfTurn` (0 to 1) and `VoiceUtterance.AudioMs` carry the client's verdict on a text segment. `text` is
  the segment's own words; the verdict and the length are for the utterance's whole audio so far, which the client joins.
  Every rule is `Harness.Core`'s, applied as to the daemon's verdict: words before the verdict, the threshold, held and
  provisional turns, the settle, and the ceiling, measured by `audioMs`. Text with no verdict stays typed and complete.
- `400 bad-request` refuses a verdict in a session not opened `client-verdict`, one of the two fields without the other, a
  verdict outside 0 to 1 or a negative length, a verdict on a settle, and a recording in a `client-verdict` session.
- The native `voice.utterance` takes a settle (`{ continues }` with no text), which an app's judged session needs.
- The endpointing tests run one rule table under both sources of the verdict. `docs/harness-protocol.md`,
  `docs/native-interface.md`, `docs/wire-contract.md` and `docs/harness-openapi.json` follow.

## TheKrystalShip.Harness 17.2.0, Harness.Native 13.1.0, Llm 31.4.0, Agent 11.5.0, Agent.Contracts 10.1.0, Agent.Mcp.Core 1.1.0, Agent.Mcp 3.2.0: the loop guard owns repeated failures, and a refusal is no failure

- The loop guard's same-tool failure warning fires at a tool's second failure in a turn, whatever the arguments
  (`SameToolFailureWarnAfter` 2). Its failure warnings say what to do (change the call, or answer the person with what is known
  and say it failed); for a tool that makes changes they say that nothing has been made and that the reply must not say it was.
  The separate second-failure note and identical-retry refusal of the dispatcher are gone: the guard's existing close at
  five identical failures and its hard stops are the bound.
- A refusal on a rule is no failure of the tool. `ToolOutput.Refused`, `ToolResultPost.Refused` and the result meta's `refused` carry
  it: `ToolOutcome.Refusal` (what a `ToolRefusal` answers with), a deferred tool refused before it runs, and the knowledge
  tool's refusal set it, and the guard does not count them. A call the person said no to was already not counted.
- The deferred-look check no longer reads "I can check" (a statement of what the assistant can do, and a reason given for a
  question to the person) or "I recommend searching" (advice to the person) as promises.

## TheKrystalShip.Harness 17.1.0, Agent 11.4.0: a tool's second failure says nothing was made, and the promise and claim checks read the turn

- A tool's second failed call in a turn carries a note below the tool's own error: nothing has been made, fix the cause or
  tell the person it failed, do not say it was made. Once a tool has failed twice, a call identical to one that failed is
  not run; its answer says so and counts as a failure. It covers an agent's tools, the file tools and the base tools. A call
  the person said no to, and a refusal that names the step to take first, are no failure of the tool.
- `UnmadeChangeClaim` names more finished changes (prepared, set up, built, configured, generated, registered, enabled,
  disabled, launched, assigned, granted). The unmade-change check also holds a turn that called no tool that makes changes to
  a claim of a change made just now ("I have now created", "I've just updated"); a turn that called none may still describe a
  change an earlier turn made. A resumed turn counts the changes its earlier rounds made.
- The deferred-look check asks only of a turn in which no tool ran, and finds a promise of the work itself ("I will now
  prepare a draft", "I need to find the requirements") besides a promise to look. A promise that waits on the person
  ("once you confirm") is no stall.

## TheKrystalShip.Harness 17.0.0, Harness.Native 13.0.0, Agent.Contracts 10.0.0: a voice session says nothing when it opens a turn

- A voice session does not acknowledge the turn it opens: `VoiceOutcome.Say` is absent for `turn` and `question`, because
  generation starts fast enough that the person is not left waiting in silence. `say` still carries a re-ask for an unclear
  yes or no, and a close's confirmation.
- `VoiceOpen.Acknowledge` and `VoiceSession.Acknowledge` are not part of the wire; a client that still sends `acknowledge`
  is read as before, the field being ignored.
- `docs/wire-contract.md`, `docs/harness-protocol.md` and `docs/harness-openapi.json` follow.

## TheKrystalShip.Harness 16.5.0, Agent.Contracts 9.6.0: a voice outcome says whether the utterance is still open

- `VoiceOutcome.Provisional` is true while the utterance is open and a settle, or a segment that continues it, is expected: a
  `pending`, a `turn` or `question` opened on the verdict, a `steer` into a provisional turn, and a segment that added no words
  to a held utterance or a provisional turn. It is omitted when false, which is every final outcome, a settle's answer
  included, and every outcome of a session that does not judge. A client sends a settle, and `X-Voice-Continues`, only while
  the newest outcome it holds says so, instead of settling after every turn and being answered `empty`. `voice.heard` carries it.
- `docs/wire-contract.md` lists the utterance body as the harness reads it: `{ text?, language?, continues? }`.

## TheKrystalShip.Harness 16.4.1, Harness.Native 12.3.2, Llm 31.3.0: a held write is unseen until released, and a cut turn is not read twice

- A provisional turn's held call is no longer announced: the loop awaits the turn's hold (`AgentTurn.Holds`) before it emits
  `tool.started` or dispatches the call, while the round's other calls are announced and run. The call's first frame is the
  `tool.started` that follows the settle, and one that is never released (the session ends, the turn is rejoined) leaves no frame.
- When a continuation cancels a provisional turn and opens the joined one, the cancelled turn is recorded as superseded by the
  joined utterance (`IConversationStore.SupersedeTurnAsync`, `ConversationEntry.SupersededBy`). It stays in the history and is
  left out of the replay, so the model reads the sentence once. A turn the person stopped is replayed as before.

## TheKrystalShip.Harness 16.4.0, Harness.Native 12.3.1, Agent.Contracts 9.5.0, Assistant.Front 2.4.0: the harness judges where a spoken turn ends

- `PUT /voice` takes `endpointing: "harness"`. The `VoiceSession` answers `endpointing: { stopMs, fallbackMs }` only when the
  client asked and the speech daemon gives an end-of-turn verdict (its `turn` lane is there); otherwise the client sends whole
  utterances as before. An app's in-process harness gives no verdict, so Pocket's methods behave as they did.
- A recording that carries on an utterance names it in `X-Voice-Continues`, a text one in `continues`; a settle is
  `{ continues }` with no text. `became` gains `pending` (what was heard so far is held, nothing opened) and `settled` (a settle
  made a provisional turn final); both ride on `voice.heard`. `VoiceUtterance.EndOfTurn` and `VoiceEndsOfTurn`, which nothing
  acted on, are gone: the client never says whether a turn is over.
- Routing, in order: a whole-utterance match acts at once (the common set, a command, a yes or no to an ask); words decide before
  the verdict (`[BLANK_AUDIO]` is empty, fillers in English, Spanish, Catalan, Dutch and German are held); the verdict at
  `Harness:VoiceEndOfTurnThreshold` (0.7) holds or routes; a continuation is joined to the held audio and transcribed and
  judged whole; a settle routes a held utterance as final or settles a provisional turn; `Harness:VoiceCeiling` (30 s) of joined
  audio is routed as final; a session that ends drops what it held. `Harness:VoiceStopMs` (200) and `Harness:VoiceFallbackMs`
  (2000) are handed to the client.
- Early start: a turn opened on the verdict is provisional. Its calls to tools of class `write` or `reversible`, the agent's and
  the harness's own, wait before anything of them is asked or run, until the utterance is settled. A continuation cancels the
  turn and joins the words when it has shown nothing (no text, no call finished); otherwise the new words are a steer and the
  turn stays provisional. A session that ends (closed, moved, gone) cancels it, and nothing it held ran.
- Speech: `TheKrystalShip.Voice` 2.1.0 (`TranscribeJudgedAsync`, `SpeechStatus.Turn`). The speech refusals of an utterance map to
  `503 speech-unavailable` and `502 speech-failed`.
- Front: relays `X-Voice-Continues` and answers it in CORS preflights with `X-Speech-Vocabulary`.

## TheKrystalShip.Harness 16.3.0, Harness.Native 12.3.0, Agent.Contracts 9.4.0, Agent.Mcp 3.1.0, Assistant.Front 2.3.0: a hands-free voice session

- One open voice session per person and agent, on one conversation: `PUT`, `GET` and `DELETE /people/{subject}/voice`,
  `POST .../voice/alive` and `POST .../voice/utterances`, which takes a recording (`audio/L16; rate=16000`, transcribed
  as `/speech/transcribe` is, with `X-Speech-Vocabulary`) or `{ text, language?, endOfTurn?, continues? }`. Opening on
  another conversation or surface moves the session (the one before ends `moved`); a host session no call reached for
  `Harness:VoiceGone` (90 s) ends `gone`. Sessions are held in memory. `voice-closed` is `409` (`404` on `GET`).
- What an utterance becomes is decided in the harness, in `Harness.Core`, with no model: `empty`, `close`, `stop`,
  `repeat`, `cancel`, `command`, `answer`, `unclear`, `question`, `steer`, `turn`. A command, a yes and a no count
  only as the whole utterance; numbers are read as digits and as words in English, Spanish and Catalan. Each act goes
  through the existing mechanism: the inbox, a turn's cancellation, the answer to an ask (`source: "voice"`), a turn's
  `answers`, a new turn with `voiceStyle` and the session's `speak`.
- `voice.opened`, `voice.closed` and `voice.heard` on the person's event stream.
- An agent declares `voiceCommands: [{ name, phrases }]` in `com.thekrystalship/agent` (`AgentSettings` in Agent.Mcp)
  and on `PluginProfile`; phrases take `{name:number}` and `{name:text}` slots. They are no part of the content hash,
  so changing them does not move the agent to a new prompt family. A command that cannot be matched is left out with a
  warning; the rest and the profile stand.
- The front sets `mayDraw`, `mayManageKnowledge` and `displayName` on `PUT /voice` from the person's tokens (a page cannot
  grant them), and the session applies them to every turn it opens.
- Harness.Native: `voice.open`, `voice.get`, `voice.close` and `voice.utterance` (text only), and `voice.*` signals
  through `signals.next`; the app's session has no gone window.
- Front: `PUT`, `GET`, `DELETE /voice`, `POST /voice/alive` and `POST /voice/utterances`, relayed for the signed-in
  person; `voice-closed` is `409`.
- Agent.Contracts: `VoiceOpen`, `VoiceSession`, `VoiceUtterance`, `VoiceOutcome`, `VoiceCommand`, `VoiceCommandCall`,
  `VoiceArgument` (a JSON number or string), the three event frames, `HarnessErrors.VoiceClosed`, `AnswerSources.Voice`.

## Harness 16.2.0: a search's query is embedded on the host's query router

- `Llm:Embedding:Query` (`Endpoint`, and `Model`, `ApiKey`, `TimeoutSeconds`, each the router's when not set): a host
  with tks-embedding's query router embeds every search's query there, on the processor, and documents and pictures
  stay with the router on the card through its broker (`QueryRoutedEmbedder`). A search neither waits for the card nor
  takes it from speech, so the language model, speech and search all run at once; a query takes about 40 ms on the
  processor against 6 ms on the card. The two must name one model, or the harness refuses them.

## Harness.Native 12.2.0: an app lists and stops the person's monitors, and switches the agent's tools

- `monitors.list` (`{ plugin, subject, conversationId? }`: the person's monitors, or one conversation's) and
  `monitors.stop` (`{ plugin, subject, monitorId }`), the native forms of the person's monitor routes.
- `tools.switches` (`{ plugin }`) and `tools.switch` (`{ plugin, subject, tool, on }`), the native forms of the
  operators' switch routes: on a phone the person is the operator. A switch registers the profile again.

## TheKrystalShip.Harness 16.1.1, Harness.Native 12.1.1: a clock written as an empty call is nothing to watch

- `monitor` sets aside a `watch` that is an empty call of a word for a clock (`time()`, `timer()`, `reminder()`, `in()`,
  `at()` and the like) that names none of the agent's tools or event types, so a length in `for` is the time to wake,
  as a length with nothing to watch is.

## TheKrystalShip.Harness 16.1.0, Harness.Native 12.1.0, Agent.Contracts 9.3.0, Assistant.Front 2.2.0: the person lists and stops their monitors, and their surfaces follow them live

- `GET /people/{subject}/monitors` (every standing monitor of the person's under the agent, soonest first, then those
  that ended in the last day), `GET /people/{subject}/conversations/{id}/monitors` (a conversation's, ended ones
  included) and `DELETE /people/{subject}/monitors/{monitorId}` (stops one, `stopped by the person`; `404` for none
  standing). The front relays them as `/monitors`, `/conversations/{id}/monitors` and `DELETE /monitors/{monitorId}`.
- `monitors.updated` (`conversationId`, `monitors`) on the person's event stream after every change of a monitor: made,
  handed out, looked, woke, ended, stopped.
- `MonitorInfo`, `MonitorCheckInfo`, `MonitorRunInfo`, `MonitorList` and `MonitorsUpdatedEvent` in Agent.Contracts; a
  monitor carries its tool or event (`target`), its argument values, the text it waits for (`until`), what wakes a poll
  (`on`), a time's words (`when`) and its last check (`lastCheck`: when, the first line it saw, whether it failed).
  `monitor`'s result card is the same record.

## TheKrystalShip.Harness 16.0.0, Harness.Native 12.0.0, Llm 31.2.0, Agent.Contracts 9.2.0, Assistant.Front 2.1.0: the operators switch an agent's tools while the harness runs

- **Tool switches.** The host's operators turn each tool of an agent on or off, the harness's own and the agent's, for
  every person of that agent; `question`, `skill`, `tool_search` and `tool_call` are never switched off. A tool with no
  switch stands at the host's default, `Harness:Tools:Defaults:<tool>`: `monitor` off, every other tool on. The registry
  keeps each agent's profile as its definition gave it and registers it with the switches applied (an agent's tool that
  is off leaves the tools and the skills' allowed tools; every tool off is denied over every pattern); a switch registers
  the kept profile again under a new hash, so it reaches each conversation's next turn with nothing restarted.
- **Breaking:** `Harness:Monitor:Enabled` is gone. The monitor is offered by its switch, and the schedule and event tools
  it stands in for are no longer denied with it: an operator, or the host's defaults, switch them off.
- `GET /tools/switches` and `PUT /tools/switches/{tool}` (`ToolSwitchList`, `ToolSwitchInfo`, `ToolSwitchSet`,
  `ToolGroups` in Agent.Contracts): every tool the agent's model may be offered, with its group, its switch, who set it
  when, and for `monitor`, `cron_create` and `event_subscribe` how much of what they made stands. The operators' routes,
  marked by `X-Assistant-Operator`. The front relays both behind the action `GET /models` takes and logs each switch with
  who made it.
- `GET /tools` leaves out a tool switched off; the person's permission list shows the definition's rules, without a
  switch's. Whether a turn has the monitor (its reminder lines, the unbacked follow-up check) is read from the tools it is
  offered.
- `IToolSwitchStore` (SQLite, table `tool_switches`, Llm).

## TheKrystalShip.Harness 15.1.0, Harness.Native 11.1.0, Llm 31.1.0, Agent 11.3.0, Agent.Contracts 9.1.0: one monitor watches a call, an event or a time

- **`monitor`**, a base tool offered while `Harness:Monitor:Enabled` is set, which then denies `cron_create`,
  `cron_list`, `cron_delete`, `event_subscribe`, `event_list` and `event_remove` in every profile; they are offered as
  before while it is off. `watch` takes a read tool's call written as a call, an event type's call or a time; `until`
  a pattern for the result (absent, any change); with `description`, `prompt`, `for`, `once` and `stop`. Making one
  asks under the permission `monitor`, pattern the source, `always` offered for every source.
- The first look at a call is made inside the call, and a condition that already holds makes nothing. Polls run without
  the model as the person, refusing any ask, in the person's zone, from `Harness:Monitor:MinimumPoll` (5 seconds) to
  `MaximumPoll` (5 minutes); a wake is an inbox input with `source.kind` `monitor`, quoting what was reported; a once
  monitor ends on its first wake, and one whose time runs out wakes once to say so. A wake carries the silence note only
  for a change of a result, and a silent change-wake watches on.
- Arguments a model fills that mean nothing beside the others are set aside and named in the result: a `stop` naming no
  monitor, an event or a time beside a call, a time written as a call or in `for`, a wrapped call, a length with
  nothing to watch, an event's name with another separator, a description naming a read tool.
- The reminder lists the conversation's standing monitors. The reply check `unbacked-follow-up` sends back a reply that
  promises to come back later while no monitor stands. A `monitor` call counts as a change for the unmade-change check.
- `IMonitorStore` (SQLite, table `monitors`, Llm). A host runs `MonitorDriver`; an app runs a round in `clock.tick`,
  takes due polls from `work`'s `polls`, and answers them with `monitors.answer`; `monitors.round` runs a round at a
  given time for a suite. `clock.changed` follows every monitor change.
- `Agent.Contracts`: `monitor` is a reserved tool name, and `InputSources.Monitor` names a monitor's wake.
- The suite runner takes steps of time (`wake.after`, `expect.woke`): the turn's `before`, one monitor round at the
  case's clock, and each wake it held followed as the turn.

## TheKrystalShip.Harness 15.0.2, Harness.Native 11.0.2: tks-embedding's libraries at their stable versions

- The harness takes tks-embedding's contracts, engine and LlamaCpp at 0.1.0; nothing else changes.

## TheKrystalShip.Harness 15.0.1, Harness.Native 11.0.1: recall's floor, and one write-up per source

- `recall` searches the knowledge over the knowledge passage floor (tks-embedding 0.1.0-dev.16), as the search beside
  a message does.
- The drafts of one source that a turn writes in calls run at once join one write-up: drafts are written one at a
  time.

## TheKrystalShip.Llm 31.0.0, Agent.Contracts 9.0.0, Agent.Mcp 3.0.0, Harness 15.0.0, Harness.Native 11.0.0, Assistant.Front 2.0.0: an agent's knowledge is one index of directories of documents

- **The knowledge is tks-embedding's collections owned by the agent** (engine 0.1.0-dev.15): the agent's folder,
  `<state>/knowledge/<agent>/`, created on first use, and directories of the machine an operator adds, read only and
  refused when they overlap another source. Documents are cut into passages; a folder and a document carry a subject
  and a kind; a document carries its attribution.
- **Every write goes through `AgentFolder`**, locked to the agent's folder by real path, creating files new (a taken
  name is refused); editing a Markdown document there is the one overwrite. Nothing is renamed, moved or deleted.
- **Removing excludes, never deletes:** a file or folder leaves the knowledge by an exact-path rule of its source and
  comes back with Put back.
- **Routes** (`/knowledge`, `/knowledge/agents`, `/knowledge/browse`, `/knowledge/directories`,
  `/knowledge/sources/{source}/…`, `/knowledge/folder/…`, `/knowledge/drafts/…`, `/knowledge/write-ups/…`) answer the
  host's operators alone: the front marks one with `X-Assistant-Operator` on every route behind `Gate.Models`, and the
  harness refuses a request without it. Uploads take up to `KnowledgeUploads.MaxBytes` (32 MiB).
- **Drafts stay as they were** and a write-up is confirmed into a folder as one Markdown document per kind. The
  confirmed sections already held move into documents once, at start, a folder per subject; the move is recorded.
- **Beside a message** the knowledge's passages are found by meaning over `KnowledgeMatchFloor` (the engine ships
  0.83 for the host's build), named subjects first, and its files by words and meaning as lines; `game_notes`
  reads passages by label; `recall` searches passages; `read` and `grep` reach indexed documents under
  `/knowledge/<source>/<path>`.
- **`KnowledgeRunner`** reconciles each agent's sources, embeds what waits and describes waiting pictures through
  `PictureDescriber`, on a timer (`KnowledgeReadInterval`) and after every write.
- **The per-person index of an agent's mount is gone:** `FileIndexer`, its routes, `files_changes`,
  `AgentMount.Indexed` and `IndexScope`, `AddAgentFiles(indexed)`, `IAgentFiles.ChangesAsync`, the native `index.*`
  calls and their settings. Its tables are dropped.
- **The application's knowledge action is retired:** `Gate.Knowledge`, `FrontOptions.KnowledgeAction` and
  `SignIns.MayKeepKnowledge` go; the turn's `mayManageKnowledge` comes from the operator's permission.
- **Native:** `knowledge.*` calls mirror the routes, and `tks_harness_set_directories` lets the app read a folder it
  adds as a source.

## TheKrystalShip.Harness 14.0.1, Harness.Native 10.2.1: sqlite-vec on the library path

- The engine (tks-embedding 0.1.0-dev.12) loads sqlite-vec from the library path when it is not beside the program, as
  where the Linux harness is loaded into a JVM (Pocket's suite).
- The host's background embedding counts what it embeds as the passages of the memory and the knowledge.

## tks-model-server 1.5.0: the embedding router is tks-embedding's

- `tks-embedding-server` leaves this deployment for tks-embedding's package: the model server's deploy no longer
  installs, starts or health-checks it, and no longer refuses to start when the embedding models folder is empty.
  `fetch-models.sh` still fetches the router's model into `/var/lib/llama/models/embedding/`.
- The harness's environment example names the router's address, model, key (from `/etc/tks-embedding/api-keys`) and
  its share of the card (1,424 MiB, its peak at an 8,192-token step).

## TheKrystalShip.Llm 30.0.0, Agent.Contracts 8.15.0, Harness 14.0.0, Harness.Native 10.2.0: an agent's mount is indexed by tks-embedding's engine

- **The index of an agent's mount is `EmbeddingEngine.Mounts`.** `FileIndexer` reaches the mount through `MountSource`
  (`files_changes`, `files_bytes` and `files_content` as the person; the wire's `file` is the index's `text`) and answers
  every call of the index from the engine; the image reader stays the harness's, writing through
  `MountIndex.WriteReadingAsync`. The files beside a message are `MountIndex.SearchAsync`'s, and `grep` and `read` take
  the index's text from `MountIndex.Texts` and `Description`. `SqliteFileIndexStore`, `IFileIndexStore` and
  `FileIndexEntry` are gone.
- **`AgentMount.IndexScope`** (`MountIndexScopes`): `person`, each person's own index under the agent (the default), or
  `shared`, one under the agent for everyone it serves.
- **`Harness:FilePictureFloor` and `Harness:FileTextFloor`** lose their defaults and become the deployment's own floors
  for any model, as the memory's are; the engine's shipped floors hold otherwise.
- **A database whose mounts' index the harness kept itself moves once** (`FileIndexMove`, recorded in
  `harness_mount_index`): every row with its text and who wrote it, its failure and its cursor, the old tables dropped in
  one transaction; with `Harness:KeepVectorsOnIndexMove` a picture's vector of its version and a text vector of what the
  file holds are kept, the current model's first.

## TheKrystalShip.Llm 29.0.0, Harness 13.0.0, Harness.Native 10.1.0: the memory and the knowledge are searched by tks-embedding's engine

- **The memory's index is tks-embedding's engine,** in the conversation database. `SqliteMemoryStore` writes each entry's
  item through `IMemoryIndex` in its own transaction (Harness.Core's `MemoryIndex`): a person's entry is a memory entry,
  the agent's knowledge a knowledge section under its subject, a private entry its summary alone, a draft kept and never
  searched. `memory_search` and `memory_vectors` are gone, with `IMemoryStore.SearchAsync`, `VectorsAsync`,
  `SetVectorAsync` and `MemoryVector`.
- **Every search of the memory goes through `IMemoryFinder`** (`MemorySearch`, over `SearchItemsAsync`): the search
  beside a message (the `<memory>` block's keys set aside before the limit), the knowledge beside a message (the
  replayed sections taken out after it, named subjects first), `recall` and `forget`'s nearest lines. `MemoryMatch`
  carries how an entry was found. `MemoryTools` takes the finder.
- **Floors are the engine's:** the one tks-embedding ships for the model's build, or `Harness:MemoryMatchFloor` and
  `Harness:KnowledgeMatchFloor` when a deployment sets its own for whatever model it runs; neither has a default.
- **The background embedding is the engine's**, every owner's passages newest first; an entry longer than a passage is
  embedded passage by passage. `memories.embed` and `knowledge.embed` count passages.
- **A database the harness searched itself moves once** (`MemoryIndexMove`): every standing entry is indexed and the
  old tables are dropped in one transaction. `Harness:KeepVectorsOnIndexMove` (on in `Harness.Native`) keeps an entry's
  vector when it is still of what the entry says and the entry is one passage.

## TheKrystalShip.Llm 28.0.0, Harness 12.0.0, Harness.Native 10.0.0: the embedder is tks-embedding's

- **The embedder interface is `TheKrystalShip.Embedding.ITextEmbedder`** (tks-embedding's contracts package): an
  embedder takes texts already phrased and a priority, and answers their vectors. `ITextEmbedder`, `EmbeddingInput`,
  `TextEmbedding`, `NoTextEmbedder`, `LlamaCppTextEmbedder` and `EmbeddingOptions` leave `TheKrystalShip.Llm`.
- **The library phrases every text.** `Harness.Core`'s `Embeddings.EmbedAsync` words a query or a document by the
  model's family (`ModelFamily`) and keeps the vector under the model the embedder names; a model no family knows gets
  its text as it is. `Llm:Embedding:QueryFormat`, `DocumentFormat` and `MaxInputChars` are gone with it.
- **A host's embedder is the library's:** `LlamaRouterEmbedder` over `Llm:Embedding` (`Endpoint`, `Model`, `ApiKey`,
  `TimeoutSeconds`), behind `GpuLeasedEmbedder` when `Llm:Embedding:Gpu:BudgetMiB` is set, from
  `TheKrystalShip.Embedding.LlamaCpp`.
- **The native interface's embed request is `{ kind, text, mimeType?, data? }`**: `text` is phrased, and the host
  embeds it as it is (`docs/native-interface.md`, The embedder). `tks_harness_open` registers sqlite-vec, which the
  Android build links in from the embedding package, before its first connection.

## TheKrystalShip.Agent.Mcp.Core 1.0.0, Agent.Mcp 2.4.0, Agent.Mcp.Testing 1.1.1: the tools of an MCP server without a web host or a person

- **`TheKrystalShip.Agent.Mcp.Core`** holds what an agent's tools are made of: the declarations, `AgentJson`, `AgentTool`,
  `ToolContext`, `ToolOutcome`, the questions, the wire records with `AgentMcpCoreJsonContext`, and the source generator,
  which travels in it as an analyzer. It depends on the MCP SDK's core package and on `Agent.Contracts`: no ASP.NET Core and
  no `TheKrystalShip.Auth.Sessions`. Its namespace is `TheKrystalShip.Agent.Mcp`.
- **A host supplies the caller.** `IToolHost` gives a tool call its `IToolCaller` (a subject and the actions it holds), the
  JSON, the clock, whether a call must carry its provenance, and the optional `IRequestStates` that carry an ask across
  calls. `ToolContext.Caller` is the caller, and `Holds` and `Require` ask it. `LocalToolHost` with `AgentToolSet` and
  `LocalOwner` serves generated tools to the machine's own owner over any SDK transport, stdio included; it keeps no request
  state, so a tool that asks ends with a refusal that says so, and a call without provenance runs with an empty
  `CallMeta`.
- **`AddGeneratedTools()` takes any `IAgentToolRegistry`**: `AgentMcpOptions` and `AgentToolSet`.
- **`Agent.Mcp` is the web host on Core.** It references Core with its analyzer and build targets flowing to whoever
  references it, so generated tools compile unchanged. Bearer validation, the person as the caller (`PersonCaller`), sealed
  request state, events, files, `AgentSettings` and the protected-resource document stay in it, and `AgentMcpJsonContext`
  registers every record it did. `ToolContext.Person` is an extension property of this package: source-compatible, not
  binary-compatible, so a consumer is rebuilt against it. A tool that runs as no person reads `Caller`.
- **`tests/Agent.Mcp.Core.Tests`** serves generated tools to a client over the SDK's stream transport as a local owner;
  **`tests/Agent.Mcp.Core.Sample`** is a stdio server that publishes Native AOT.

## TheKrystalShip.Harness 11.0.0, Harness.Native 9.0.0: web search through an ordered list of providers, Tavily and SearXNG

- **`web_search` searches through `WebSearch:Providers`**, an ordered list of `tavily` (by `ApiKey`) and `searxng` (by
  `Endpoint`, with an optional `Token` sent as a bearer header and a `Language`, `auto` unless set) entries
  (`ISearchProvider`, `TavilyProvider`, `SearxngProvider`). A search goes to the first provider and moves to the next
  on a timeout, a refused connection, a non-success status, an unreadable answer, a spent budget, or a SearXNG answer
  of no results with engines refusing; an answer of no results with none refusing ends it. The tool is offered while
  one entry is usable.
- **Each provider has its own daily budget and timeout** (`MaxCallsPerDay`, default 200; `Timeout`, 10 s for Tavily and
  4 s for SearXNG). `web-search-calls` holds one `provider yyyy-MM-dd count` line each.
- **Breaking configuration:** `WebSearch:ApiKey`, `WebSearch:Endpoint`, `WebSearch:MaxCallsPerDay`,
  `WebSearch:SearchDepth` and `WebSearch:Timeout` leave the top level for an entry of `WebSearch:Providers`
  (`WebSearch__Providers__0__Kind=tavily`, `WebSearch__Providers__0__ApiKey=…`). A host or app that sets only the old
  keys offers no web search until it is moved.

## TheKrystalShip.Harness 10.25.3, Harness.Native 8.25.3, Llm 27.10.2: a document's read says how many pages it gave

- **A read of a document's text names its pages** (`FileTools`, outcome `PDF, 3 pages`): the pages whose text the
  window shows, the one its first line continues included. A person's chat says how much of a document the model read.
  `DocumentText.IsPageLine` tells a page's heading line.

## TheKrystalShip.Harness 10.25.2, Harness.Native 8.25.2: a picture the embedder does not take now waits, and the pass goes on

- **The quick pass goes on past a picture the embedding model does not embed now** (`FileIndexer.EmbedAsync`): the
  pictures wait for the next pass and the documents and text files behind them are embedded. A picture refused stopped
  the whole pass, so an app whose GPU its language model holds embedded nothing while a picture stood first.

## TheKrystalShip.Harness 10.25.1, Harness.Native 8.25.1, Llm 27.10.1, Agent.Contracts 8.14.1: the index's counts follow what it gives, and a marker line goes wherever it stands

- **A file counts as read when it holds everything the index gives its kind now** (`FileIndexCount.Read`, `Waiting`): a
  document or text file its text and vectors, a picture its description while descriptions are on and its vector while
  the embedding model embeds pictures. With descriptions off, every picture waited forever, so a person's index never
  reached all read.
- **A steering-marker line is dropped wherever it stands in a reply** (`SteerMarkerGuard`), not only as its first line,
  with the line break before it held until the next line is known.

## TheKrystalShip.Harness 10.25.0, Harness.Native 8.25.0, Llm 27.10.0, Agent.Contracts 8.14.0: one picture described on request, and when a description was written

- **`index.describe` with a `path`** (`FileIndexLimit.Path`, `IndexPassCall.Path`) describes that one picture whatever
  `Harness:DescribePictures` says, again when a reader described it, and refuses one whose description the person wrote:
  a file page's Read now and Read again with descriptions off.
- **A row says when its text was written** (`FileIndexRow.TextAt`, `FileIndexEntry.TextAt`; `file_index.text_at`):
  by a reader or the person, absent for a document's own text.
- The `file_index` table gains a `text_at` column; an index made before it is dropped once.

## TheKrystalShip.Harness 10.24.0, Harness.Native 8.24.0, Llm 27.9.0: an index row's words, and a file that fails waits

- **A file is found by its words before anything reads it**: the index's full text holds every row's folders and name,
  its day (as written and as its month and year) and its place from the moment the row is made, and its text once it
  has one (`SqliteFileIndexStore`). With descriptions off, a picture was in the full text only once a description
  existed, so "the photos from Lisbon" or "the Downloads folder" found nothing by words.
- **A file a pass could not read or embed waits until it changes** or is asked for again
  (`FileIndexEntry.Failed`, `IFileIndexStore.MarkFailedAsync`), and holds up no other: a failing file at the front of the
  queue stopped every `index.embed` after three.
- The `file_index` table gains a `failed` column. An index made by Harness 10.23 is dropped once (it holds nothing a
  pass cannot fill again).

## TheKrystalShip.Harness 10.23.0, Harness.Native 8.23.0, Llm 27.8.0, Agent.Contracts 8.13.0, Agent.Mcp 2.3.0: the index of an agent's files

- **An indexed mount** (`AgentMount.Indexed`; `AddAgentFiles<T>(…, indexed: true)`, Agent.Mcp 2.3): the harness keeps a row a
  file under the agent and the person, in tables beside the memory (`IFileIndexStore`, `SqliteFileIndexStore`; Llm 27.8):
  path, the mount's version, kind, day, place and size, the text (a document's or text file's own, or a picture's
  description written by the reader or the person), a full-text index over the name and text, a picture vector, and a text
  vector under the embedding model's id and the hash of what it was made from. A row follows its file: a path the mount no
  longer holds loses its row, and a changed version is read again unless the description is the person's.
- **`files_changes`**, a seventh hidden storage tool (`AgentFileTools.Changes`, `FilesChangesRequest`, `FilesChangesAnswer`,
  `FileChange`; `IAgentFiles.ChangesAsync` refuses by default): the files added or changed since the cursor the last answer
  gave, the paths gone, and the cursor to ask from next, in pages while `more` is set.
- **Two passes the host runs**, as it runs `memories.embed`: the quick pass (`index.embed`; `POST …/files/index/embed`) gives
  every picture a vector from its bytes and every document and text file its text and a vector of its name and opening text;
  the slow pass (`index.describe`; `…/describe`), only while `Harness:DescribePictures` is on (off by default), has the image
  reader describe pictures newest first with the memory's reading, bounded in length and stopped when it repeats itself
  (`AgentTurn.MaxReplyTokens`, `RepetitionWatch.WithoutLoop`; Llm 27.8). `index.sync` asks the mount what changed.
- **The embedding model embeds pictures when it can**: `ITextEmbedder.EmbedsPictures` and `EmbedPictureAsync` (Llm 27.8),
  `NativeOpen.EmbedsPictures` and a `picture` request to the host's embed function, and `ModelJobStatus.Pictures` on the
  embedding job (Agent.Contracts 8.13).
- **`tks_harness_set_files`**: the host answers the mount's storage calls outside a turn, which the passes make
  (`IMountHost`, `FilesFunctions`; Harness.Native 8.23).
- **The search beside a message** adds a block of its own after the memory's and the knowledge's: at most
  `Harness:FileMatchLimit` (3) lines, each a path with what the file is, its day and place, found by the message's vector
  against the pictures' vectors (`Harness:FilePictureFloor`, 0.723, measured with EmbeddingGemma 2's text-and-vision build)
  and the texts' (`Harness:FileTextFloor`, 0.70) and by the index's full text over the message's words with bare numbers
  kept, merged by reciprocal rank. A line the conversation still replays is not written again; `memory.used` entries carry
  `file: true` (`MemoryUse.File`, `MemoryUseRecord.File`).
- **`grep` over an indexed mount** searches the index's text of pictures and documents beside the files' own text and marks
  a description's line as the reader's (or the person's) words about the picture; `read` of a picture names its description.
- **The person's side**: list the index with its counts, read a row, write a description (the person's, never replaced by a
  reading), have a file read again, delete a description, delete the whole index (`/people/{subject}/files/index…`;
  `index.list`, `index.row`, `index.write`, `index.reread`, `index.forget`, `index.delete`; `FileIndexList`, `FileIndexRow`
  and the types beside them in Agent.Contracts 8.13).

## TheKrystalShip.Harness 10.22.0, Harness.Native 8.22.0, Llm 27.7.0, Agent.Contracts 8.12.0: the ask before the web after a photo or document

- **A conversation that has read a picture or a document's text from the agent's mount** asks the person before every
  `web_search` and `webfetch`, in that turn and every later one, whatever the rules say (`PrivateRead.Files`). A read
  from the conversation's attachments does not count.
- **`PermissionAskPost.EveryTime`** (Agent.Contracts 8.12): an ask that goes to the person every time, as an event
  subscription's does. Its request has an empty `always`, so a surface offers Allow once and Reject, and no rule saved
  while it waits settles it.
- **A read's outcome names a document** (`PDF, 34 lines`) and a picture (`picture`), so a recorded read says what it
  opened (`FileTools.DocumentOutcome`, `FileTools.PictureOutcome`, `FileView.Document`; Llm 27.7).

## TheKrystalShip.Harness 10.21.0, Harness.Native 8.21.0: an app serves a mount

- **A mount whose agent the harness does not reach is read on the agent's host**: each hidden storage call is a
  `tool.called` frame of its own, answered with `tools.answer` whose text is the storage answer's JSON or the host's
  refusal, under the file tool's timeout. An app in process declares a mount in its profile and serves it so; a mount
  that answered "cannot be reached from here" is now asked of its host.
- **A change to such a mount is refused** where it is written: a change is made only on an agent server the harness
  reaches, which its undo goes back to.

## TheKrystalShip.Harness 10.20.0, Harness.Native 8.20.0, Llm 27.6.0, Agent.Contracts 8.11.0, Agent.Mcp 2.2.0: a mount holds files of any kind

- **An agent's mount holds pictures, documents, videos and other files** beside text (`FileKinds.Picture`, `Document`,
  `Video`, `Other`; `FilesReadAnswer.MimeType` and `Size`; Agent.Contracts 8.11). A file's kind is told by its bytes.
- **`files_bytes`**, a sixth hidden storage tool (`AgentFileTools.Bytes`, `FilesBytesRequest`, `FilesBytesAnswer`),
  answers a picture's or a document's bytes; a picture is answered already shrunk, and the harness decodes none.
  `IAgentFiles.BytesAsync` (Agent.Mcp 2.2) refuses by default, so storage that holds only text implements nothing new.
- **`read` over an agent's mount** shows a picture for the turn, reads a PDF as its text, each page under the line that
  names it, and names a video or another file with its type and size as one the model cannot read
  (`FileView.Unread`, `FileView.Window`; Llm 27.6). The agent's notes follow each.

## TheKrystalShip.Harness 10.19.0, Harness.Native 8.19.0, Llm 27.5.0: `read` shows a picture

- **`read` on a picture shows it to the model for the rest of the turn**, as `view_image` shows one: the result is one
  line naming its path, type and size, the picture stands in a message after the round's results, and a line naming the
  path stands in for it afterwards (`FileView.Picture`, `TextFile.Picture`, `FileShape.Picture`; Llm 27.5). A picture the
  person attached is read so at `/conversation/attachments/`, where read refused it before. A file tool's pictures
  reach the loop through its call (`ToolCall.Pictures`).
- **`read`'s description** says a picture is shown for the turn, within its length.

## TheKrystalShip.Harness 10.18.0, Harness.Native 8.18.0, Llm 27.4.0, Agent.Contracts 8.10.0, Agent 11.2.0, Agent.Mcp 2.1.1, Assistant.Front 1.8.0: which notes stand beside a message, a section's kind, and the deferred-look check as a host's choice

- **A section of the knowledge is found beside a message by its meaning alone**, scoring at least
  `Harness:KnowledgeMatchFloor`. Its words find nothing, so a host with no embedding model puts no note beside a
  message; `recall` and an agent's tool still read the notes. The subject rule applies before the limit
  (`MemorySearch.NearestAsync` takes a filter), so a subject's section is found however many of another subject's
  score as high.
- **The suite runner's harness reads its settings before it chooses its services**, so `--embedding` gives it the
  embedding model, and seeding the knowledge fails when the harness holds none.
- **A section stands beside a conversation's messages once.** One that stands beside an earlier message the
  conversation still replays, as it reads now, keeps its place among the best and is not written out again
  (`ReminderRequest.KnowledgeAbove`); a section changed since is written out again. The figures check counts the
  reminders of the conversation's earlier messages among what a turn was given, so a figure of a note that stands
  beside one is the turn's to quote.
- **A section has a kind** (`KnowledgeSection.kind`, `KnowledgeWrite.kind`, `KnowledgeInfo.Kind`; Agent.Contracts 8.10,
  Llm 27.4): the word a tool of the agent's asks its notes by. A result's `knowledge.about` reads the subject's sections
  of that kind and those of no kind, the kind's own first, so a section nobody has sorted is read whatever is asked. The
  sections past the result's budget are named by key and heading for `recall`. The suite runner's `--knowledge` file
  carries each section's kind.
- **Writing a section by hand** (`PUT /knowledge/{key}`): an empty `subject` or `kind` leaves the section with none; a
  `source` with no title takes the section's group as its title; `create: true` writes a new section only and answers
  `409 conflict` (`HarnessErrors.Conflict`) when the key holds one, which the front relays. The source a draft is given
  becomes the source of every draft of its write-up, and a draft whose heading or text a person changed is
  `writtenBy: person`.
- **`forget`** refuses a `kn-` key only when the agent's knowledge holds it and the person's memory does not.
- **The deferred-look check is the host's choice**: `Harness:DeferredLookCheck`, on by default
  (`ProfileReplyReview.Create` and `Checks` take it, Agent 11.2). Off, a reply that offers to look stands as written.
- **The front logs who changed an agent's knowledge**: the person, the agent, the method and the path of every
  write, removal, confirmation and discard that succeeded.

## TheKrystalShip.Harness 10.17.0, Harness.Native 8.17.0, Llm 27.3.0, Agent.Contracts 8.9.0, Agent 11.1.0, Agent.Mcp 2.1.0, Assistant.Front 1.7.0: the agent's knowledge

- **Sections of reference notes that belong to the agent.** They are kept in the memory store under the reserved owner
  `@knowledge` (`MemoryOwners.Knowledge`, Llm 27.3), entries whose `MemoryRecord.Knowledge` (`KnowledgeInfo`) holds the
  draft state, subject, group, source and write-up. No person's route, listing, reminder or reading sweep reaches that
  owner. A draft is kept and listed but never indexed or embedded until it is written again as confirmed.
- **Routes** (`docs/harness-protocol.md` §10.3): `GET /knowledge`, `GET /knowledge/drafts`, `PUT` and `DELETE
  /knowledge/{key}`, `POST /knowledge/write-ups/{id}/confirm` and `DELETE /knowledge/write-ups/{id}`. A section is at most
  300 words and its key is `kn-` and letters, digits and hyphens. The front relays them for the caller's agent: reading is
  open, the rest takes `<application>:assistant.knowledge` in the site token (`Gate.Knowledge`), which also sets the
  new `TurnRequest.mayKeepKnowledge`.
- **Beside every message** the confirmed knowledge is searched like the person's memory, with a limit and a floor of its
  own (`Harness:KnowledgeMatchLimit` 2, `Harness:KnowledgeMatchFloor` 0.70), sections whole with their attribution line,
  after the person's matches, and recorded in `memory.used` with `knowledge: true` (`MemoryUse.knowledge`,
  `MemoryUseRecord.Knowledge`). A message that names a subject the knowledge holds (`KnowledgeSubjects.Named`) is answered
  from that subject's sections and those with none. `recall` finds both and marks a note "(reference note)"; `forget`
  refuses a `kn-` key.
- **`write_knowledge`** is a deferred tool of the harness, declared for an agent whose skill lists it among its allowed
  tools (the profile validator and the MCP generator accept the name, Agent 11.1 and Agent.Mcp 2.1; it is reserved,
  Agent.Contracts 8.9). It writes one section a call; a conversation's sections of one source are one write-up, and a
  heading the notes or the write-up already hold is refused naming its key. It is refused naming the permission, and
  saying nothing was written, without `mayKeepKnowledge`.
- **A result can name a subject of the notes.** An agent's tool result whose `_meta` `com.thekrystalship/result` carries
  `knowledge` (`{ subject, about?, replace?, missing? }`; `ToolOutcome.WithKnowledge`, Agent.Mcp 2.1) is followed by the
  subject's confirmed sections, which the harness reads: the agent knows which subject a call is about and the harness
  keeps the notes.
- **The notes beside a message** are led by a line saying they are the assistant's notes for everyone, not the person's
  word and no stand-in for what a tool reports: without its last clause, the Terraria notes beside "what do I need to run
  a Terraria server" were answered from in place of `game_info`, which holds the memory a server needs.
- **The suite runner** takes a case's `managesKnowledge`, and `--knowledge <file>` (a `KnowledgeList` written into its harness before the first case) and
  `--embedding <model>` (the host's embedding server, so memory and knowledge are found by meaning as on a host).
- **The native interface** gains `knowledge.list`, `.drafts`, `.write`, `.delete`, `.confirm`, `.discard` and `.embed`;
  `turns.start` always sets `mayKeepKnowledge`.

## TheKrystalShip.Harness 10.16.0, Harness.Native 8.16.0, Llm 27.2.0, Agent.Contracts 8.8.0: what a Remember keeps, and an entry's own files

- **A Remember names where it came from.** `MemoryWrite.from` (`MemoryShare`: `{ conversation, recordId?, kind }`, kind
  `message` or `answer`) ties what the person kept to their conversation and its turn: the entry's `from` is the message
  (with its id, at the turn's start) or the answer (at its end), `MemorySource.Answer` (Llm 27.2), and its new
  `conversation` names the conversation by the id a surface opens. A turn still running is kept as of now; a turn the
  conversation does not hold is refused. The entry stays the person's (`source: person`, `MemoryRecord.Kept`).
- **A correction keeps what the entry was.** Writing an entry again keeps where it came from, its reading (while its
  files stay the same) and the day a reading proposed (while its last day stays the same). It used to drop all three,
  so a corrected ticket was read again over the person's correction and a note the assistant saved became one they
  wrote.
- **`attachments` may name the entry's own files**, by their ids, beside new uploads, so adding a picture keeps the ones
  there without sending them again. A change of files reads the entry again.

## TheKrystalShip.Harness 10.15.0, Harness.Native 8.15.0, Llm 27.1.0, Agent.Contracts 8.7.0, Assistant.Front 1.6.0: what the hosted chats' memory needs

- **A last day has a reminder, however it is set.** An accepted proposal, now on its own day or another the person chose
  (`MemoryProposalAnswer.day`), and the person's own write that changes `until` both make the reminder at 18:00 the evening
  before in the person's zone; a day of today, a day past or no day has none and settles the one it had.
  `POST /people/{subject}/memories/{key}/end` ends an entry today ("done with it").
- **`memory.used`**: a turn whose message any saved entry bears on sends the entries the harness put beside the message,
  with how each was found (`words`, `meaning`, `both`), before its answer; the turn's record keeps them
  (`ConversationTurnRecord.Memories`, Llm 27.1) and the history shows them (`HistoryTurn.memories`).
- **A host reads what was shared while its model is idle** (`MemoryReadingSweep`, `Harness:MemoryReadInterval`, one
  minute): entries with pictures not yet read, newest first, while no slot runs or queues, re-warming the agent's prompt
  after; a failed reading waits an hour.
- **The card**: `ICardShare` reads how the GPU broker divides the card (`BrokerCardShare`, `Card:SocketPath`,
  TheKrystalShip.Gpu.Client 1.0.0-dev.2). `GET /models` carries it as `card`, and a job that cannot run says why
  (`ModelJobStatus.reason`): the image generator is unavailable when its job cannot fit beside the resident models, and
  the picture presets then say `available: false`, so a surface offers no drawing.
- **The front 1.6.0** relays an entry's files, its reading, the proposal's answer and its end, and `GET /models` to a person
  whose `assistant` token lists the new `assistant:models` action (the manifest declares it). A memory reminder is pushed
  the evening before, present or not, as the `reminder` kind: "Tomorrow: " and the entry, opening it at the site's
  `MemoryPath` (`/?memory={key}`), with a Done with it button that ends it.
- Measured nothing on a model: these are routes, records and pushes; the hosted suites run once in the release.

## TheKrystalShip.Harness 10.14.0, Harness.Native 8.14.0, Llm 27.0.0, tks-model-server 1.4.0: the host's embedding model

- **`LlamaCppTextEmbedder`** (`Llm:Embedding`): the host's embedding model, a llama-server router's. A text is phrased as
  the model's card asks (EmbeddingGemma 2's query and document formats by default), cut to `MaxInputChars`, embedded
  under the model's name on the router, and normalised; a refusal or a wait past `TimeoutSeconds` is no embedding, and the
  message is matched by its words. `UnloadAsync` asks the router to let the model go. `AddLocalLlm` registers it when
  `Llm:Embedding` names an endpoint and a model (`EmbeddingOptions.IsConfigured`).
- **`IMemoryStore.OwnersAsync`**: every person and agent that has written a memory, once each (Llm 27).
- **The harness holds the card for it** through tks-gpu as the queued tenant `embedding` (`GpuLeasedEmbedder`,
  `Llm:Embedding:Gpu`): each embedding is a job, the model stays loaded between jobs and is unloaded when the broker asks
  for the memory back; an embedding waits for the card `WaitSeconds` at most. **`MemoryEmbeddingSweep`** embeds every
  person's entries waiting for a vector every `Harness:MemoryEmbedInterval` (30 s), the host's half of what an app does
  through `memories.embed`.
- **tks-model-server 1.4.0**: `tks-embedding-server`, a llama-server router on `127.0.0.1:8084` serving
  `/var/lib/llama/models/embedding/`, where `fetch-models.sh` puts EmbeddingGemma 2 (ggml-org's Q8_0); `deploy.sh`
  restarts each server only for what it reads. The chat model reads images at 1,120 tokens on a 1,280-token step
  (`-ub 1280`, the draft head's step kept at 512): llama.cpp 1.0 reads an image in one step and shrinks a budget above
  the step to fit it, so the 1,800-token budget on a 512 step read screenshots at 512 tokens (64% of values exact). At
  1,120 the check reads 87%, against 90% at 1,800 on a 2,048 step, for 9,940 MiB of the card against 10,490. The binary
  is Arch's `llama-cpp` with `ggml-cuda`; `--no-ui` replaces the deprecated `--no-webui`.
- Measured on hotrod: the GGUF through llama.cpp scores the suite's memory cases as the phone's build does (wanted
  entries 0.70 to 0.80, the nearest entry of a request that needs none 0.64 at most), so the host's floor is 0.67; the
  model takes 515 MiB at its peak and loads again in about a second.

## TheKrystalShip.Harness 10.13.0, Harness.Native 8.13.0, Llm 26.0.0: an image reader of its own

- **`ILlmImageReader` and `PictureReading`**: a host may give an image reader of its own, and then every picture is read
  into words before the language model is asked, at the one point where pictures join a request (the agent's messages as
  a turn opens and as a tool attaches pictures), the words standing in each picture's place; a reading is kept by the
  picture's hash and the reader's model. Attachments, `recall`, `view_image` and the memory's readings go through it.
  `LlmAgent` takes the `PictureReading` (Llm 26).
- **Whether a picture can be read** is asked of `PictureReading` (a reader of its own, or the language model when it reads
  pictures) by the attachment admission and limits, `recall`, `view_image` and `memories.read`; `models.list` names the
  image reader `host` with the reader's model while one is given.
- **`tks_harness_set_reader`** gives the native harness the host's reader: `model`, `read` (`{ mimeType, bytes,
  instruction }` to `{ text }` or `{ unavailable }`) and `free` (`docs/native-interface.md`, The image reader).

## TheKrystalShip.Harness 10.12.0, Harness.Native 8.12.0: the app's own jobs

- **`NativeOpen.jobs`**: the app names the jobs it fills itself, outside the harness (its own speech recognition and
  voice), as `ModelJobStatus` it measured as it opened the harness; `models.list` reports them in place of the harness's
  own (`HostJobs`), so the list is the one account of what fills each job wherever the harness runs.

## TheKrystalShip.Harness 10.11.0, Harness.Native 8.11.0, Agent.Contracts 8.6.0: the models' jobs

- **`GET /models` and the native `models.list`** answer the jobs the assistant's models do (`ModelJobs`: language,
  embedding, image reader, image generator, speech recognition, voice, music generator) and what fills each
  (`ModelJobCatalog`): the language model's provider, the host's embedder, the language model as the image reader,
  `tks-vision`, `tks-voice`, or `none`; with the model's id where the plugin names one, and whether the job can be done
  now, as last measured and absent until measured. `ModelJobStatus`, `ModelJobList`, `ModelPlugins` and
  `HarnessRoutes.Models` are new in the contract.
- **`Models:<job>:Plugin`** holds an operator's choice of plugin in place: each job has one plugin in this harness, so
  naming it is accepted and naming another refuses to start.

## TheKrystalShip.Harness 10.10.0, Harness.Native 8.10.0, Llm 25.0.0: the memory is found by meaning beside its words

- **The reminder's matches and `recall` find entries by meaning** (`MemorySearch`): where the host gives an embedder
  (`ITextEmbedder`), the message is embedded and compared with each entry's vector, and the entries with a cosine of at
  least `Harness:MemoryMatchFloor` (0.70, EmbeddingGemma 2's) join the full-text matches, merged by reciprocal rank. An
  entry found by meaning alone shows the head of its text. A host with no embedder finds the memory by its words, as
  before.
- **The memory keeps each entry's vectors** (`memory_vectors`; `IMemoryStore.VectorsAsync` and `SetVectorAsync`, which every store implements, hence Llm 25), one per
  embedding model, with the hash of the text embedded; forgetting an entry or making it private removes them.
- **`memories.embed`** (`LocalHarness.EmbedMemoriesAsync`) embeds the entries with no vector of what they say now, a
  limit at a time, and counts those that wait (limit 0); the host calls it when its embedder is free.
- **`tks_harness_set_embedder`** gives the native harness the host's embedder: `model`, `embed` (`{ kind, text, title }` to
  `{ model, vector }` or `{ unavailable }`) and `free` (`docs/native-interface.md`, The embedder).
- Measured once on Pocket's suite (cases version 4) with EmbeddingGemma 2's text build: 152 of 234 against 152; the five
  memory cases that failed with words alone pass (the Wi-Fi, the windscreen, the Spanish locker, the ITV booking asked
  in English, the expired booking), and the requests that need no memory get no match.

## TheKrystalShip.Harness 10.9.0, Harness.Native 8.9.0: the saved entries that share words with a message stand beside it

- **The turn's reminder lists the saved entries that share words with the message** (`MemoryMatches`), found by the
  harness on every message so the model reads them without choosing to call `recall`: the message's content words (its
  English, Spanish and Catalan function words and its bare numbers left out, accents folded) searched in the memory's
  full text, the lines `<memory>` already shows set aside, at most `Harness:MemoryMatchLimit` (3) best first, each as
  `recall` lists it with its key, title, day, expired or private mark and the excerpt that matched; a private entry by
  its title alone. Nothing is added before the first message, and a message that shares no content word adds nothing.
- Measured once on Pocket's suite (cases version 4): 152 of 234 against 141; none of the 21 cases that moved holds a
  kept entry, so their prompts were unchanged. The memory cases did not move: the failing ones share no word with
  their entry, which the embedding of `kgsm-docs/plans/semantic-memory.md` is for.

## TheKrystalShip.Harness 10.8.0, Harness.Native 8.8.0: the web is the last place to look, and recall names itself

- **`web_search`'s description** keeps it to the world outside the person's own things (news, places, current
  versions, documentation) and never for what `<person>`, `<memory>`, `recall` or another tool holds; a result that does
  not answer is followed by the next page or a result's page, without the push to search again with other words.
- **A `recall` search** says to call `recall` again with an entry's key to see all of it, where it said to give a key
  to read one, which a small model took for the `read` file tool.
- Measured once each on Pocket's suite with Pocket's memory-first rules (cases version 4): 148 and then 141 of 234
  against 145, within noise; cases calling `recall` 7, 10, then 12; the boarding-pass gate answered from `recall`.

## TheKrystalShip.Harness 10.7.0, Harness.Native 8.7.0: the person and memory blocks say what their lines are

- **Each part of `<memory>` and `<person>` says what its lines are, where they came from and what to do with them**,
  naming `remember`, `forget` and `recall` as tools: a memory saved in an earlier conversation with the 'remember' tool,
  dated and newest first; things the person kept, each read with the 'recall' tool before saying the model does not know;
  what the person added about themselves, true and winning over a memory line. The closing line counts what is not
  listed, lines past the share and kept things alike.
- Measured once on Pocket's suite (cases version 4): 145 of 234 against 144, median turn 4.6 s either way; the memory
  cases did not move.

## TheKrystalShip.Harness 10.6.0, Harness.Native 8.6.0: `<memory>` names the kept entries it does not show

- **The block lists the titles of the entries found when needed** (`PersonKnowledge.PreambleAsync`): after the lines
  every turn reads, the summaries of the entries that are not `always`, hold and are not private, newest first under
  `Kept whole; recall reads what each holds:`, one `- <summary>` line each, as many as `MemoryIndexShare` still takes;
  a closing line counts the rest (`- <n> more saved entries are not shown; recall finds them.`, singular for one).
  A private entry and an expired one stay out of it. The cost is the 12-token header plus each title and its bullet:
  39 tokens for three shared entries where the count line was 15.
- **Measured on Pocket's suite** (Gemma 4 E2B, cases version 4, the 8K window): on the seven `recall-*` cases plus
  nine neighbours, three runs each, `recall` is called on 6 of the 21 recall-case runs (0 before) and the boarding
  pass's gate is answered on all three (0 before); the locker asked in Spanish calls `recall` but the full-text search
  finds no English entry from Spanish words; the paraphrased, expired and other cross-language cases still search the
  web or the calendar; the two cases needing no memory stay right. The full suite passes 144 of 234 against 149, turn
  median 4.6 s and p90 7.6 s against 4.5 and 7.4; of the 15 verdicts that moved, the gate is the only one whose prompt
  changed, the other 14 having byte-identical requests, so they are run-to-run noise.
- **Measured and not taken:** the same titles as a `; `-joined closing line (`Kept, not shown: …`) and as bullets
  with `(not shown: recall reads it)` (the latter as good, 13 more tokens for three); listing private titles marked
  `(private)` (the passport case passed 3/3, but a private entry is never in `<memory>`); expired ones with their
  end day (no change); `recall`'s description naming the person's bookings, tickets, codes and documents and "before
  searching the web, reading the screen or saying you do not have it" (+30 tokens: recall on 3 of 21, none passing,
  and the arithmetic and address cases broke) and a narrower wording of it (no gain); `recall`'s results reading a
  single match or a match whose title the words are whole, and listing the unmatched entries' titles or keys after a
  search (no gain; given a key, E2B called `read` on it as a path).

## TheKrystalShip.Harness 10.5.0, Harness.Native 8.5.0, Llm 24.4.0, Agent.Contracts 8.5.0: a reading that finds a day proposes it, and a reminder

- **The reading asks for the day the pictures are about** (`MemoryReading.RequestOn`): after the transcription and the
  `It is:` line, a last line `Day: yyyy-mm-dd` when the picture writes the date of something that happens (a flight, a
  booking, an appointment, a ticket's end), with today in the person's zone giving a yearless date its year. The line is
  parsed strictly (`yyyy-MM-dd`; anything else is dropped) and taken off the body. A day before today, or the entry's
  `until` already, proposes nothing; otherwise it stands as `MemoryRecord.ProposedDay` / `MemoryEntry.proposedDay`.
- **Measured on Gemma 4 E2B on the GPU** (LiteRT-LM, greedy, the fifteen pictures of the earlier reading measurement:
  seven English fixtures, four Spanish phone screenshots with ground truth, four harder ones). The `It is:` line came on
  13 of 15 pictures (14 before), the one lost on the IDE screenshot whose transcription is a repetition loop in every
  configuration, which ran to the output cap this time; facts kept 80 of 86 (81 before, the same picture). `Day:` was
  right on the boarding pass (2026-12-14) and the hotel booking (its arrival, 2026-12-20, from a date with no year),
  wrote the receipt's purchase date (2026-12-03, past, so it proposes nothing), and wrote no date on the other twelve
  (an empty `Day:` on four, dropped). Two other wordings were measured and not taken: "names a day something happens"
  read a chat's "tonight" as today on three pictures, and "taking the year from today" gave the receipt today's date.
- **Answering the proposal** (`POST /people/{subject}/memories/{key}/proposal` with `{ accept }`, `MemoryProposalAnswer`;
  native `memories.proposal`, `AnswerMemoryProposalCall`; `MemoryProposals`): accepted, the entry's `until` is the day
  and a notice of the new kind `reminder` (`NoticeKinds.Reminder`, `Notice.reminder` = `MemoryReminder { key, summary,
  day }`) falls due at 18:00 the day before in the person's zone, at once when that has passed, none when the day has;
  declined, the entry stays as it was. Either clears the proposal; with none standing the answer is `400`. A reminder is
  a notice like any other, told by the deliverer and recorded told, and runs no model; the front leaves it, a kind it
  does not tell. Accepting a day again replaces the entry's untold reminder, and forgetting the entry settles it
  (`ForgettingMemoryStore`, `NoticeBook.SettleReminders`).

## TheKrystalShip.Harness 10.4.0, Harness.Native 8.4.0, Llm 24.3.0, Agent.Contracts 8.4.0: private memory entries

- **A memory entry may be private** (`MemoryWrite.private`, `MemoryEntry.private`, `MemoryRecord.Private`): its summary
  in clear, its text and files sealed by the host with a key the harness never holds. A private write carries
  `sealedBody` and `sealedFiles` (`MemorySealedFile`); absent, they keep what the entry has sealed. Its write erases
  every earlier text of the key from the store's log, and the `recall` results that showed it in clear are rewritten
  ("…has since made it private."). It is never `always`, has no hash, and waits on no reading (`memories.read` refuses
  it). A write without `private` opens it again.
- **It is found by its summary alone**: out of `<memory>`, indexed without its body, listed by `recall` as private.
- **`recall` of its key asks the host to open it**: a `memory.open` frame (`MemoryOpenFrame`) on the turn's stream,
  answered in process with `memories.open` (`MemoryOpening`: the text and pictures in clear, or `refused` `declined` or
  `away`). Opened, the result shows it for the turn and the turn's later pages read it without asking again; closed,
  the result says why, and a declined entry is not asked again in the turn. Nothing opened is written back. The memory
  review takes no line from an opened private entry's result.
- **The native interface** adds `memories.sealed` (a private entry's sealed text and files, for the app to open) and
  `memories.open`, and opens with `Harness:PrivateMemory` on. **The hosted harness refuses a private write** with
  `400 bad-request`: a key the server held would protect nothing from the server.
- **A document whose text the body already holds adds it no second time**, so a private entry written in clear again,
  with its text and its PDF, keeps one copy of the PDF's text.

## TheKrystalShip.Harness 10.3.0, Harness.Native 8.3.0, Llm 24.2.0, Agent.Contracts 8.3.0: what was read stays on the device, and PDFs are read

- **A conversation that has read a memory entry whole asks before the web** (`MemoryReads`, `AgentToolDispatcher`):
  once a `recall` result opened an entry (`RecallTool.ReadWhole`, its `key <key>: ` mark), in the running turn, a
  resumed one's rounds or any turn the conversation's history records, every `web_search` and `webfetch` call is run
  as a call of the turn that first puts a `web_search` or `webfetch` ask through the permission engine, its pattern
  the query or the address and its title showing it. `always` follows the engine's rules: it saves an allow rule for
  that exact query or address, under the person and agent. The tool list is unchanged, so the conversation's prefix
  stays the same. The recorded history is read only when a web tool is called.
- **A PDF is an attachment of its own kind, `document`** (`TurnAttachment.Document`, `DocumentText`), decided by its
  bytes and taken up to `maxImageBytes`; a damaged or password-locked one is refused. Its text is read with PdfPig
  0.1.15 (`ContentOrderTextExtractor`, one line per row), which publishes without an IL or ILC warning; it adds about
  7 MB to the harness's binary.
  - In a message it reads as a text file does, a fenced block under its name with a `--- Page <n> ---` line over each
    page, its first pages while they fit in what the text files leave of `maxTextTokens`, and a line saying how many of
    how many when not all fit. The count is kept on the turn's record (`TurnAttachment.Pages`), so a replay shows the
    same pages. A scan is named as one the model cannot read. The `/conversation/attachments` mount holds all of a
    document's text.
  - In memory, a write that keeps a document puts its text, page by page, into the body after the body it gave. A scan
    keeps its file with nothing added.
  - `AttachmentLimits` gains `documentTypes` and `maxDocumentBytes`.

## TheKrystalShip.Harness 10.2.0, Harness.Native 8.2.0, Llm 24.1.0, Agent.Contracts 8.2.0: a shared picture is read into its entry

- **`POST /people/{subject}/memories/{key}/read`** and the native `memories.read` (`MemoryReading`): one request of the
  agent's model with the entry's pictures and no tools, never written to a conversation, transcribes their text into
  the body and makes the line marked `It is:` the summary. `MemoryRecord.ReadAt` and `MemoryEntry.Read` say whether it
  has run. The hash stays that of what was shared.
- Measured on Gemma 4 E2B on the GPU over the vision fixtures: the marked line on 14 of 15 pictures, every fact on the
  phone-sized pictures but one, accents kept, about 1.4 s a picture; a desktop console of small text loops to the
  output cap, as it did before.

## TheKrystalShip.Harness 10.1.1, Harness.Native 8.1.1: a picture is uploaded whatever the model reads

- **An upload takes a picture whether or not the model reads pictures**, so a memory entry keeps a picture shared on a
  phone whose model reads none. A turn that names a picture is still refused then (`AttachmentAdmission`), as before
  the upload: the refusal moved to where the picture would be read.

## TheKrystalShip.Harness 10.1.0, Harness.Native 8.1.0, Llm 24.0.0, Agent 11.0.1, Agent.Contracts 8.1.0: memory keeps files, finds what was shared before, and forgetting reaches the conversations

Breaking for anything that implements `IMemoryStore` or `IConversationStore`.

- **Files on an entry** (`MemoryFile`, `MemoryFileInfo`, `MemoryWrite.Attachments`, `MemoryEntry.Files`): a write names
  the person's own uploads, whose bytes are kept with the entry in the store's `memory_files` table; a write that names
  none keeps the files it had. `GET /people/{subject}/memories/{key}/files/{fileId}` and the native `memories.file`
  read one (`IMemoryStore.WriteWithFilesAsync`, `ReadFileAsync`).
- **`recall` with a key shows the entry's pictures** to the model for the rest of the turn, as `view_image` does, or
  says how many it holds when the model reads none.
- **The same thing shared again moves its entry up** instead of keeping it twice: a write under a new key whose body
  and files hash as an entry's (`MemoryRecord.Hash`, SHA-256) rewrites that entry, dated now. A bare line has no hash.
- **Forgetting reaches the conversations** (`ForgettingMemoryStore`, `IConversationStore.RedactResultsAsync`): every
  `recall` result that showed a forgotten entry, found by its `key <key>: ` mark in the person's conversations under the
  agent, reads that a memory entry stood there; its files are deleted with it.

## TheKrystalShip.Harness 10.0.0, Harness.Native 8.0.0, Llm 23.0.0, Agent 11.0.0, Agent.Contracts 8.0.0, Assistant.Front 1.5.1: memory holds what the person hands over, and `recall` finds it

Breaking for anything that reads the memory's limits, writes past them, or implements `IMemoryStore`.

- **`recall`** is a base tool offered on every turn (`RecallTool`, `BaseTools.Recall`, reserved). Words search every
  entry of the person and agent, those the block shows and those it does not, and answer the best matches with their
  keys, those that hold before those expired; an entry's key reads that entry whole, from `offset`, a
  `Harness:RecallShare` of the window at a time (8% by default). Its description keeps it from what `<person>` or
  `<memory>` holds; a result closes with `<person>` winning over an entry that disagrees, and a search that finds
  nothing points back to `<person>`, `<memory>` and the other tools. Measured on Pocket's suite: 146 of 225 against
  139, within the suite's noise, the median turn 4.6 s against 4.3 s. On the hosted suites, once each before and
  after: KGSM 50 and 48 of 52, Cinema 17 and 18 of 18, Galley 31 and 29 of 33, no changed verdict caused by `recall`,
  and about 150 prompt tokens more a turn.
- **An entry has `until` and `always`** (`MemoryRecord`, `MemoryEntry`, `MemoryWrite`). Past `until` it is expired:
  kept, out of the block, marked `EXPIRED` in `recall`. An entry that is not `always` is found by `recall` and never
  listed in the block; a write that leaves `always` out, and every line `remember` saves, is one every turn reads.
- **The block lists the current always entries** within `Harness:MemoryIndexShare` and closes with how many more are
  saved and that `recall` finds them.
- **Nothing caps the memory.** `Memory:MaxPerOwner` and `Memory:MaxBodyLength` are gone, with `MemoryLimits.MaxPerPerson`,
  `MemoryLimits.MaxBodyLength` and the `memory-full` error; `remember` drops no line to make room.
- **Forgetting erases.** `IMemoryStore.ForgetAsync` blanks every payload the key was written with and appends the
  tombstone, so the log keeps only that the key was forgotten. `forget` takes an entry's key as well as words, and
  lists at most ten lines when its words match none or several: the nearest, else the newest.
- **The store searches** (`IMemoryStore.SearchAsync`, `MemoryMatch`): an FTS5 index, `unicode61` with accents folded
  and each word of a query matched as a prefix, kept with the log in one transaction. `SqliteMemoryStore` no longer
  takes `MemoryOptions`. The store file's schema is version 4: a version 3 or 2 file is indexed (and first moved to
  per-agent memory) when it is opened, every line that stood becoming an entry every turn reads.

## TheKrystalShip.Harness 9.0.1, Harness.Native 7.0.1, Llm 22.1.0: a near-miss property runs, and a closing answer is text

- **An argument named as a declared property but for case, `_`, `-` or a plural `s` is that property**
  (`ToolSchemaValidator`): `make_plan` with `time` is `times`, its one value made the list the property takes. A name
  that matches several properties, or whose property was sent as well, is refused as before.
- **A request with its tools off bars the tokens that open a call** (`DialectSettings.BarredTokensWithoutTools`;
  Gemma 4's `<|tool_call>` on llama.cpp), through logit bias, so the answer the loop guard asks for is text. llama.cpp
  parses no call on such a request, and a call the model wrote anyway reached the person as its markup.

## TheKrystalShip.Harness 9.0.0, Harness.Native 7.0.0, Llm 22.0.0, Agent 10.0.0, Agent.Contracts 7.0.0, Agent.Mcp 2.0.0: the base tools take the standard names and shapes

Breaking for anything that names a base tool or one of the removed parameters: a profile's permission rules, a suite
case, an agent's storage tool, a product's prompt or skill text.

- **Renamed** (constants, `ReservedToolNames`, and every text the model reads): `fetch_url` is `webfetch`,
  `ask_question` is `question`, `use_skill` is `skill`, and `schedule_create`, `schedule_list`, `schedule_remove` are
  `cron_create`, `cron_list`, `cron_delete` (`ScheduleTools.Delete`, `DeleteDefinition`). The skill `cron` and the event
  tools keep their names. A rule written as `schedule_*` matches nothing; `cron_*` matches the cron tools.
- **`tool_search` is the one lookup**, as Claude Code's ToolSearch: `query` holds deferred tools' names (with or without
  `select:`), or words, and the result is each matching tool's full definition, then the line naming what it brought in;
  bridged, how to call them with `tool_call`. `tool_describe` is gone, and `DeferredTools.DescribedIn` reads what a
  search brought in from that line. `Harness:ToolSearchResults` is 5 and the result reads up to 12,000 characters.
- **`grep`** takes `pattern`, `path`, `include`, `ignore_case`, `context`, `before_context`, `after_context`, `count`
  and `files_with_matches`; `invert_match` and `max_count` are gone, from the tool, `GrepQuery` (Llm) and
  `FilesGrepRequest` (Agent.Contracts) alike. Its description is one line.
- **`subagent`** takes `description`, `prompt` and `sessionID`; the one-value `agent` is gone.
- **`remember` and `forget` keep one definition** for turns and the memory review, so the review reuses the turn's
  prefix; their optional `quote` is described in one short line, and the review alone requires it.
- **`cron_create` takes one `when`**: `in 30m`, `at 08:00` or `at 2026-12-05 09:00`, `every 15m` with an optional
  `at`/`from` first time (`every 1d at 08:00`), or a five-field cron, each parsed as the four parameters it replaces
  were. `title`, `prompt`, `if` and `until` are as they were; a `when` of no form says the forms.
- **Descriptions lead with what the tool does.** No "Fails..." opening (the failed call's result says why), no
  configured limit that does not change what the model writes (fetch size, search page and snippet size, the picture
  prompt's length, grep's match cap), and a rule in one home: the base prompts say when to ask a question, load a skill
  or remember; the tools say how. The base prompts' memory lines name `forget` for a line that is wrong, and no key.
  `tool_call`'s description says what to write. Before and after, with the event tools and the picture tools: 8,411
  description characters and 9,365 schema characters, then 6,268 and 8,254.

## TheKrystalShip.Harness 8.10.0, Harness.Native 6.10.0, Llm 21.1.0: nothing the model reads from the harness names a product

- The schedule and event tools' examples are a product-neutral export and build, and what a run's tools ask reaches the
  person as a notification. The compaction prompt lists records as named items, documents and files; the memory
  review's examples of what a tool measured are a count, a status and a version. Gemma 4 E2B's base prompt is an
  assistant on the person's own device; a host says what the device is in its own profile.

## TheKrystalShip.Harness 8.9.0, Harness.Native 6.9.0, Agent 9.5.0, Agent.Contracts 6.4.0, Agent.Mcp 1.3.0: the harness's scheduling tools behind its skill `cron`

- **`cron`, the harness's own skill** (`HarnessSkills`), offered to every profile beside its skills and listed in the
  skills catalog and `use_skill`'s names. Its tools are `schedule_create`, `schedule_list` and `schedule_remove` and,
  for an agent that offers event types, `event_subscribe`, `event_list` and `event_remove`. Its description says it is
  the assistant's own scheduled jobs and the events it watches; its instructions give one line per tool.
- **Its tools are deferred, as an agent's deferred tools are.** They count toward `Llm:Tools:DeclareDeferredShare`
  (`PromptComposer.DeferredTokens`), stay declared in their place while the deferred tools fit it, and are bridged with
  the agent's past it (`ComposedPrompt.Bridged`, `cron`'s first). A first call before the conversation brought the tool
  in is refused naming `cron`, the harness's own tools now refused before they run like an agent's
  (`AgentToolDispatcher`); `tool_search` and `tool_describe` find them, and `tool_call` given `cron` answers with its
  tools. A profile has `tool_search`, `tool_describe` and `use_skill` whenever it has `cron`.
- **A tool the profile's rules deny over every pattern is not one of `cron`'s,** and a profile that denies them all has
  no `cron`.
- **`cron` is a reserved skill name** (`ReservedSkillNames`, Agent.Contracts): `ProfileValidator` refuses an agent's
  skill of that name, and Agent.Mcp's generator fails the build of a `SKILL.md` in a `cron` directory (`TKSMT011`).
- **The default share is 0.12** (`ToolOptions`). The schedule tools' declarations take 998 tokens and, with KGSM's one
  event type, the six tools take 1,655, which brings KGSM's deferred tools to 3,629 tokens, 0.104 of a 34,816-token
  slot: declared, as Cinema's (0.045) and Galley's (0.037) are; Pocket's take 0.178 of a 16K window and 0.356 of an 8K
  one, bridged.

## TheKrystalShip.Harness 8.8.0, Harness.Native 6.8.0, Llm 21.0.0, Agent 9.4.0, Agent.Contracts 6.3.0, Agent.Mcp 1.2.0: deferred tools follow the window

- **The window rule** (`kgsm-docs/decisions/0155`). A profile's deferred tools are declared on every request while
  their declarations fit `Llm:Tools:DeclareDeferredShare` of the model's window (`ToolOptions`, default 0.10), estimated
  from their characters at `Llm:Context:CharsPerToken`; past it they are left out of every request and reached through
  `tool_call`. The composer decides from the declarations and the window alone (`PromptComposer.DeferredTokens`,
  `DeclaresDeferred`), a registered profile keeps its prefix by window (`ProfilePrompt`), and a turn reads it on the
  window the backend reports, so a window that moves the tools across the share composes the prefix again.
  `ComposedPrompt.Bridged` holds the tools left out. Measured at the default: KGSM's deferred tools take about 0.057 of
  a 34,816-token slot, Cinema's 0.016 and Galley's 0.008, all declared; Pocket's take 0.117 of a 16K window and 0.235
  of an 8K one, both bridged.
- **`tool_call(name, arguments)`** (`ToolBridge`), offered only when deferred tools are left out. `arguments` is a
  string holding the tool's arguments as a JSON object, or the bare value of a tool's one parameter, since LiteRT-LM's
  constrained decoding allows a free-form object only as `{}`. The loop unwraps the call before anything reads it
  (`ToolCallRepair.Prepare`): the tool's events, its dispatch, the permission it asks, the loop guard and the recorded
  call carry the tool's own name and parsed arguments, coerced and validated against its schema, so an agent or
  in-process host needs no change. The model reads back the `tool_call` it wrote, in the turn and on replay
  (`RecordedToolCall.Bridge`). A tool the bridge calls may also be called by its own name.
- **`use_skill` past the share** lists each of the skill's deferred tools whole, name, description and parameters, and
  says how to call them with `tool_call`; `tool_describe` and `tool_search` say the same. A tool not brought in is
  refused naming the skill to load, as a declared one is.
- **The bridge's guards.** A skill's name given as a tool's is answered with the skill's tools and how to call them
  (`DeferredTools.BridgeAnswer`); a call nested in another's arguments is unwrapped and runs; arguments that cannot be
  read are answered as an unreadable call, naming the tool; a bridge call refused before it ran counts as a change
  tried when its tool, or a tool of the skill it named, makes changes, so the unmade-change check holds a reply that
  claims it.
- **`tool_call` is a reserved name** (`ReservedToolNames`): the harness refuses an agent's tool of that name, and
  Agent.Mcp's generator fails the build of one.
- **A skill loaded again names its tools** (`SkillTools`, `DeferredTools.ForSkillAgain`). The stub of a skill already
  loaded carries the skill's tools in `<skill_tools>`: their names, callable now, and past the share each deferred one
  whole with how to call it through `tool_call`. On Pocket's behaviour suite Gemma 4 E2B loaded the same skill seven
  times in a row, each time reading only that it was loaded, and the turn ended on no answer.
- **Nothing written after tool results is asked for twice** (`LlmAgent`). The first ask keeps the tools; a turn that
  writes nothing again, right away or after the calls the first ask drew, is asked once more with `tool_choice: none`.
  On the suite the one ask drew a spurious call (`remember`, `system_action back`) and the empty step after it ended
  correct turns (`set_alarm` with the right arguments) on the stock reply.
- **A turn that made a change and wrote nothing says so** (`LlmAgent:EmptyAfterChangeReply`): when a `write` or
  `reversible` call of the turn succeeded, the empty-turn reply points at the calls shown instead of asking the person
  to ask again, which would make the change twice. `LlmAgent:EmptyReplyReply` stays the reply of a turn that changed
  nothing.
- **`Harness:FixedTime`** (`FixedClock`): an ISO-8601 instant with its offset that every clock of the harness reads as
  now, registered as the harness's one `TimeProvider`; the memory tool of a turn reads it too. It stands still, so a
  behaviour suite's turns read the same time and date on every run, which the system's time made differ from the world
  the suite scripts; waits and timers run on the system's time, so none hangs, and a schedule due after the instant does
  not come due under it.

## TheKrystalShip.Harness 8.7.1, Harness.Native 6.7.1, Llm 20.1.0: a near-miss choice runs, and an invalid repeat ends

- **A choice written with another case, or `_` or a space where it has `-`, is that choice** (`ToolSchemaValidator`):
  `use_skill` with `new_server` loads `new-server`. A value that names several choices, or none, is refused as before.
- **The loop guard counts a call refused for its input as a failure,** so the same invalid call made round after round
  reaches the guard's bound and the turn closes on the model's answer.

## TheKrystalShip.Harness 8.7.0, Harness.Native 6.7.0, Llm 20.0.0, Agent.Contracts 6.2.0, Assistant.Front 1.5.0: a conversation read ahead of the person's message

- **Conversation warm-up.** `POST /people/{subject}/conversations/{id}/warm` and the native `conversations.warm` have the
  backend read the request the conversation's next turn opens with (`ConversationWarmer`, from the request
  `context.breakdown` reads, with the reasoning choice a turn takes), so at send only the new message is read. An id
  with no history, or an empty one natively, reads a new conversation's opening. The harness warms a conversation by
  itself once a turn the person started has ended with its memory review (`TurnManager.Settled`). The setting is
  `Llm:Scheduler:WarmConversations`, off by default; the answer is `ConversationWarming { warming }`.
- **`IBackendScheduler.WarmConversationAsync`** sends the request, a placeholder user message and a one-token cap on the
  family's slot. It never stands ahead of a request: it waits for a busy slot only while no request waits there, and a
  request that comes for the slot drops it (`Waiter.Standby`). It is not remembered for a restart.
  `LlmRequestOptions.WarmsConversation` marks it.
- **LiteRT-LM.** A conversation warm-up opens the engine's conversation with its history and `prefill` set
  (`LiteRtLmConversation.Prefill`), so the host reads it as it opens, unless the open conversation already goes on to it;
  the placeholder is not sent. The native `open` request carries `prefill`.
- **The front** relays `POST /conversations/{id}/warm`.

## TheKrystalShip.Harness 8.6.0, Harness.Native 6.6.0, Llm 19.0.0, Agent 9.3.0, Agent.Contracts 6.1.0, Agent.Mcp 1.1.0: the standard file tools

- **`read`, `write`, `edit`, `grep` and `glob`** (`TheKrystalShip.Llm.Files.FileTools`) in the shapes the open harnesses
  share: `read` answers `<path> (lines a-b of n)` and numbered lines inside the quoting of outside text, ending
  `[More lines: continue with offset=N]`, takes a negative offset from the end, and lists a folder; `grep` answers
  grep's `path:N:text`, `path-N-text` and `--`; `glob` one path per line, newest first, or `No files found`; `edit`
  replaces `old_string` where it appears exactly once, or everywhere with `replace_all`, and says how many times a
  duplicate appears. One formatter writes every answer (`FileShape`), and a mount's notes follow it.
- **The file space.** A path resolves to the mount with the longest matching prefix (`IFileMount`); `/` lists the
  mounts and a path outside every one fails naming them. The harness mounts the person's attachments
  (`/conversation/attachments`), the conversation's tool results whole by call id (`/conversation/results`, answered by
  the loop), and the agent's skills (`/skills/<skill>/SKILL.md` and its reference files); `TextMount` is a read-only
  mount over text the process holds. A host supplies its mounts on the turn (`AgentTurn.Files`, `IFileToolHost`).
  `read`, `grep` and `glob` are offered to every agent, `write` and `edit` to one whose mount is writable.
- **`read_result` is removed** (`ReadResultTool`, and `ToolResultText.Page`): a cut result's marker and a cleared
  result's account name the result's path, `read on with read, path "/conversation/results/tc_0", offset N`.
- **An agent's files.** `AgentMcpOptions.AddAgentFiles<T>(mount, writable, description)` serves an `IAgentFiles`
  storage through five hidden tools (`files_read`, `files_content`, `files_write`, `files_glob`, `files_grep`) and
  declares the mount in the definition (`AgentSettings.Mount`). Their bodies are records of `Agent.Contracts`
  (`FilesReadRequest` and the rest, each answer with `notes`), and `PluginProfile.Mount` carries the mount, which the
  harness reads from the definition and refuses under `/conversation` or `/skills`. The harness calls the storage as
  the person within the model's call; a change reads the file and its version, asks through the permission engine
  with the diff (permission `write` or `edit`), writes with the version read, says the file changed when it did, and
  keeps the change with its undo, `files_write` of the earlier text. A conversation offers "Write files" and "Edit
  files" among its rules for a writable mount.
- **`read`, `write`, `edit`, `grep` and `glob` are reserved tool names**; `read_result` is not.
- **The unmade-change check** applies to an agent whose mount is writable (`ProfileReplyReview`).

## TheKrystalShip.Harness 8.5.0, Harness.Native 6.5.0, Llm 18.0.0, Agent.Contracts 6.0.0: a conversation's requests extend each other

- **Every tool is declared from a conversation's first request**, the deferred ones included, and the declared tools
  never change within it. The first call of a deferred tool a skill lists, before the skill, `tool_search` or
  `tool_describe` brought it in, is refused once at dispatch (`DeferredTools.Refusal`), naming the skills; the refusal
  brings the tool in, and a later turn reads that from its result. A deferred tool no skill lists runs like any other. `AgentTurn.ExtraTools` is gone, and so is the `deferred-tools` line of
  the context breakdown (`ContextLineKeys.DeferredTools`): the deferred tools count under `product-tools`.
- **A turn records the reminder it was sent with** (`ConversationTurnRecord.Reminder`), and the history replays the
  person's prompt with it (`ModelContextProjection.WithReminder`). The LiteRT-LM client compares what the engine holds
  with the history exactly.
- **The behavioural suite runner** no longer checks how an on-demand tool was reached: the harness decides it.

## TheKrystalShip.Harness 8.4.0, Harness.Native 6.4.0, Llm 17.1.0, Agent 9.2.0: what Gemma reads of its own turn, and of a no

- **A replayed turn keeps each model response with its own calls** (`RecordedToolCall.Round`, written with every call
  and filled from a turn's steps when it is read). A later turn read every earlier round as one response making all
  of its calls at once, each before the results it was made from.
- **A rejection reads "The person said no to this call"**, with what the person wrote and, then, "Do not make the same
  call again unless they ask for it". The same call made again in that turn is not put to the person
  (`PermissionRules.RejectedAgain`): it is refused and the model answers with its tools disabled (`ToolOutput.Closes`).
- **The loop guard** does not count a call the person said no to as a failure, writes its warnings as plain notes
  without its codes, gives one note a result at most, and leaves a poller's unchanged answers unwarned. On a turn a
  person follows, an identical call that failed, or answered the same, as often as the hard stop's bound is not run
  again: its result says so and the model answers with its tools disabled (`LoopAction.Close`). The same-tool warning
  says to read the error, change the call and say why when it cannot be done.
- **The unmade-change check** (`ReplyChecks.UnmadeChange`, `UnmadeChangeClaim`), first of the reply checks for an
  agent with a `write` or `reversible` tool: a reply that says a change was made on a turn whose every such call failed
  or was refused is sent back once, then corrected. `MeasuringToolDispatcher` takes which tools make changes and
  `MeasuredValues` counts the changes tried and made.
- **`tool_search` makes what it finds callable** from the next request, as a skill's tools are, and its result says
  so; later turns read the offer from its result.
- **`use_skill` names the agent's skills** as the values `name` takes (`SkillTools.DefinitionFor`).
- **The steering note** says how a message the person writes during a turn arrives, in the base prompt's words.

## TheKrystalShip.Harness 8.3.0, Harness.Native 6.3.0, Llm 17.0.0: the context counts what the on-device engine holds

- **`TokenCountBasis`** on `TokenCountRequest` (`Replayed`, the default, `Held`, `Sent`). `Held` asks a backend that keeps
  the conversation for what it holds when it holds the one the request replays; any other backend counts the request.
  `Sent` asks for the request just sent as the backend read it. The context breakdown asks for `Held`; the agent's drift
  check asks for `Sent` on every request, so no request is exempt any more.
- **`LiteRtLmHeld`**: the client records the messages the engine holds as they were sent (a person's message with its
  reminder, a reply as the model wrote it) and, per send, the engine's own count of what it held when the answer began and
  of what it decoded. `LiteRtLmTokenCounter` counts the held conversation from that account: the total is the engine's
  `getTokenCount()` (`LiteRtLmReading.HeldTokens` must equal the recorded total, or the request is counted replayed), a
  message's line is the growth between two sends, a reply's is the tokens decoded, and the conversation's opening is
  rendered and counted as a request is and must equal what the engine held at its first answer. The results sent as one
  message are split by rendering, the first taking the remainder. A conversation the engine does not hold (a new chat, a
  compacted history, a reopened engine, another system instruction or tools) counts the request the next turn opens
  with. For a request that went on from the held conversation, `Sent` is what the engine held before plus the tokenized
  `prefill` of the message, which meets the engine's report exactly (measured on Gemma 4 E2B: 55 and 39 tokens).
- **`LiteRtLmChunk`** gains `Prefill` and `Reopened`, and **`LiteRtLmReading`** gains `HeldTokens`, all optional JSON members
  (`docs/native-interface.md`); the bridge's function table is unchanged. **`LlmUsage.Verbatim` is removed**: no request
  is skipped by the drift check.
- A model message the engine decoded with neither text nor calls keeps its decoded tokens on the message it answered.
## TheKrystalShip.Harness 8.2.0, Harness.Native 6.2.0, Llm 16.2.0: Gemma 4 12B writes its tool schemas natively

- **The gemma4 `12b` variant selects the `gemma4-native` schema projection on llama.cpp.** Measured with the behavioural
  suites, three runs of each across KGSM, Cinema and Galley: 251 of 306 cases with it, 246 of 306 without. The `e2b`
  variant keeps `passthrough`; a host names either with `Llm:Profile:LlamaCpp:SchemaProjection`.
- **The built-in schema projections are always known** to a `ModelProfileSource`, so a profile that names one resolves
  the same inside a host and in a source made outside one.

## TheKrystalShip.Harness 8.1.0, Harness.Native 6.1.0, Llm 16.1.0: schema projection, reasoning replay, the behavioural suite

- **`gemma4-native` schema projection** (`Gemma4NativeSchemaProjection`, registered beside `passthrough`). It writes a
  tool schema the way Gemma 4's template reads one: a type list becomes its one type plus `nullable`, an enum loses its
  null entry, `anyOf`/`oneOf` of one schema and null becomes that schema, nullable, and a non-null default, bounds,
  lengths, item counts, a pattern or a format become a sentence of the description. It restores the properties of a
  nullable object and the items of a nullable array, which the template drops. No profile selects it;
  `Llm:Profile:LlamaCpp:SchemaProjection=gemma4-native` does.
- **Reasoning replay within a turn** (`Dialect.ReasoningReplay`: `None` or `ReasoningContent`). The agent loop keeps each
  tool round's reasoning on that round's assistant message (`LlmMessage.Reasoning`) for the rest of the turn; nothing more
  is stored. Under `ReasoningContent`, with reasoning on, the llama.cpp builder sends it as `reasoning_content` on the
  tool-call messages after the person's last message. No profile selects it; `Llm:Profile:LlamaCpp:ReasoningReplay=
  ReasoningContent` does, and a backend that cannot send it reports it not in force.
- **The behavioural suite runner** (`tools/suite`, `tks-assistant-suite`): the harness in process with the llama.cpp
  backend, a fake identity provider, and one agent, a product's world server. It runs a product's case files, answers
  asks and questions as each case says, checks the calls, asks, changes and reply, asks the world server for the
  product's own checks, and writes a report. `tools/suite/sample` is the sample agent's world server and the runner's
  self-test. The contract between the runner and a world server: kgsm-docs `reference/assistant-behaviour-suite.md`.

## TheKrystalShip.Harness 8.0.0, Harness.Native 6.0.0, Llm 16.0.0, Agent.Contracts 5.1.0: model profiles

- **The model profile** (`Llm/Profiles`). `Llm:Family` and `Llm:Variant` declare the model the server runs, and
  `ModelProfileSource` resolves them once, at startup, into a `ModelProfile`: the base prompt, sampling (temperature,
  top-p, top-k) and a `Dialect` per backend (the schema projection, the template variable that switches reasoning, the
  tokens barred without reasoning, the probe markers that identify the family's template). Each value is the first set
  of `Llm:Profile` (the host's overrides), the variant, the family and the generic profile. The model's name is never
  read. An unregistered family or variant runs the generic profile and is a problem in the log and the status.
- **Registered families** (`ModelFamilies`): `gemma4` with `12b` and `e2b`, and `qwen3.5` with `9b`. Gemma 4 bars
  `<|channel>` on llama.cpp without reasoning and resolves to the bodies the harness sent before (recorded in
  `tests/Llm.Tests/wire/profile-*.json`). Qwen 3.5 samples at the publisher's instruct values (0.7, top-p 0.8, top-k 20),
  and its template accepts a system message only first, so its dialect sends a later one as a user message inside
  `<system-reminder>` (`Dialect.LaterSystemMessages`).
- **Base prompts are named for the exact model**: `base.gemma4-12b.md`, `base.gemma4-e2b.md`, `base.qwen3.5-9b.md` and
  `base.generic.md`, each named by its variant's registration.
- **Schema projections** (`ISchemaProjection`, registered by name; `passthrough` built in) take the place of
  `IToolSchemaSanitizer`. The profile's dialect names the one a backend writes schemas through.
- **`ModelIdentity`** checks the served model against the declaration. llama.cpp's `LlamaCppModelDetector` reads the
  model's file from `/props` and renders a probe through `/apply-template`, matched against each family's markers, at
  start and whenever the server serves another model (`BackendWatchWorker`). It reports `confirmed`, `mismatch`,
  `detected`, `unrecognised` or `unknown`, and each guard the backend cannot carry (`BackendMechanisms`). Detection
  never changes the profile in force.
- **`GET /status`**: `backend.profile` (`StatusModelProfile`) carries the profile, the declaration, the detection and
  what is not in force (Agent.Contracts 5.1.0, `docs/harness-openapi.json`).
- **Removed settings** (breaking): `Llm:Sampling`, `Llm:Temperature`, `Llm:LlamaCpp:ThinkingTemplateKwarg`,
  `Llm:LlamaCpp:TokensBarredWithoutThinking`, `Harness:BasePrompts` and `Harness:DefaultBasePrompt`. A host declares
  `Llm:Family` and `Llm:Variant` instead; without them the generic profile runs. Harness.Native takes them in its
  settings as any host does.
## TheKrystalShip.Harness 7.6.1, Harness.Native 5.0.1, Llm 15.1.1: a failed token count is never answered again

- **`TokenCountCache`** (`Llm/Context`): both token counters cache a count as the task that makes it, and a failed task
  leaves the cache through whoever awaits it, by key and task together, after the cache has stored it, or through a
  continuation when it fails with nobody awaiting it. A count that failed is then counted again, and a newer count stored
  under the same key stays.
- **`LlamaCppTokenCounterTests`** waits for the first request to reach the fake server rather than for a fixed delay.

## TheKrystalShip.Harness.Native 5.0.0, Llm 15.1.0: exact token counts for the on-device engine

- **`LiteRtLmTokenCounter`** counts a LiteRT-LM request exactly. The engine renders the prompt (`ILiteRtLmEngine.RenderAsync`:
  a scratch conversation opened the way the engine opens one from the request, rendered for its last message, closed again),
  and the model file's own tokenizer (`LiteRtLmTokenizer`, `SentencePieceEncoder`) counts the text, plus the start token the
  model declares (`SentencePieceEncoder.StartTokens`). No template is written in code. Messages, tools and system-prompt parts
  are prefix differences, as llama.cpp's counter does them, and parts that do not add up make the count unavailable; a
  tokenizer the encoder does not reproduce exactly (`TokenizerRefusal`) does too. Counts are cached under a hash of the
  rendered request and what the engine reads with. The `sp-encoder` tokenizers are part of this release.
- **`ILiteRtLmEngine.ReadAsync` and `RenderAsync`** (default members: an engine without them cannot be counted) with
  `LiteRtLmReading`, `LiteRtLmRenderRequest` and `LiteRtLmRendering` in `LiteRtLmJsonContext`. `LiteRtLmWire` is the one place
  the client and the counter build the engine's messages from a request.
- **`LlmUsage.Verbatim`**: LiteRT-LM reports false for a request it answered from a conversation it kept, which reads what it
  holds (an earlier message's reminder, no newline after a finished reply) and not the request replayed; the drift check skips
  such a request. A request the engine was opened from is compared as before.
- **Harness.Native's `EngineFunctions` gains `describe` and `render`** after `free` (breaking for a host: `docs/native-interface.md`).
- **`LlamaCppTokenCounter` logs a failure once under concurrent counts**: the failing flag flips atomically, so only the call
  that flips it logs and only the call that flips it back logs the recovery. The LiteRT-LM counter does the same.

## TheKrystalShip.Harness 7.6.0, Harness.Native 4.7.0, Front 1.4.1, Agent.Contracts 5.0.0, Llm 15.0.0: exact token counts

- **`ILlmTokenCounter`** (`Llm/Interfaces`): a backend that can tokenize its prompt counts a request exactly, as the
  model reads it. `CountAsync(TokenCountRequest)` answers a `TokenCount`: the `Total`, and, when `Itemized`, the tokens of
  each message (template wrapping included; the first also carries what the template writes around the whole prompt),
  of each tool definition, and of the system message's content cut at each `SystemPrefixes` offset. The parts add up
  to the total exactly. Null means the backend cannot count now, never a guess. Images are not counted; the caller adds
  what `ILlmImageInput` says one costs.
- **`LlamaCppTokenCounter`** counts through llama-server: `POST /apply-template` renders the prompt the chat template
  writes for the request `LlamaCppRequestBuilder` builds (messages, tools, reasoning variable), and `POST /tokenize`
  counts it. A message is the difference of two neighbouring prefixes; a tool is the first message rendered with and
  without it, one at a time; a part of the system prompt is a prefix of it, never a substring tokenized apart. Counts
  are cached under a hash of the prefix and the server's restart epoch, so a conversation that grew costs what is new.
  Parts that do not add up to the rendered prompt make the count unavailable. Ollama and the on-device engine register
  `NoTokenCounter` until they supply a counter of their own.
- **`ContextFitter` decides from the exact count** when the backend has a counter, counting the request's total once per
  fit and again after each round of clearing; `TokenCalibration` remains only for a backend without one. `ContextFitRequest`
  and `AgentRequestView` carry whether reasoning is on, which changes the rendered prompt. `ContextFitter` and `LlmAgent`
  take an `ILlmTokenCounter`.
- **Drift check.** After every model call the agent compares its count of the request just sent with the prompt tokens the
  backend reported and logs a warning with both figures when they differ.
- **`ContextBreakdown` is counted, not estimated.** `estimatedTokens` is `tokens` (absent when the count is unavailable),
  `freeTokens` is absent likewise, and `countAvailable` says whether the backend counted: when false there are no lines.
  The system prompt's parts, the base and product tools and every message are exact; the lines add up to `tokens`.

## TheKrystalShip.Harness 7.5.1, Harness.Native 4.6.1, Llm 14.2.0: the learned token ratio survives a restart

- **`TokenCalibration` keeps each family's characters-per-token ratio in the conversation database** (`ICalibrationStore`,
  `SqliteCalibrationStore`, table `token_calibration`) and reads it back on start, so the context fitter and the context
  breakdown no longer begin every process at the default ratio, a third above what the backend measures. A row carries
  the `Llm:Model` it was learned for; a different model starts at the default and its first save replaces the row. A ratio
  is written again only after it has moved by 1 percent. Hosted and native harnesses share the one path.

## TheKrystalShip.Harness 7.5.0, Harness.Native 4.6.0, Front 1.4.0, Agent.Contracts 4.5.0, Llm 14.1.0: what is in a conversation's context window, itemized

- **`GET /people/{subject}/conversations/{id}/context`** and the native call **`context.breakdown`** answer a `ContextBreakdown`:
  one line per `ContextLineKeys` key (system prompt, product instructions, base tools, product tools, deferred tools as a
  count, skills, memory, summary, messages, replies, tool calls and results, images), the window, the reply reserve, the free
  space, and the backend's last measured usage beside the estimate. Every line is an estimate from the calibrated ratio the
  context fitter uses, and the lines add up to the fitter's estimate of the same request. The front relays the route as
  `GET /conversations/{id}/context`.
- **The request is the one the model reads.** While a turn runs it is that turn's working request as of its latest model call,
  its tool results so far included (`ILlmAgent.Working`); otherwise it is the request the next turn would open with
  (`ILlmAgent.PreviewAsync`), which a conversation with no turns answers too.
- **`ComposedPrompt` carries the lengths of the system prompt's parts and how many tools are the harness's own**, so the
  breakdown never parses the joined prompt.

## TheKrystalShip.Harness 7.4.0, Agent.Contracts 4.4.0: `POST /speech/say` reads a reply as written

- **`SpeechSayRequest.Markdown`.** A line said with `markdown: true` is a reply as a person reads it: the harness reduces
  it to speech with the rules a spoken turn uses (`SpokenSentences.Whole`: markup and fenced code are not read, nothing is
  reworded) before saying it, and the character limit applies to what is left. A reply with nothing to read aloud is
  `400 bad-request`. Without the flag the text is said as it stands.

## TheKrystalShip.Harness 7.3.1, Harness.Native 4.5.1, Llm 14.0.1: a small model's two slips no longer cost the turn

- **`subagent` takes a `sessionID` that names no sub-agent as a new task**, as OpenCode's `task` tool takes an unknown
  `task_id`. A model that invents a resume id starts a child instead of getting a failure; an id that is another
  conversation's child is still refused.
- **A reply never carries the steering marker.** A reply's leading line that is the open marker, a bracketed lookalike or
  the close marker is dropped, and the start of a reply is held back while it could still become one, so the stream and the
  record show the same text.

## TheKrystalShip.Harness.Native 4.5.0: an app answers a wake's check

- **`checks.answer`** is the hosted work driver's `LocalHarness.CheckWorkAsync` in process. `work` already lists a schedule
  wake with its check (`tool`, `arguments`); the app runs that read tool itself, outside any turn and refusing any ask, and
  posts the result text (or an error). The harness matches the schedule's pattern and records `woke`, `skipped`, `ended` or
  `failed`, as on a host: the decision is the harness's one code, and only the call of the tool is the host's (MCP on a
  host, the app here). A wake that passes is listed again without its check and starts; one that does not leaves the inbox.

## TheKrystalShip.Harness.Native 4.4.0: an app drives the clocks, hears what changed, and reads its notices

- **`clock.tick`** is one round of what the hosted harness's `ScheduleClock` and `NoticeClock` do on a timer: it fires every
  due schedule as a queued wake (`ScheduleBook.FireDueAsync`, a schedule that fell due while nothing ran fires once, late) and
  says on the person's stream that each due notice is (`NoticeBook.PublishDue`), then answers `nextAt`, when the next schedule
  or notice falls due, or nothing. A phone that is frozen between uses arms one exact alarm for `nextAt` and ticks when it
  rings and when the app opens. `LocalHarness.TickClocksAsync` is the same round in process.
- **`signals.next`** is how the harness says what changed: `work.changed` (once per agent: read `work`), `clock.changed` (a
  schedule was made or removed, or a notice with a time ahead was made: tick again and re-arm the alarm) and `notice.due`
  (once per notice, with its kind, conversation and turn). Signals of a kind coalesce while unread, and a call waits up to
  `waitMs` when none is pending. `LocalHarness.NextSignalsAsync`.
- **`notices.list` and `notices.told`** are the hosted `GET /people/{subject}/notices` and `PUT .../notices/{id}/told`, with
  the same types.
- **The model's queue holds every turn that can be running.** The native harness raises `Llm:Scheduler:MaxQueuePerSlot` so
  a conversation's ten sub-agents and its own turn wait for the phone's one engine instead of being refused as busy.
- `permissions.reply` carries `source` as the hosted route does; a test holds it from the reply to the frame and the
  history.

## TheKrystalShip.Agent.Mcp.Testing 1.1.0: the conformance suite gives one verdict under load

- **A call's progress reaches its log** however late the transport dispatches the notification: one handler serves the
  client's life and routes by a token per call.
- **The stream case waits for the server's heartbeat timer** and moves the clock one beat, instead of moving it blindly
  until the beat arrives. `AgentMcpHost.TimerArmedAsync(due)` completes when the server's clock holds a timer due then.

## TheKrystalShip.Harness 7.3.0, Harness.Native 4.3.0, Llm 14.0.0, Agent.Contracts 4.3.0, front 1.3.0: what the harness owes a person, where an answer came from, rule changes in the history

- **Notices** (decision 0148). The harness keeps a notice for each ask waiting on a person and each end of a run with
  something to say, in its store, due once the person's quiet hours end, and settled when the ask is answered or
  lapses or the person opens the conversation. `GET /people/{subject}/notices` lists what is due,
  `PUT /people/{subject}/notices/{id}/told` records one told, and `notice.due` on the person's stream says when one is.
- **The front keeps no notice.** It reads what is due when it follows a person and on `notice.due`, records a notice
  told without a push when the person is at the chat, pushes it when they are away and then records it, and tells again
  what it pushed and could not record. A restart of either side loses nothing owed.
- **An answer records its surface** (decision 0149): `source` and `repliedAt` on the reply, the history's permission
  and `permission.replied`. The front names the site it came through (`SiteName` per agent) or "a notification".
- **Rule changes reach the history** as entries of kind `rule` (`{ permission, title, allowed }`), among the turns.
- **Llm 14.0.0:** `IConversationStore` gains `ListRuleChangesAsync`.

## TheKrystalShip.Harness 7.2.0, Harness.Native 4.2.0, Llm 13.0.0, Agent.Contracts 4.2.0, front 1.2.0: rewinding a conversation in place

- **A turn may take its conversation back** (decision 0147). `TurnRequest.rewindThrough` names the last turn the
  conversation keeps, or 0 for none: the turns after it leave the history, the replay and the model's context, and stay
  in the store; a turn running ahead is stopped; a checkpoint after the cut stops applying. A cut that names no turn the
  conversation shows is refused `400 rewind-unknown`. The front relays the field.
- **`HistoryEntry.edited`** marks the first turn after a rewind when its message differs from the one it replaced, so a
  retry is never marked.
- **What still holds.** The first turn after a rewind reads, under its own lead line, the changes done or kept, the
  proposals confirmed, the schedules and subscriptions standing and the sub-agents made after the cut; a branch's first
  turn reads the same of its parent, and a rewound branch reads both.
- `conversation.updated` carries the change `rewound`. The memory review counts only turns the conversation shows.
- **Llm 13.0.0:** `IConversationStore` gains the rewind members.

## TheKrystalShip.Harness 7.1.1, Harness.Native 4.1.1, Llm 12.0.1: a turn's stored source keeps its text

- **A sub-agent's report and task keep their `text` in the history.** The turn record's `TurnSource` carries it, so the
  chat draws a report from its answer on reading the conversation again, not only while the turn is live.

## TheKrystalShip.Harness 7.1.0, Harness.Native 4.1.0, Llm 12.0.0, Agent 9.1.0, Agent.Contracts 4.1.0, front 1.1.0: sub-agents and the memory review

- **Sub-agents.** The harness runs OpenCode's `subagent` tool for every agent (`agent`, `description`, `prompt`,
  `sessionID`). A sub-agent is a child conversation of the same person and agent on the parent's profile, so it shares
  the parent's prompt family and slot; the call returns at once. Each time the child goes idle its whole last answer,
  uncut, reaches the parent's inbox as OpenCode's `<background-result kind="subagent">` message, with what the person
  wrote to the child since its last report. A child copies its parent's conversation rules, runs attended or not as the
  run that started it, and refuses `subagent`, `ask_question`, `remember` and `forget` while keeping them in its catalog.
  Depth 1; at most 10 children of a conversation work at once. Stopping a parent's turn stops its children.
- **Wire:** `SubagentInfo`, the `subagents.updated` frame, `ConversationInfo.subagent`, `subagentsWorking`,
  `subagentAsking`, `ConversationHistory.subagent` and `subagents`, the `subagent` and `subagent-report` input sources,
  and `InputSource.attended`, `told` and `text`. The front relays the frame.
- **The memory review.** After every tenth turn the person started in a conversation, the harness reviews it in the
  background on the conversation's own prompt family, with Hermes's memory review prompt made for one memory, only
  `remember` and `forget`, and at most 16 model calls. Each of its calls quotes the message or result it learned from,
  which the harness finds and records as the line's source, refusing a quote the conversation does not hold. A review
  that wrote something leaves a `review` history entry listing what it remembered and forgot, each with its key and
  source. Turns nobody started neither count nor are reviewed, and a sub-agent's conversation is never reviewed.
- **A memory line names its source** (`MemoryEntry.from`): the message of the turn that saved it, or the quoted entry.
- **Llm 12.0.0:** `IConversationStore` gains the sub-agent and review members, so a store of another's making must
  implement them.

## TheKrystalShip.Harness 7.0.0, Harness.Native 4.0.0, Llm 11.0.0, Agent 9.0.0, Agent.Contracts 4.0.0, Agent.Mcp 1.0.0, Agent.Mcp.Testing 1.0.0, front 1.0.0

- **Released: the assistant as one service with an agent per product.** These versions release the prereleases below
  them:
  - the harness is each agent's MCP client;
  - the front signs people in by exchanging their site's token, and refuses anyone without the agent's
    `assistant.use`;
  - each product serves its agent through `TheKrystalShip.Agent.Mcp`, which now requires the agent's application
    (`AgentMcpOptions.Application`) and refuses a person without its `assistant.use`;
  - memory is per agent;
  - events from outside are MCP Events;
  - an unattended run can stay silent;
  - quiet hours hold its notification;
  - work for a person whose grant ended, or who lost the agent, is held as suspended and says so in its
    conversation.

  The harness listens on loopback only.

## TheKrystalShip.Harness 7.0.0-dev.5, front 1.0.0-dev.6, Agent.Contracts 4.0.0-dev.4, Llm 11.0.0-dev.4, Agent 9.0.0-dev.3, Harness.Native 4.0.0-dev.4, Agent.Mcp 1.0.0-dev.5, Agent.Mcp.Testing 1.0.0-dev.5: entitlement everywhere, memory per agent in the store, work held for a person it may not act for

- **The front refuses every signed-in route with `403 not-entitled`** unless the site token lists the agent application's
  `<app>:assistant.use`: the relayed routes, the turn routes and the notification and push routes alike. `not-entitled` and
  `confirmation-foreign` are codes of their own beside `forbidden`.
- **The harness checks the person on a turn's own routes.** `GET /turns/{turnId}/events` and `DELETE /turns/{turnId}` act only
  for a person who holds the agent's product, and `POST /complete` does when its body names a `subject`.
- **Work nobody watches runs only for a person the harness may act for**: it holds their grant and they still hold the
  agent's product. A schedule's fire, a queued wake, an unfinished turn and an event subscription held for one who does
  not are `suspended` (a schedule's run, a subscription's `suspended` and a run of outcome `suspended`), say so once in
  their conversation as a history entry of kind `notice`, and go on when the person is back. A check that meets an ended
  grant leaves its wake waiting instead of failing it.
- **Memory is per agent in the store.** `IMemoryStore` takes the agent on every read, forget and count; the key and the cap
  are the agent's own, and an agent cannot tell another holds a key. The store's schema moves to version 3 when a file of the
  earlier version is opened: one transaction, which only appends the tombstones that keep each line that stood standing under
  the agent that wrote it, and drops no row.
- **A grant's renewal is held before anything else is done.** The new refresh token replaces the spent one in memory first, the
  store is written to match and a failed write is tried again by the next change; a renewal the provider refuses as ended ends
  the grant.
- **An undo runs in the deciding person's time zone** (`ConfirmationOutcomePost.timeZone`, which the front sends from
  `X-Time-Zone`), and an ask it makes is answered from the person's saved approvals and the conversation's rules.
- **A form the chat cannot show ends the call in words.** A number or a yes-or-no field, several inputs at once, or an input
  that is not an elicitation is declined with an error the model reads, and nothing is done.
- **History carries what a reloaded conversation needs**: `questions` on a tool that put questions to the person, `notice`
  entries, and `PermissionRequest.reasked` on an ask put again because what the person was shown changed.
- **A push for an ask a button may not allow offers Reject**, and only Allow once is left out.
- **Quiet hours move to the core group**, so every agent reads the field and every site's form shows it.
- **The harness listens on loopback only** and stops at start-up on any other `Harness:Listen`; the deploy loses its LAN
  option and its firewall step. `MaxProfilesPerPlugin` is `MaxProfilesPerAgent`.
- **Agent.Mcp**: the assistant's own token must be exactly a client's (`tks_principal: "client"`, `client_id` and `sub` the
  assistant, no `act`, no actions); a person's token must list `{Application}:assistant.use`, so `AgentMcpOptions.Application`
  is required; a 401 at the endpoint names the protected resource metadata in `WWW-Authenticate`; the assistant's token
  lists event types; an ask put again says so in `com.thekrystalship/permission` as `reasked`.
- **Agent.Mcp.Testing**: `Application` and `ObservedCall` are the product's to supply; the kit gains the cases that a
  person without `<app>:assistant.use` is refused and that `com.thekrystalship/call` reaches the tool, and `AgentMcpHost`
  takes the application id.
- **Owned clocks**: the conversation, memory, person and approval stores, the agent loop, the scheduler and the harness's turns
  take the `TimeProvider`.

## TheKrystalShip.Agent.Mcp 1.0.0-dev.4, Agent.Mcp.Testing 1.0.0-dev.4: event types read as the polling person

- **A poll-function event type.** `AgentMcpOptions.AddEvent(new AgentPollEventDeclaration<TArgs, TPayload> { Name, Description,
  Title, Permitted, Poll })` offers a poll-only event type whose occurrences the product reads from its upstream when a person
  polls. `Poll` receives an `EventPollContext<TArgs>` (the person, the bearer token the poll arrived with, the arguments, the
  cursor, `MaxEvents`, `MaxAgeMs`, the request's services) and answers an `EventPollOutcome<TPayload>` (occurrences with their
  stable ids, the next cursor, `Truncated`, `HasMore`). `events/stream` refuses such a type as an unsupported mode, `Permitted`
  applies at every poll, and publishing to it through `AgentEventHub` throws. Hub-published types are unchanged.
- **Conformance.** The kit gains the case that a stream of a poll-only event type is refused as unsupported; the sample serves
  `recipe.cooked` as a poll-function type and the sample's suite runs the events cases over it.

## TheKrystalShip.Harness 7.0.0-dev.4, Harness.Native 4.0.0-dev.3, Llm 11.0.0-dev.3, Agent.Contracts 4.0.0-dev.3, Agent.Mcp 1.0.0-dev.3, Agent.Mcp.Testing 1.0.0-dev.3, front 1.0.0-dev.5: events from outside

- **Agent.Mcp serves MCP Events.** A product declares event types in code (`AgentMcpOptions.AddEvent`: name, description,
  argument and payload records, delivery modes, who may subscribe) and publishes to `AgentEventHub`. The server answers
  `events/list`, `events/poll` and `events/stream` with cursors, stable event ids and `truncated`, checks the person's token
  at subscribe time and again at every poll, delivery and heartbeat, and ends a stream with the person's token. The
  conformance kit gains the events cases, and the sample server two event types.
- **The harness follows event subscriptions.** `event_subscribe` (which asks every time and which no rule allows),
  `event_list` and `event_remove`; polling and streaming as the person; cursors, deduplication by event id, `truncated`,
  suspension when a grant ends; an occurrence wakes the subscribing conversation through its inbox or opens an unattended
  conversation. Routes `GET /people/{subject}/event-subscriptions`, `GET .../conversations/{id}/event-subscriptions`,
  `DELETE .../event-subscriptions/{id}`, and the `events.updated` frame; the front relays them.
- **`[SILENT]`**: an unattended turn whose whole reply is `[SILENT]` is recorded, folded by the chat, and notifies nobody.
- **Quiet hours** hold an unattended turn's notifications (`turn.ended`, `permission.asked` carry `notifyAfter`) until the
  person's `quiet-hours` end; the front sends them then.
- **A link to an agent's server that has closed says why** when it is replaced.

## tks-assistant front 1.0.0-dev.4

- **`GET /health` asked from a product's site answers for that site's agent.** With no `?agent=`, the request's
  `Origin` names the agent whose configured origin it is, so a chat sees its own assistant as available while
  another product's agent is down. A request from no configured site still asks after every agent.

## TheKrystalShip.Harness 7.0.0-dev.3

- **A skill's `allowed-tools` reads as a space- or comma-separated list**, as the plugins' skills write it, when an
  agent's definition is read from its server.

## tks-assistant front 1.0.0-dev.3

- **The `assistant` application's action manifest** is served at `/.well-known/tks-actions.json`, with no sign-in.
  It declares `assistant:images`, the action a person's `assistant` token lists when they may draw. The front checks
  drawing against that same constant, so the provider's catalog and the check never disagree.

## TheKrystalShip.Harness 7.0.0-dev.2, TheKrystalShip.Harness.Native 4.0.0-dev.2, TheKrystalShip.Llm 11.0.0-dev.2, TheKrystalShip.Agent 9.0.0-dev.2, TheKrystalShip.Agent.Contracts 4.0.0-dev.2

- **One MCP connection per agent.** The harness opens a connection to an agent's server once, discovers once, and serves
  every call to the agent over it. Each request carries the product token of the call it belongs to, set for that call's
  asynchronous flow alone, so concurrent calls of different people never share a token, and a request made outside a call's
  scope is refused instead of sent. A definition read opens a connection of its own, so the capabilities it reads are the
  server's now. A question a tool puts ends its call (`QuestionEndsCallTransport`); the person's next message sends the
  call again with the server's sealed state and their answers.
- **Compaction runs under the agent's current profile** when `profileHash` is blank or absent, on `POST .../compact` and on
  the `compact` command, as a turn does.
- **A reader of a person's event stream may say it only watches** (`GET /people/{subject}/events?watch=1`,
  `HarnessRoutes.PersonEvents(subject, after, watch)`). A watching reader does not make the person followed.
- **A change decided is told apart from one unknown or another person's.** `POST .../confirmations/{handle}` answers
  `404 confirmation-unknown`, `409 confirmation-handled` or `403 confirmation-foreign` (`HarnessErrors`).
  `IConversationStore.FindChangeConversationAsync` names the conversation whose recorded call made a change, in any person's.
- **`GET /tools` and `GET /skills`** answer the current definition of the request's agent: a tool's name, description, class,
  `deferred` and parameters, hidden tools left out, and a skill's name and description (`ToolList`, `SkillList`).
- **Conversation sync and conversation homes are deleted.** `ISyncStore`, `SqliteSyncStore`, the sync records and entry
  hashes, `IConversationStore.GetHomeAsync`, `PlaceAsync` and `MoveAsync`, `HarnessOptions.Home`, `ConversationOptions.Home`,
  `NativeOpen.Home`, `ConversationInfo.Home`, `HarnessError.Home`, `HarnessErrors.ConversationElsewhere`,
  `ConversationChanges.Moved` and the turn record's `Writer` go. A conversation holding `moved` entries reads as before: they
  are bookkeeping, never rewritten. Entries of memory, profile and approval that share an instant are ordered by row id.
- **Other code the cut left unreached is deleted:** `AgentTurn.Gate`, `ToolGate`, `AgentTurn.Context`, `AgentEvent.ToolRefused`
  and `ToolFailedFrame.Refused`; `ProfilePerson`, `ToolProgressPost`, `HarnessCapabilities` and the attachment route
  helpers; `ProfileRegistry.Register`'s extra problems, `PermissionRules.Problems`, `PersonFieldCatalog.Syncs`,
  `MeasuredValues.ContextGiven`, `HistoryGiven` and `IsOpen`, `LatinFold`, `SkillTools.AllowedToolsOf`,
  `FabricatedFigureClaim.CorrectionIsPresentIn`, `MemoryTools`' capability names, `GrantBook.Holders`.

## tks-assistant-front 1.0.0-dev.2

- **The front's permanent reader of each person's event stream only watches.** It sends `watch=1`, so the harness does
  not count it as the person following their turns: a turn nobody follows meets the loop guard's hard stops and its
  reply is not read aloud. A surface's own `/events` read is a surface and counts.
- **A change decided answers as the wire contract says:** `404 confirmation-unknown` for a handle nobody holds,
  `409 confirmation-handled` for one already decided and `403 forbidden` for another person's, which stays standing.
- **`GET /tools` and `GET /skills`** relay the harness's catalog of the caller's agent.

## TheKrystalShip.Agent.Mcp 1.0.0-dev.2, TheKrystalShip.Agent.Mcp.Testing 1.0.0-dev.2

- **An ask's answer is bound to what the person saw.** The sealed request state records, for each answered ask, the
  SHA-256 of the ask's content (permission, patterns, always, title, summary and edits), and the input request it was
  sealed with. When a call runs again and `AskAsync` is given an ask of other content, because what the tool reads
  changed between the ask and the answer, the stored reply is not used: the person is asked again, shown the new content,
  and the answers after it are dropped. A question is not bound.
- **A required member typed to take null is present when sent as null.** An undo call carries every member of the
  arguments it was made from, so a member a record declares nullable and without a default arrives as `null`; the missing
  check reads it as given.
- **The conformance kit** answers the asks of its change case with `once`, so a reversible tool that asks before it changes
  is made and undone; sends every member of the undo tool's schema that takes null, and the arguments lacks, as `null`
  with the undo call; and runs a case for an ask whose content changes between rounds (`AskCase.ChangeWorld`), which is
  asked again and whose change is not made under the old answer. `AgentMcpHost` and `AgentMcpConformance` take the
  configuration section the product's session options bind from (`sessionsSection`, `SessionsSection`), `Sessions` by
  default.

