# forget-wish

How often the model tells whether a person asked for a saved line to be forgotten. The harness asks it for each line a memory review takes
out (`src/Harness.Core/Past/ForgetWish.cs`): the question names the line and quotes what the person wrote, and the model reasons before it
answers yes or no. After a no, what was said stays findable in past conversations. After anything else it does not.

```bash
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh tools/forget-wish/forget_wish.py            # on another computer's card
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/forget-wish/forget_wish.py                                                              # on this host's
```

`set.json` holds what a person wrote in one conversation, and whether they ask. The labels are written before the model is asked. The
question is read out of the source, so what is measured is what the harness asks. A wish that was missed is the fault that matters: what a
person had forgotten would be found again.

`apart` in `set.json` pairs what was written in one case with the line of another it has nothing to do with: one old wish is not to count
for every line. A wording is chosen by the cases that are not marked `held`; `--held` asks the others, which the wording below has not been
asked. On the 12B, over the set of `57c3fe2`, which also held cases in other languages:

| the question | seeds | wishes missed | heard where there was none |
|---|---|---|---|
| whether they asked for anything to be forgotten: the numbers of the messages, asked before them | 3 | 0 of 60, 3 of 60 held | 5 of 60, and every wish about something else |
| whether they asked for this line: the numbers of the messages | 3 | 6 of 135 | 50 of 150 |
| the first, then whether the line is what they meant, in one word | 3 | 11 of 135 | 11 of 141 |
| this line, yes or no, with reasoning, and "a reminder they want deleted is not the saved line" | 1 | 4 of 29 | 0 of 20 |
| **this line, yes or no, with reasoning, and "when it is not clear, reply yes"** | 1 | 0 of 45 | 2 of 81 |

The last is what the harness asks: about 490 tokens and 5 s an answer, at most 2,048 tokens, which counts as asked. Without reasoning the
model misses wishes however it is asked. With it, it follows each rule to the letter: told that a reminder is something else, it takes the
saved line for a reminder. Six of its 87 pairs without a wish were not asked.
