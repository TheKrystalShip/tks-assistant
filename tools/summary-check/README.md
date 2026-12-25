# What a summary forgets, and what making room costs

A long conversation is folded: the turns before the newest are written into a summary, and the assistant goes on from that. This tool measures what is lost on the way. Ten invented conversations are folded,
and then the person asks for things whose answers stood only in the folded part: names, numbers, decisions, corrections, what is still open. A second measurement runs one long turn that has to be cleared
to fit, and the turns after it. The harness runs in process with its own loop, store, fitter and compactor, against a real model server. It is run by hand; no product runs this code.

What came out is in [`RESULTS.md`](RESULTS.md); the conversations and their labels are in [`set/`](set/README.md), and in `second-set/` and `held-out/`. The held-out one judges a wording: its author knew neither the wording nor a result.

## Running it

```bash
C=tools/summary-check
$C/run.sh check                                                   # the set itself: labels, sizes; no model

export TKS_SUITE_REMOTE=<ssh host>
tools/suite/elsewhere.sh $C/run.sh ask --way whole --seed 1       # the control
tools/suite/elsewhere.sh $C/run.sh ask --way own --seed 1         # folded as the harness folds it
tools/suite/elsewhere.sh $C/run.sh ask --way own --words $C/words/opencode.txt --seed 1   # with other words for what a summary keeps
tools/suite/elsewhere.sh $C/run.sh ask --way own --twice --seed 1 # the older half folded first, then all of it over that summary
tools/suite/elsewhere.sh $C/run.sh turn --mark 0.6 --seed 1       # a long turn cleared down to a mark (ClearToFraction); 1: as far as it must be
$C/run.sh report $C/results/*.json                                # the figures, side by side; no model
```

`ask` writes `results/<way>-<seed>.json`: every summary, every answer, and what the server says each request cost. `--raw` keeps every request and answer whole beside it, in `results/raw/`, which stays out of
the repository. `--only c03` runs one conversation. `--set $C/held-out --out $C/results/held-out` asks the held-out set, and `report --set $C/held-out` reads it. `elsewhere.sh` has the card of another computer, one run at a time. 

**Another wording is tried from a file.** `--words` puts the file's text in the place of what the harness says a summary keeps (`ConversationCompactor.Template`), and the run is named for the file. `words/opencode.txt` is OpenCode's template and rules, the side
that the recorded runs stand against. A wording is judged on a set whose answers its author has not read ([`set/README.md`](set/README.md), "The other two sets").

## How an answer is judged

- **Every question is asked in the folded conversation as the person's next message**, in a turn that leaves nothing behind, so each question meets the same conversation. Every tool finds nothing, except that
  `read` opens the results of the conversation's own calls, as it does in a real one.
- **The control is the same question with the conversation whole.** A question counts only when the model answers it from the whole conversation in at least two of three runs, or in the one there is. What it cannot answer at all is not
  held against the summary.
- **An answer is right when it matches every pattern of its label.** Where a value was corrected in the conversation, an answer that names the old value too is marked `look`: it counts, and a person reads it. Where the reader finds otherwise than the patterns, `by-hand.json` beside the runs says so with the reason, and the report goes by that.
- **A figure that decides something comes from at least three seeds a side**, on one card.
- **Beside the kinds stand three counts:** the answers that give a corrected value's old one as a fact, and what is right of the questions answered in the older and in the newer half of what is folded. With `--twice` the older
  half has gone through two summaries.

## How time is measured

Every run starts from the same state of the server: it reads the conversation as the last turn left it, writes the summary, and then answers a next message with the conversation still
whole, since a summary written ahead is not yet due. What counts is the summary's requests together with what the next turn reads before its first word. The tokens read and those still held are the server's
own `prompt_n` and `cache_n`. Times compare only between runs on one card.

## The long turn

Sixty invented pages are fetched one after the other. The calls are scripted: each request goes to the server whole and one token is written, so its reading is real and both sides see the same pages. Then
the person asks about eight of the pages, most of them cleared by then, and the model answers for itself. The report says how often the text above the newest messages changed, what was read again, and how
often the model opened a cleared result or fetched its page again.

The labels are written before the first run and are not changed after it. A label that turns out wrong is said so in `RESULTS.md`.
