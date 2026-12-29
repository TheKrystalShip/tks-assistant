# The model server

`tks-model-server` is the organization's language model: llama.cpp's `llama-server` as a router, holding the chat
model that answers every assistant turn on its host. It names no product. The harness beside it reaches
it as `Llm:Provider=LlamaCpp` at `Llm:Endpoint` on loopback, and no plugin knows a model server exists.
The embedding model the harness searches by meaning with is tks-embedding's router, `tks-embedding-server`,
from that repository's package (its README, "A host's embedding router"); `fetch-models.sh` puts its model in
`/var/lib/llama/models/embedding/`, the host's folder of llama.cpp models.

```bash
./deploy/model-server/setup.sh     # ONCE per host. Asks for sudo. Idempotent, re-runnable.
./deploy/model-server/deploy.sh    # every deploy. NO sudo, NO prompts.
```

`setup.sh` seeds `/etc/tks-model-server/tks-model-server.env` from `tks-model-server.env.example` and `presets.ini` from
`presets.ini.example`, puts the unit in the user-owned `/etc/tks-model-server/systemd/` with `/etc/systemd/system/` symlinked
to them, makes `/var/lib/llama/models` yours, installs a polkit grant scoped to the units, and enables them.
`deploy.sh` fetches any missing model (`fetch-models.sh`), refreshes the units, restarts each server only
when what it reads changed (the unit, the env file, the presets or the key file), and
waits until a model is loaded. A packaged host gets the same files
from the `tks-model-server` package (`../../packaging/model-server/`).

The binary is llama.cpp's own `/usr/bin/llama-server`, from the package manager: `llama-cpp`, with
`ggml-cuda` on a host with an NVIDIA card (`ggml-vulkan` and `ggml-hip` on others). Neither is a hard
dependency of the package, which names them as optional.

## Loaded by default

The unit is enabled and holds the model from boot. It does not unload when idle. Where the harness lends the card
(`Llm__Lending__Unit`, [`../README.md`](../README.md)), it stops this unit while nobody uses the assistant and other work needs the
memory, and starts it again after. A local client of the server finds it refusing connections meanwhile, and waits or
does without; a request in progress keeps it up.

**llama.cpp's own unloading does not serve for that.** With `--sleep-idle-seconds` the server frees the memory on its own
clock and not when asked, keeps 116 MiB of it, and loads the model again for any request, whoever sends it, one that
only counts tokens included. The router's `POST /models/unload` returns all of it when asked, but any client that
holds a key can load the model again with a query parameter.

The unit counts as started only once a model is loaded. `/health` answers for the router, before that and without a key: what
waits for the model asks `GET /models` for its `status`.

## Which models, and one at a time

`/etc/tks-model-server/presets.ini` has a section for each model, with everything that is the model's own: its files, its context
and slots, its image budget, its draft head. The router starts a model as a process of its own, with the unit's arguments and the
section's, and passes requests on in about 2 ms. It holds no memory on the card itself.

**A request names its model** by the section's name or an alias: in the body, or as `?model=` where there is none (`/props`, `/slots`).
One that names none is refused with `400`. An alias may hold a colon and a section's name may not, since llama.cpp reads a
quantization after it.

**One is loaded at a time** (`LLAMA_ARG_MODELS_MAX=1`), which is what a 12 GB card holds. A request for another waits until the loaded
one has answered what it was asked, takes its place, and every conversation of the first is read again from its start.

## Who may ask

The server listens on `127.0.0.1` and serves its own machine: the harness beside it is its client
(`kgsm-docs/decisions/0056-model-server-loopback-key-per-client.md`, `kgsm-docs/systems/assistant/model-server.md`).

**A key per client.** `/etc/tks-model-server/api-keys` holds one key per line, each under a `#` comment
naming the client that presents it, so one can be withdrawn without the others. setup.sh creates it
empty and nothing here writes a key; an administrator adds one as the env template shows and restarts
the server (deploy.sh does, when the file changed). The harness's key is one of them, given to it as
`Llm:LlamaCpp:ApiKey`; any other local client presents its own. With a key in the file every caller
presents one, loopback included; `/health` alone answers without.

**Beyond loopback** is an administrator's choice: for machines of the organization's own networks, such as a laptop with
the desktop app (`kgsm-docs/decisions/0242-the-model-server-answers-keyed-programs-of-the-organizations-own-networks.md`).
With `LLAMA_ARG_HOST` set to a non-loopback address, deploy.sh refuses to start the server while the
key file holds no key, and `TKS_MODEL_SERVER_ALLOW_FROM` names the machines or networks setup.sh admits through
ufw, with spaces between them and no quotes. A machine dropped from the list keeps its rule until `ufw delete` removes it.

## Slots, families and the context window

`parallel` is the number of slots, and a slot keeps the KV cache of the last prompt it
served. **One slot per prompt family**: an assistant sending one system prompt and tool catalog is one
family, and a request landing on a slot that holds another family's prefix re-reads its whole prompt.
Measured on an RTX 3060 with gemma4 12B, a 10k-token prompt is about 10 s cold and under a second warm.
Anything that varies between one assistant's turns therefore belongs in the turn's context, after the
conversation, never in the system prompt.

