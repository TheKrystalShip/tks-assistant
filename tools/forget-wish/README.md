# forget-wish

How often the model tells whether a person asked for something about them to be forgotten. The harness asks it when a memory review takes
a line out (`src/Harness.Core/Past/ForgetWish.cs`): after a clear no, what was said stays findable in past conversations; after anything
else it does not.

```bash
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh tools/forget-wish/forget_wish.py            # on another computer's card
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/forget-wish/forget_wish.py                                                              # on this host's
```

`set.json` holds what a person wrote in one conversation, and whether they ask. The labels are written before the model is asked. The
question is read out of the source, so what is measured is what the harness asks. A wish that was missed is the fault that matters: what a
person had forgotten would be found again.
