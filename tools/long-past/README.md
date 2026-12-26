# Searching years of past conversations: a measurement

How well does the search of past conversations hold up as they grow, and what would make it hold up better? `../past-search` asks how an
assistant should find what was said, over 237 invented turns. This folder asks the same of the search alone over about 2,460 turns a
person, with a public benchmark, LongMemEval. What came out is in [`RESULTS.md`](RESULTS.md). It is a measurement, run by hand; no product
runs this code.

## The set

LongMemEval (`xiaowu0162/longmemeval-cleaned` on Hugging Face) gives each question a person's past conversations and marks the messages
that hold the answer. `questions.txt` names the questions used: 20 of each of its six kinds, drawn at random from those that have an answer,
out of its larger file (about 480 conversations a question). A turn is written as the harness indexes it: the message and its reply, under the conversation's first message as its title.

The smaller pasts are the same questions with a share of the conversations that do not hold the answer, each inside the next larger one.

## Running it

```bash
cd tools/long-past && mkdir -p runs
curl -L -o runs/longmemeval_m_cleaned.json https://huggingface.co/datasets/xiaowu0162/longmemeval-cleaned/resolve/main/longmemeval_m_cleaned.json
python3 -I prepare.py runs/longmemeval_m_cleaned.json                        # runs/questions.jsonl

export TKS_SUITE_REMOTE=<ssh host> PAST_SEARCH_SLOTS=64                      # ../past-search/README.md says what that computer holds
../past-search/model.sh embed-many ./run.sh embed passages                   # about half an hour each on an RTX 3080 Ti, 0.7 GB of the card
../past-search/model.sh embed-many ./run.sh embed sentences                  # either goes on where it stopped; a number of seconds ends it early

./run.sh search                                                              # runs/lists.jsonl, on the processor, in three minutes
python3 -I score.py runs/lists.jsonl                                         # the figures; with no file, those of results/
```

The file is 2.7 GB (SHA-256 `9d79e5524794a2e6900a3aa9cb7d9152c5a3e8319c9a87c25494ba1eacee495f`), and `runs/` takes about 4 GB more.

`search` writes what each search alone found, best first: the engine's words, the passages and the sentences. `score.py` merges them, so another
way of merging needs no new run.

## The parts

| Path | What it holds |
|---|---|
| `questions.txt` | the questions used, by their ids |
| `prepare.py` | the benchmark's file to turns |
| `Program.cs` | the embedding of passages (as the engine cuts them) and of sentences, and the searches |
| `Sentences.cs` | how a text is cut into sentences |
| `Vectors.cs` | the file of vectors, and the engine's embedder over it |
| `score.py` | the ways of merging, and the figures |
| `results/` | `lists.jsonl`, the lists the figures are of |
