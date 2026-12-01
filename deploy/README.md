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

The model server's flags, slots, context window and card budget are in
[`model-server/README.md`](model-server/README.md). The harness is its client.

# The harness

`tks-assistant` is the one assistant service every product's agent runs in: the agent loop, conversations,
memory and base tools behind the routes of `docs/harness-protocol.md`. Each product's tools are an MCP server the
harness calls as the person; the front service presents its key, names the person and the agent, and is the only
caller. The harness listens on loopback.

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
| `Harness__Listen` | The address served. `http://127.0.0.1:8082` by default. |
| `TKS_ASSISTANT_ALLOW_FROM` | Machines admitted through ufw when the harness listens beyond loopback. |
| `Harness__FrontKeysPath` | The front's key file, `/etc/tks-assistant/front-keys` by default. |
| `Llm__Endpoint` | The model server, `http://127.0.0.1:8081` by default. |
| `Llm__LlamaCpp__ApiKey` | The key the model server holds for this harness. |

The conversation store is one SQLite file, `/var/lib/tks-assistant/assistant.db`, in the unit's state
directory. Conversations, memories and the usage ledger are the record and are not written by a deploy.

## Keys

**The front's keys.** `/etc/tks-assistant/front-keys` holds one `<name> <key>` per line under a `#`
comment. `setup.sh` creates it with no key, and with none in it the harness refuses every request but `/health`.
The file is read again whenever it changes, so adding or withdrawing a key needs no restart. Giving the front a key:

```bash
{ echo "front $(openssl rand -hex 32)"; } | sudo tee -a /etc/tks-assistant/front-keys
```

The front is given the same key as `Front__Harness__Key`. It holds several keys while one is rotated.

**The model-server key.** The harness presents `Llm__LlamaCpp__ApiKey` to the model server. The same
key is a line in `/etc/tks-model-server/api-keys` under the comment `# tks-assistant harness`. The model
server reads its key file only when it starts, so adding the line takes `model-server/deploy.sh`, which
restarts the server when that file changed. A restart empties every slot, and each assistant's next turn
re-reads its prompt once.

## LAN access

The harness listens on loopback. To serve a front on another machine, set `Harness__Listen` to
`http://0.0.0.0:8082` and name the machines in `TKS_ASSISTANT_ALLOW_FROM`, then re-run `harness/setup.sh`
(it admits each address through ufw) and `harness/deploy.sh` (it restarts the unit). The front's key is not
the only boundary on a host whose firewall is its perimeter. A machine dropped from the list keeps its
rule until `ufw delete` removes it.

## Checking it

```bash
curl -s 127.0.0.1:8082/health                                  # 200 when it serves
journalctl -u tks-assistant -n 30                              # the front keys read, the backend seen
curl -s -H "Authorization: Bearer <front key>" 127.0.0.1:8082/status
```

`/status` reports the backend as the model server answers it (model, slots, per-slot window), the
scheduler's slots and families, each registered profile and whether its prefix is warm, and per-agent
usage including the share of prompt tokens served from cache.

# The front service

`tks-assistant-front` is the one service every person's chat talks to: it signs people in from the token they hold
for a product's site, relays the chat wire (`docs/wire-contract.md`) to each site and calls the harness over loopback
(`docs/harness-protocol.md`). `deploy.sh` publishes the Native-AOT binary as the deploying user, replaces
`/opt/tks-assistant-front`, starts the unit and waits for `GET /health`. `setup.sh` provisions the host once and, where
nginx and certbot are installed and the name resolves, issues the certificate and installs the vhost for the public name
(`TKS_ASSISTANT_FRONT_HOST`, `assistant.thekrystalship.com` by default).

`/etc/tks-assistant-front/tks-assistant-front.env` is seeded from `front/tks-assistant-front.env.example` once and never
overwritten; the template documents every key. The front needs a key in the harness's front-keys file, the `assistant`
client's secret, and one block per agent naming its audience, application and site origin. The notification history, the
push subscriptions and the people followed live in `/var/lib/tks-assistant-front`.

```bash
curl -s 127.0.0.1:8083/health                 # registered: true while the harness holds each agent's definition
journalctl -u tks-assistant-front -n 30
```
