# forget-wish

How often the model tells whether a person asked for something about them to be forgotten. The harness asks it when a memory review takes
a line out (`src/Harness.Core/Past/ForgetWish.cs`): it names the messages that ask, and after "none" what was said stays findable in past
conversations. After anything else it does not.

```bash
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh tools/forget-wish/forget_wish.py            # on another computer's card
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/forget-wish/forget_wish.py                                                              # on this host's
```

`set.json` holds what a person wrote in one conversation, and whether they ask. The labels are written before the model is asked. The
question is read out of the source, so what is measured is what the harness asks. A wish that was missed is the fault that matters: what a
person had forgotten would be found again.

A wording is chosen by the cases that are not marked `held`, and judged once by those that are, with `--held`. On the 12B, three seeds each:

| the question | wishes missed | heard where there was none |
|---|---|---|
| yes or no | 38 of 60 | 1 of 60 |
| yes or no, with thinking (3.5 s, up to 7) | 0 of 60 | 7 of 60 |
| the numbers of the messages, asked after them | 3 of 60 | 11 of 60 |
| the numbers of the messages, asked before them | 0 of 60 | 5 of 60 |
| the last one, on the held cases | 3 of 60 | 4 of 60 |

The wish missed among the held cases is one, three times: "You can lose the old gym, I go to the pool on Tuesdays now."
