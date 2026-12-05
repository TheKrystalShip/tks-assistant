# The model server

`tks-model-server` is the organization's language model: one llama.cpp `llama-server` holding the chat
model that answers every assistant turn on its host. It names no product. The harness beside it reaches
it as `Llm:Provider=LlamaCpp` at `Llm:Endpoint` on loopback, and no plugin knows a model server exists.
Beside it, `tks-embedding-server` serves the embedding model the harness finds memory by meaning with
("The embedding router" below).

```bash
./deploy/model-server/setup.sh     # ONCE per host. Asks for sudo. Idempotent, re-runnable.
./deploy/model-server/deploy.sh    # every deploy. NO sudo, NO prompts.
```

`setup.sh` seeds `/etc/tks-model-server/tks-model-server.env` from `tks-model-server.env.example`,
puts the two units in the user-owned `/etc/tks-model-server/systemd/` with `/etc/systemd/system/` symlinked
to them, makes `/var/lib/llama/models` yours, installs a polkit grant scoped to the units, and enables them.
`deploy.sh` fetches any missing model (`fetch-models.sh`), refreshes the units, restarts each server only
when what it reads changed (the chat model's unit or env file; the router's unit or the key file), and
waits for both to answer `/health`. A packaged host gets the same files
from the `tks-model-server` package (`../../packaging/model-server/`).

The binary is llama.cpp's own `/usr/bin/llama-server`, from the package manager: `llama-cpp`, with
`ggml-cuda` on a host with an NVIDIA card (`ggml-vulkan` and `ggml-hip` on others). Neither is a hard
dependency of the package, which names them as optional.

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
rest grow with it, about 213 MiB per 16,384 tokens of total context, all of it reserved at launch. The
step (`-ub`) is not: each step's working memory is reserved at launch for the largest step, and the step
must hold a whole image (see "Images"). Measured on an RTX 3060 (11,960 MiB usable) with two slots of
34,816 tokens and the draft head, after reading images:

| Image budget | `-ub` | Server |
|---|---|---|
| 512 | 512 | 9,480 MiB |
| 1,120 | 1,280 | 9,940 MiB |
| 1,800 | 2,048 | 10,490 MiB |

The template runs 1,120 on a 1,280 step. tks-gpu reserves 10,136 MiB for the server (its peak and a
margin) and 128 MiB of headroom, which leaves 1,696 MiB for its queued tenants: speech (1,488 MiB) or
the embedding model (544 MiB) beside the language model, never both, and the broker unloads the
embedding model when speech needs the room. Image generation (2,114 MiB) does not fit beside the
language model, and the broker refuses it while the server holds the card.

## Images

`tools/vision-check/` measures what follows; run it after a change to the model, its projector, the
budget or llama.cpp. Every image takes the same number of tokens, `LLAMA_ARG_IMAGE_MIN_TOKENS` and
`..._MAX_TOKENS` held equal: llama.cpp resizes it and cuts it into that many patches, whatever its size.
Gemma 4 attends across an image's tokens both ways, so llama.cpp reads an image in one step: it shrinks a
budget above `-ub` to fit, and aborts on an image that comes out larger than `-ub`, which an image does by
a few percent over its budget (1,172 tokens at 1,120). Measured over 22 screenshots with 111 random
values the model was asked for (server consoles, config files, dialogs, tables of addresses, an IDE,
phone chats, lists and settings), one run each:

| Tokens an image | Values exact | Consoles | Config files | Phone, chat, table, dialog |
|---|---|---|---|---|
| 512 | 64% | 30% | 13% | 62-100% |
| 1,120 | 87% | 70% | 73% | 100% |
| 1,800 | 90% | 73% | 87% | 100% |

A turn takes about the same time at each of them (median 1.6 s, 2.2 s and 2.9 s). Ordinary text reads at any budget; small desktop text
is where the budget matters, and is not exact at any. A minimum below the maximum lets llama.cpp size
an image's tokens by its pixels, which gives a large desktop screenshot, whose text is smallest, the
fewest. The model reads a value it cannot make out as a plausible one, often a product's default, and
says nothing of it.

## The embedding router

`tks-embedding-server` is a `llama-server` in router mode on `127.0.0.1:8084`, asking for the same keys
as the model server. It serves every GGUF in `/var/lib/llama/models/embedding/` under its file name
without the extension, loads one when a request names it, and unloads it on `POST /models/unload`;
`fetch-models.sh` puts EmbeddingGemma 2 there (`embeddinggemma-2-q8_0`). The harness is its one client
(`Llm:Embedding`): it holds the card for it through tks-gpu as the queued tenant `embedding`, which keeps
the model loaded between embeddings and unloads it when the broker asks for the memory back. The next
embedding loads it again, in about a second.

The loaded model takes 515 MiB at its peak, with a context and step of 2,048 tokens. It reads its whole
input in one step, so an input longer than the step is refused (the server stays up); the harness cuts
what it sends to `Llm:Embedding:MaxInputChars`. Measured against the suite's memory cases, the scores
are EmbeddingGemma 2's on the phone: an entry a request needs 0.70 to 0.80, the nearest entry of a
request that needs none 0.64 at most.
