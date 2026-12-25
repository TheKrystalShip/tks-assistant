# Deploying

This repository deploys three projects. Each is a template instance (`setup.sh` once per host with sudo,
`deploy.sh` after with none) in its own directory, with its own unit, env file and polkit grant.

| Project | Directory | Unit | Package | Config |
|---|---|---|---|---|
| The assistant harness, `tks-assistant` | `harness/` | `tks-assistant.service` | `packaging/harness/` (tag `harness-v*`) | `/etc/tks-assistant/` |
| The assistant front service, `tks-assistant-front` | `front/` | `tks-assistant-front.service` | none; deployed from the checkout | `/etc/tks-assistant-front/` |
| The model server, `tks-model-server` | `model-server/` | `tks-model-server.service` | `packaging/model-server/` (tag `model-server-v*`) | `/etc/tks-model-server/` |

```bash
./deploy/model-server/setup.sh && ./deploy/model-server/deploy.sh
./deploy/harness/setup.sh      && ./deploy/harness/deploy.sh
./deploy/front/setup.sh        && ./deploy/front/deploy.sh
```

`windows/` runs all three on one Windows computer for the person signed in to it; see "On Windows" below.

The model server's flags, slots, context window and card budget are in
[`model-server/README.md`](model-server/README.md). The harness is its client.

# The harness

`tks-assistant` is the one assistant service every product's agent runs in: the agent loop, conversations,
memory and base tools behind the routes of `docs/harness-protocol.md`. Each product's tools are an MCP server the
harness calls as the person; the front service names the person and the agent, and is the only caller. The harness
listens on a unix socket only the service's account reaches.

`deploy.sh` publishes the Native-AOT binary as the deploying user (no .NET runtime on the host), stops
the unit, replaces `/opt/tks-assistant` with the publish tree, starts it and waits for `GET /health`.
The prefix holds the binary, `appsettings.json` and the base prompts in `prompts/`; the prompts are the
repository's, so a change to one is made there and deployed. The unit runs as the fleet's service
account (`kgsm`; `setup.sh` renders the deploying user on a host provisioned from a checkout), as every
other component of the fleet does, so one account owns what the services on a machine share. It is limited by `MemoryHigh` and
`MemoryMax`: the process is tens of megabytes, a turn that shows the model pictures a few hundred for
a moment, and the host's memory belongs to game servers.

## Configuration

`/etc/tks-assistant/tks-assistant.env` is seeded from `harness/tks-assistant.env.example` once and never
overwritten. Every key is a configuration value with `__` as the section separator, so any setting of
`appsettings.json` can be overridden there as `Harness__<Name>` or `Llm__<Name>`. A change takes a
restart.

| Key | Meaning |
|---|---|
| `Harness__Listen` | The address served: the unit gives `unix:/run/tks-assistant/harness.sock`, in a runtime directory only the service's account enters, since the harness takes no key. A loopback `http://` address is the other choice, for a host no other account runs on; any other address stops the harness at start. |
| `Assistant__Agents__<id>__EraseDeleted` | Whether a conversation a person deletes is erased. Off by default: it leaves their list and stays for review. |
| `Assistant__Agents__<id>__PersonBytes` | The most bytes one person's files may take under the agent. No limit by default. |
| `Assistant__Agents__<id>__HeaderSource` | Where a product's agent takes the headers of each call: the front's socket, `unix:/run/tks-assistant-front/headers.sock`. |
| `Llm__Endpoint` | The model server, `http://127.0.0.1:8081` by default. |
| `Llm__LlamaCpp__ApiKey` | The key the model server holds for this harness. |

| `Llm__Lending__Unit` | The model server's unit, `tks-model-server.service`, on a host that lends the graphics card while nobody uses the assistant (below). Unset, the model stays loaded. |

The unit names the daemons' sockets (`Speech__SocketPath`, `Images__SocketPath`, `Card__SocketPath`), with which the
harness hears and speaks, draws and reads the card's division; without one it runs without that daemon. The
conversation store is one SQLite file, `/var/lib/tks-assistant/assistant.db`, in the unit's state directory. Conversations, memories and the usage ledger are the record and are not written by a deploy.

## Lending the graphics card

With `Llm__Lending__Unit` set, the harness is `tks-gpu`'s lending tenant: when other work needs the card's memory and
nobody uses the assistant, it stops the model server's unit, since only a process that ends returns its video memory,
and starts it again for the next turn, or once nobody has needed the card for a while
(`kgsm-docs/systems/assistant/gpu.md`). The assistant is in use while a turn runs, a voice session is open, any request
is being answered, and for `Llm__Lending__IdleAfter` (1 minute) after a turn a person started ends. A wake nobody started waits for the model
to come back.

- **The grant.** `setup.sh` renders `harness/polkit/49-tks-assistant-model.rules.in` for the harness's account and that
  one unit, `start` and `stop` alone. Run it after setting or clearing the key. The harness's package ships the rule
  for its own account and `tks-model-server.service`.
