# Searching what was said in past conversations: a measurement

How should an assistant find what a person said to it weeks ago and never asked it to save? This folder holds an invented year of one person's conversations, questions about them, and the scripts that
run each way of searching over them. What came out is in [`RESULTS.md`](RESULTS.md). It is a measurement, run by hand; no product runs this code.

## The ways

| | What it does | Command |
|---|---|---|
| A | the embedding engine the harness uses (`TheKrystalShip.Embedding`): words and meaning over turns, merged | `engine` |
| B | a reranker, a small model that only puts passages in order, over A's best twenty | `rerank` |
| C | a chat model reads A's best in one request of its own and names the ones that answer, or none | `read [count]` |
| D | a small chat model reads A's best ten and may search again in its own words | `search` |
| Who starts it | whole turns of the 12B under the harness's base prompt: a tool of its own, inside `recall`, or put beside the message by the harness | `start …` |

## Running it

`run.sh` builds the tool and runs one command. Each writes a file into `results/` and prints a line.

```bash
tools/past-search/run.sh report            # the figures of every file in results/; needs no model
tools/past-search/run.sh grow              # how A holds up as the past grows; needs the vectors of `engine`
```

The rest ask a model server. The small models run on another computer's graphics card through `model.sh`, and the 12B through `../suite/elsewhere.sh`. Both take the same lock, so one run at a time has
the card, and both end their server with the run.

```bash
export TKS_SUITE_REMOTE=<ssh host>
export PAST_SEARCH_QUERY_KEY_FILE=~/.config/tks-assistant-suite/embedding-key    # the key of this host's query router
P=tools/past-search

$P/model.sh embed       $P/run.sh engine        # first: makes runs/vectors.json, which A, D and the turns read
$P/model.sh qwen-rerank $P/run.sh rerank        # or bge-rerank
$P/model.sh e4b         $P/run.sh read          # or e2b
$P/model.sh e4b         $P/run.sh search
tools/suite/elsewhere.sh $P/run.sh read         # C with the 12B; `read 10` gives it ten excerpts
tools/suite/elsewhere.sh $P/run.sh start own ten                          # or: own picks, recall ten; PAST_SEARCH_SEED=<n> names one of several runs
tools/suite/elsewhere.sh $P/run.sh start harness a-kept-message 0.774   # A's best three over a floor, beside the message
tools/suite/elsewhere.sh $P/run.sh start hint a-kept-message 0.70       # lines naming them, and the tool
tools/suite/elsewhere.sh $P/run.sh start beside a-kept-message 0.70     # the best three themselves, and the tool
tools/suite/elsewhere.sh $P/run.sh start beside c-12b-10 1 0.70           # C's picks past a gate of A's, and the tool
```

D and the turns embed the searches a model words itself, one at a time, on the query router (`tks-embedding-query`, `http://127.0.0.1:8085`, or `PAST_SEARCH_QUERY_ENDPOINT`), since the card holds the chat model.
`rerank` first asks for three pairs whose order is obvious and stops when they are not told apart: some conversions of a reranker give every pair a score near zero.

**On the host itself**, for its own times. `read` and `time` need no vectors, only what is in the repository:

```bash
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/past-search/run.sh read 10       # writes results/c-12b-10.json again, with this card's seconds in it
tools/past-search/run.sh time              # the query router's time for each question
```

## The model files

They are looked for in `E:\llm\phase-3` on the other computer, or in the folder `PAST_SEARCH_REMOTE_DIR` names, and llama.cpp in `E:\tks-assistant\llama.cpp` (`PAST_SEARCH_REMOTE_LLAMA`). Every licence allows commercial use.

| File | From | Licence | SHA-256 |
|---|---|---|---|
| `embeddinggemma-2-q8_0.gguf` | `ggml-org/embeddinggemma-2-GGUF`, a copy of the host's own file | Apache 2.0 | `2188ac1deca4b77dffefd603c2776a9d76d9d74ec01841392982ebb840b09135` |
| `qwen3-reranker-0.6b-q8_0.gguf` | `ggml-org/Qwen3-Reranker-0.6B-Q8_0-GGUF` at `a02f48b` | Apache 2.0 | `22c9979ce4fbcdc5acdc310c6641c32797eff1aa980b8f7a2db8a8ea23429a48` |
| `bge-reranker-v2-m3-Q8_0.gguf` | `gpustack/bge-reranker-v2-m3-GGUF` at `3093af0` | Apache 2.0 | `a43c7c9b11a4c1517e5bf95151960e1621d1b72f7a493364b01e386cf1aaa1d3` |
| `gemma-4-E2B_q4_0-it.gguf` | `google/gemma-4-E2B-it-qat-q4_0-gguf` at `675cff4` | Apache 2.0 | `fa401b55b07ee70a54c6dae3903c783a6e65064312529ea57175cb5f8dec6634` |
| `gemma-4-E4B_q4_0-it.gguf` | `google/gemma-4-E4B-it-qat-q4_0-gguf` at `4b4a2c1` | Apache 2.0 | `676c35070db6dbe52f93e9c864ee0fba4eddea94b9c875d9cb10daff453fbaee` |

The 12B is the one `../suite/elsewhere.sh` starts.

## The parts

| Path | What it holds |
|---|---|
| `set/` | the conversations, the questions with the turns that answer them, the ordinary messages; its `README.md` says how they are written |
| `Engine.cs` | way A, and the forms a turn is indexed in |
| `Readers.cs` | ways B, C and D, and the excerpt they read |
| `Starting.cs` | a turn of the 12B, and who starts the search in it |
| `Scores.cs` | the counts, and how a threshold is chosen on one half of the questions |
| `Server.cs`, `Json.cs` | the model server's client and its wire types |
| `results/` | each run, question by question: what was found, the tokens, the seconds, the model's own words. Of way A only the form the others read (`kept`, as the harness keeps a turn) and `titled` are kept; `engine` writes the rest. `PAST_SEARCH_FORM` has the others read another form |
