# memory-change

How well the model tells which saved lines a new one makes untrue. The harness asks it after each line `remember` saves
(`src/Harness.Core/Person/OutdatedLines.cs`), and gives each line it names a last day.

```bash
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh tools/memory-change/memory_change.py --all --full   # on another computer's card
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/memory-change/memory_change.py --all --full                                                    # on this host's
```

`set.json` holds a new line, the saved lines nearest to it, and for each whether it `ends` (all of it no longer holds) or `stands`: it is about
someone or something else, says the same, or only a part of it changed. The labels are written before the model is asked, and the question is read
out of the source. `--full` fills each case up to eight lines, as many as the harness takes at most. A line that is ended though it holds is the
fault that matters; one that is left is what happens without the question.

A wording is chosen by the cases that carry no mark. `--held` asks those no wording was chosen by, and `--fresh` those written after the wording
and its limit were settled. On the 12B:

| cases | lines a case | most tokens | left standing | wrongly ended, of the case's own lines |
|---|---|---|---|---|
| chosen by, 2 seeds | 1 to 3 | 2,048 | 0 of 28 | 0 of 84 |
| held, 3 seeds | 8 | 2,048 | 5 of 18 | 0 of 60 |
| held, 1 seed | 8 | 6,144 | 1 of 6 | 0 of 20 |
| **fresh, 3 seeds** | 8 | 6,144 | **2 of 30** | **1 of 57** |

None of the lines that fill a case was ever ended. The harness gives 4,096 tokens: no answer that ended by itself needed more than 3,485, so the
figures are the same. An answer takes about 9 s.

- Asked without reasoning, the model ends a line of which only a part changed, and the rest of it would be lost.
- A verdict for each line, with reasoning, runs to three times the tokens.
- **An answer cut short names no line.** With eight lines the reasoning needs more than 2,048 tokens for more than one case in four, and
  every line that was left standing was left by a cut.
- "Lives in Girona" was ended by a friend's move until the question said that a line that names nobody is about the person.
