# The model server

`tks-model-server` is the organization's language model: one llama.cpp `llama-server` holding the chat
model that answers every assistant turn on its host. It names no product. The harness beside it reaches
it as `Llm:Provider=LlamaCpp` at `Llm:Endpoint` on loopback, and no plugin knows a model server exists.

```bash
./deploy/model-server/setup.sh     # ONCE per host. Asks for sudo. Idempotent, re-runnable.
./deploy/model-server/deploy.sh    # every deploy. NO sudo, NO prompts.
```

`setup.sh` seeds `/etc/tks-model-server/tks-model-server.env` from `tks-model-server.env.example`,
puts the unit in the user-owned `/etc/tks-model-server/systemd/` with `/etc/systemd/system/` symlinked
to it, makes `/var/lib/llama/models` yours, installs a polkit grant scoped to the unit, and enables it.
`deploy.sh` fetches any missing model (`fetch-models.sh`), refreshes the unit, restarts the server only
when its unit or its env file changed, and waits for `/health`. A packaged host gets the same files
from the `tks-model-server` package (`../../packaging/model-server/`).

The binary is llama.cpp's own `/usr/bin/llama-server`, from the package manager — `llama.cpp-cuda` on
a host with an NVIDIA card. Several packages provide that one path and only one can be installed, which
is why none of them is a hard dependency of the package.

## Always loaded

The unit is enabled and holds the model for as long as the host is up. Nothing unloads it when idle:
an assistant's turn never waits on a load, and the memory it holds is the card's, which nothing else is
meant to have. It answers `/health` with 200 only once the model is loaded, and the unit counts as
started only from then.

## Who may ask

The server listens on `127.0.0.1` and serves its own machine: the harness beside it is its client
(`kgsm-docs/decisions/0056-model-server-loopback-key-per-client.md`, `kgsm-docs/systems/assistant/model-server.md`).

**A key per client.** `/etc/tks-model-server/api-keys` holds one key per line, each under a `#` comment
naming the client that presents it, so one can be withdrawn without the others. setup.sh creates it
empty and nothing here writes a key; an administrator adds one as the env template shows and restarts
the server (deploy.sh does, when the file changed). The harness's key is one of them, given to it as
`Llm:LlamaCpp:ApiKey`; any other local client presents its own. With a key in the file every caller
presents one, loopback included; `/health` alone answers without.

**Beyond loopback** is an administrator's choice for a host that wants it, and the design uses none.
With `LLAMA_ARG_HOST` set to a non-loopback address, deploy.sh refuses to start the server while the
key file holds no key, and `TKS_MODEL_SERVER_ALLOW_FROM` names the machines setup.sh admits through
ufw. A machine dropped from the list keeps its rule until `ufw delete` removes it.

## Slots, families and the context window

`LLAMA_ARG_N_PARALLEL` is the number of slots, and a slot keeps the KV cache of the last prompt it
served. **One slot per prompt family**: an assistant sending one system prompt and tool catalog is one
family, and a request landing on a slot that holds another family's prefix re-reads its whole prompt.
Measured on an RTX 3060 with gemma4 12B, a 10k-token prompt is about 10 s cold and under a second warm.
Anything that varies between one assistant's turns therefore belongs in the turn's context, after the
conversation, never in the system prompt.

`LLAMA_ARG_CTX_SIZE` is the **total**, divided evenly between the slots. Each slot holds
`CTX_SIZE / N_PARALLEL` tokens, fixed at launch; a request cannot change it. An assistant on
`TheKrystalShip.Llm` reads that per-slot figure from `GET /props` and measures its usage and fits each
request to it, so a change to the slots here reaches every assistant without touching their
configuration.

There is no prompt cache in host RAM (`--cache-ram 0`). The host's RAM and CPU belong to other work,
and with one slot per family a slot's own cache is what keeps a prefix warm.

## Tool calls need `--jinja`