- **To keep the model server stopped by hand**, stop the harness first: a harness that starts, or that needs the model,
  starts the unit. The same goes for a long measurement against the server. A harness that is stopped during a loan leaves the model server stopped until it is started again.
- `systemctl is-active tks-model-server` says `inactive` during a loan; `GET /status` says `backend.away`, and
  `tks-gpu status` says `lent`.

## Keys

**The model-server key.** The harness presents `Llm__LlamaCpp__ApiKey` to the model server. The same
key is a line in `/etc/tks-model-server/api-keys` under the comment `# tks-assistant harness`. The model
server reads its key file only when it starts, so adding the line takes `model-server/deploy.sh`, which
restarts the server when that file changed. A restart empties every slot, and each assistant's next turn
re-reads its prompt once.

## Checking it

```bash
curl -s --unix-socket /run/tks-assistant/harness.sock http://localhost/health   # 200 when it serves
journalctl -u tks-assistant -n 30                                                 # the agents read, the backend seen
curl -s --unix-socket /run/tks-assistant/harness.sock http://localhost/status
```

`/status` reports the backend as the model server answers it (model, slots, per-slot window), the
scheduler's slots and families, each registered profile and whether its prefix is warm, and per-agent
usage including the share of prompt tokens served from cache.

# The front service

`tks-assistant-front` is the one service every person's chat talks to: it signs people in from the token they hold
for a product's site, relays the chat wire (`docs/wire-contract.md`) to each site and calls the harness on its socket
(`docs/harness-protocol.md`). `deploy.sh` publishes the Native-AOT binary as the deploying user, replaces
`/opt/tks-assistant-front`, starts the unit and waits for `GET /health`. `setup.sh` provisions the host once and, where
nginx and certbot are installed and the name resolves, issues the certificate and installs the vhost for the public name
(`TKS_ASSISTANT_FRONT_HOST`, `assistant.thekrystalship.com` by default).

`/etc/tks-assistant-front/tks-assistant-front.env` is seeded from `front/tks-assistant-front.env.example` once and never
overwritten; the template documents every key. The front needs the `assistant` client's secret and one block per agent
naming its audience, application and site origin. The standing grants, the notification history, the push subscriptions
and the people followed live in `/var/lib/tks-assistant-front`. The unit serves the header source the harness's product
agents take their headers from on `/run/tks-assistant-front/headers.sock`, and reaches the harness on its socket.

```bash
curl -s 127.0.0.1:8083/health                 # registered: true while the harness holds each agent's definition
journalctl -u tks-assistant-front -n 30
```

# On Windows

`windows/` runs the model server, the harness and a front that signs nobody in on one Windows computer, for the person
signed in to it, with everything on that computer. They are programs of the signed-in session, not services: an agent
the harness starts as its child, such as one that drives the desktop, must run in the session whose desktop it drives.

One folder holds everything, the scripts of `windows/` beside it:

| Path | What |
|---|---|
| `llama.cpp\` | llama.cpp's Windows CUDA release (`llama-server.exe` and its CUDA runtime), the build hotrod runs |
| `models\` | the model files `settings.env` names |
| `harness\`, `front\` | `dotnet publish -r win-x64` of `src/Harness` and `src/Front` |
| `page\` | `page/dist`, the chat page the front serves at its own address |
| `agents\` | the programs the harness starts as agents: `desktop\` holds tks-desktop, published by its `scripts/publish-in-vm.sh` |
| `voice\`, `voice-models\` | `dotnet publish -r win-x64` of tks-voice's daemon, and the models its settings name |
| `settings.env` | from `settings.env.example`: `KEY=VALUE` lines every program reads from its environment |
| `logs\` | each program's output, and `run.log`, what `run.ps1` started and restarted |

The model server runs one slot: one person holds one conversation at a time. Whisper hears on the card beside it, with
llama.cpp's cuBLAS; mesm-tts speaks on the processor. The speech daemon stays loaded (`Speech__IdleMinutes=0`), since
nothing starts it on the first request as systemd's socket does.

`install.ps1` registers the scheduled task "TKS Assistant", which runs `run.ps1` with no window in the signed-in session,
never elevated and only when asked, and puts two shortcuts on the desktop. "TKS Assistant" opens `assistant.ps1`'s menu (start,
stop, open the chat, talk, status), which also takes `start`, `stop`, `status`, `open` and `talk` as a command. "TKS Talk" is
`talk`: it starts the assistant if it is stopped and opens a window that listens and answers aloud, and closes that window when it
is open. The window is Edge with a profile of its own (`talk-window\`), where the microphone is allowed once. `run.ps1` starts each program and starts it again when it exits; `stop.ps1` stops them all, and `uninstall.ps1`
stops them and removes the task and the shortcut. `check.ps1` checks a running install. The chat is at
`http://127.0.0.1:8083`, and the harness keeps its state in `%LOCALAPPDATA%\tks-assistant`.

