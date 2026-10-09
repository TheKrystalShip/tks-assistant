# The model server

`tks-model-server` is the organization's language model: one llama.cpp `llama-server` holding the chat
model that every assistant on the network talks to. It names no product. An assistant reaches it as
`Llm:Provider=LlamaCpp` at `Llm:Endpoint`, and nothing in one assistant knows another shares it.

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

On `127.0.0.1` the server serves its own machine. To serve assistants on other machines it listens on
`LLAMA_ARG_HOST=0.0.0.0`, and two things then stand between it and the network:

- **A key per assistant.** `/etc/tks-model-server/api-keys` holds one key per line, each under a
  `#` comment naming the assistant that presents it, so one can be withdrawn without the others.
  setup.sh creates it empty and nothing here writes a key; an administrator adds one as the env
  template shows, restarts the server (deploy.sh does, when the file changed), and gives it to that
  assistant as `Llm:LlamaCpp:ApiKey`. With a key in the file every caller presents one, loopback
  included; `/health` alone answers without. deploy.sh refuses a listener beyond loopback with no
  key in the file.
- **The firewall.** `TKS_MODEL_SERVER_ALLOW_FROM` names the machines allowed to reach the port, and
  setup.sh admits each through ufw. On a host whose firewall is its only perimeter, the key alone is
  not the boundary. A machine dropped from the list keeps its rule until `ufw delete` removes it.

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

With two slots of 16,384 tokens and the draft head, the server holds 9.1 GB of an RTX 3060's
11.9 GB. Whisper and Kokoro, when the speech service shares the card, take about 1.2 GB more: 10.8 GB
at peak with both families' turns, a long spoken reply and a transcription at once. A third slot does
not fit beside speech.