Without it `llama-server` accepts the `tools` array and never emits a tool call: an assistant answers
and silently never acts. With it the model's own template formats tool calls and llama.cpp parses them
under a constrained grammar. Confirm the template loaded can call tools:

```bash
curl -s 127.0.0.1:8081/props | jq '{chat_template_caps, total_slots, n_ctx: .default_generation_settings.n_ctx}'
```

`n_ctx` there is the per-slot figure.

## Models

From the models' own GGUF repositories, never an Ollama blob store: Ollama's blobs are not portable
GGUFs, and mainline llama.cpp refuses some of them. `fetch-models.sh` knows the ones the env template
names; a host naming another puts it in `/var/lib/llama/models` itself.

## Multi-token prediction

The model's draft head proposes several tokens and the main model verifies them in one pass. Output is
identical; only the speed changes, in proportion to how predictable the text is. Measured on an RTX
3060 with gemma4 12B and two slots: tool-call decoding 33–53% faster, free prose 13%, a whole turn
12–20%, for 0.56 GB of GPU memory. It is on in the env template, through the four
`LLAMA_ARG_SPEC_*` keys llama-server reads itself.

## Memory on the card

The context is cheap on the card: the model's sliding-window layers hold a fixed window, and only the
rest grow with it, about 213 MiB per 16,384 tokens of total context, all of it reserved at launch. With
two slots of 34,816 tokens, the draft head and the 1800-token image budget, the server holds about 9,500 MiB
of an RTX 3060's 12,288 once it has read an image, which leaves room for an image-generation job beside it
(tks-gpu admits one only when its budget and the broker's headroom are free). Whisper and Kokoro, when the speech service shares the card, take about
1,150 MiB idle and 1,670 MiB transcribing and speaking at once. Measured with all of it at once (a
screenshot read at a 13,500-token prompt while speech transcribed and spoke; with the 1800-token
budget, a five-image message in one slot and a screenshot in the other while speech ran, the card
peaks at 11,873 MiB):

| Total context | Peak with speech | |
|---|---|---|
| 65,536 | 11,559 MiB | fits |
| 86,016 | 11,833 MiB | fits; leaves no room for an image job |
| 98,304 | 11,955 MiB | whisper runs out of memory |
| 131,072 | over 12,288 MiB | whisper and the server run out of memory |

At 69,632 (the template's setting) the server settles at 9,481 MiB after requests, and a 512x512 picture job drawing
beside it takes the card to 11,031 MiB.

Whichever of the two loads last is the one that fails, which is usually speech: it starts on demand
and unloads when idle. A third slot does not fit beside speech.

## Images

`tools/vision-check/` measures what follows; run it after a change to the model, its projector or the
budget. Every image takes the same number of tokens, `LLAMA_ARG_IMAGE_MIN_TOKENS` and `..._MAX_TOKENS` held
equal: llama.cpp resizes it and cuts it into that many patches, whatever its size. Measured over 22
screenshots with 111 random values the model was asked for (server consoles, config files, dialogs,
tables of addresses, an IDE, phone chats, lists and settings), on two assistants' real prompts:

| Tokens an image | Values exact | Consoles | Config files | Phone, chat, table, dialog |
|---|---|---|---|---|
| 560 | 70% | 42% | 26% | 94-100% |
| 1,120 | 84% | 64% | 66% | 83-100% |
| 1,500 | 91% | 72% | 97% | 100% |
| 1,800 | 94% | 80% | 96% | 100% |
| 2,240 | 91% | 73% | 96% | 96-100% |

A turn takes the same time at every one of them. Ordinary text reads at any budget; small desktop text
is where the budget matters, and is not exact at any. A minimum below the maximum lets llama.cpp size
an image's tokens by its pixels, which gives a large desktop screenshot, whose text is smallest, the
fewest. The model reads a value it cannot make out as a plausible one, often a product's default, and
says nothing of it.
