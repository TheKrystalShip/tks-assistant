# What a summary forgets

A long conversation is folded: the turns before the newest are written into a summary, and the assistant goes on from that. This tool measures what is lost on the way. Ten invented conversations are folded,
and then the person asks for things whose answers stood only in the folded part: names, numbers, decisions, corrections, what is still open. The harness runs in process with its own loop, store, fitter
and compactor, against a real model server. It is run by hand; no product runs this code.

What came out is in [`RESULTS.md`](RESULTS.md); the conversations and their labels are in [`set/`](set/README.md).

## Running it

```bash
C=tools/summary-check
$C/run.sh check                                                   # the set itself: labels, sizes; no model

export TKS_SUITE_REMOTE=<ssh host>
tools/suite/elsewhere.sh $C/run.sh ask --way whole --seed 1       # the control
tools/suite/elsewhere.sh $C/run.sh ask --way today --seed 1       # the summary as the harness writes it
$C/run.sh report $C/results/*.json                                # the figures, side by side; no model
```

`ask` writes `results/<way>-<seed>.json`: every summary, every answer, and what the server says each request cost. `--raw` keeps every request and answer whole beside it, in `results/raw/`, which stays out of
the repository. `--only c03` runs one conversation. `elsewhere.sh` has the card of another computer, one run at a time.

## How an answer is judged

- **Every question is asked in the folded conversation as the person's next message**, in a turn that leaves nothing behind, so each question meets the same conversation. Every tool finds nothing, except that
  `read` opens the results of the conversation's own calls, as it does in a real one.
- **The control is the same question with the conversation whole.** A question counts only when the model answers it from the whole conversation in at least two of three runs. What it cannot answer at all is not
  held against the summary.
- **An answer is right when it matches every pattern of its label.** Where a value was corrected in the conversation, an answer that names the old value too is marked `look`: it counts, and a person reads it.
- **A figure that decides something comes from at least three seeds a side**, on one card.

The labels are written before the first run and are not changed after it. A label that turns out wrong is said so in `RESULTS.md`.