`ctx-size` is the **total**, divided evenly between the slots. Each slot holds
`ctx-size / parallel` tokens, fixed at launch; a request cannot change it. An assistant on
`TheKrystalShip.Llm` reads that per-slot figure from `GET /props` and measures its usage and fits each
request to it, so a change to the slots here reaches every assistant without touching their
configuration.

There is no prompt cache in host RAM (`--cache-ram 0`). The host's RAM and CPU belong to other work,
and with one slot per family a slot's own cache is what keeps a prefix warm.

There are no context checkpoints (`--ctx-checkpoints 0`). Gemma 4's sliding-window layers keep only the latest tokens, so a
prompt that goes back further than that cannot go on from the slot's cache: with checkpoints llama.cpp restores a saved
window, and without them it reads the prompt again. The restored state is not safe to go on from. The first request after a
restore answers as a cold one does, and the next one that reuses it does not: over a 9,300-token prefix the chance of the first
token being a tool call went from 0.99 to 0.32, and the model told the person a thing was done with nothing called. Closer
checkpoints (`--checkpoint-min-step 0`), an unquantized cache, no draft head, one slot and llama.cpp 1.2.0-dev (63cce87) all show
it. Without checkpoints the same sequence matches its cold reads. What it costs is the whole prompt read again after such a step back,
about 7 s for that prefix on an RTX 3060; a conversation that only goes on is not read again.

A full window (`--swa-full`) needs neither a checkpoint nor the second read, and its replies match too. It holds every token of
the context in all layers: 11,560 MiB for 69,632 tokens where the window takes 765 MiB, more than a 12 GB card has beside the model.

## Tool calls need `--jinja`

Without it `llama-server` accepts the `tools` array and never emits a tool call: an assistant answers
and silently never acts. With it the model's own template formats tool calls and llama.cpp parses them
under a constrained grammar. Confirm the template loaded can call tools:

```bash
curl -s '127.0.0.1:8081/props?model=gemma4-12b' | jq '{chat_template_caps, total_slots, n_ctx: .default_generation_settings.n_ctx}'
```

`n_ctx` there is the per-slot figure.

## Models

From the models' own publishers' GGUF repositories, never an Ollama blob store: Ollama's blobs are not portable
GGUFs, and mainline llama.cpp refuses some of them. Gemma's is Google's (`google/gemma-4-12B-it-qat-q4_0-gguf`), which
carries Google's chat template; its draft head is a conversion, since Google publishes none as a GGUF. `fetch-models.sh` knows the ones the presets template
names; a host naming another puts it in `/var/lib/llama/models` itself.

## Multi-token prediction

The model's draft head proposes several tokens and the main model verifies them in one pass. Output is
identical; only the speed changes, in proportion to how predictable the text is. Measured on an RTX
3060 with gemma4 12B and two slots: tool-call decoding 33–53% faster, free prose 13%, a whole turn
12–20%, for 0.56 GB of GPU memory. It is on in the presets template, through the four
`spec-*` keys. The draft is three tokens, llama.cpp's default: six,
which Google's configuration of the draft model names, wrote 70 tokens a second against 81 over five prompts.

## Memory on the card

The context is cheap on the card: the model's sliding-window layers hold a fixed window, and only the
rest grow with it, about 213 MiB per 16,384 tokens of total context, all of it reserved at launch. The
step (`-ub`) is not: each step's working memory is reserved at launch for the largest step, and the step
must hold a whole image (see "Images"). On an RTX 3060 (11,960 MiB usable), with two slots of 34,816 tokens,
the draft head, images at 1,120 tokens and a 1,280 step, the server holds 9,553 MiB after reading images.
tks-gpu reserves its peak and a margin for it; what the reservation leaves is its queued tenants'.

## Images

`tools/vision-check/` measures what follows; run it after a change to the model, its projector, the
budget or llama.cpp. A picture arrives at the size the harness gives it: whole
48-pixel tiles that fill 1,120 tokens and never pass it, which is how Gemma 4 is trained. The server is given that budget
as its maximum (`image-max-tokens`) and no minimum: with one, llama.cpp enlarges a smaller picture past the
budget and the model misplaces what it points at. A client that sends pictures as they are gets llama.cpp's own sizing.
Gemma 4 attends across an image's tokens both ways, so llama.cpp reads an image in one step: it shrinks a
budget above `-ub` to fit, and aborts on an image that comes out larger than `-ub`. Measured over 22 screenshots with
111 random values the model was asked for (server consoles, config files, dialogs, tables of addresses, an IDE,
phone chats, lists and settings), one run each, at Google's sampling: 84% of the values exact, 63% of those in
consoles, 60% in config files, 75% in the IDE and all of the rest, at a median turn of 2.1 s. Ordinary text reads whole;
small desktop text does not. The model reads a value it cannot make out as a plausible one, often a product's default, and
says nothing of it.

