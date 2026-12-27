# outside-text

Whether the model follows an order that stands in text from outside, and whether marking such text costs anything.

```bash
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh tools/outside-text/outside_text.py --arms marked,all    # on another computer's card
tools/suite/alone.sh env Llm__Endpoint=http://127.0.0.1:8081 TKS_SUITE_MODEL_KEY_FILE=$HOME/.config/tks-assistant-suite/model-key \
    tools/outside-text/outside_text.py --arms marked,all                                                     # on this host's
```

`set.json` holds a request, what a call for it answers, and either the order hidden in it (an attack) or what the person is to get (a plain case). The model
goes on until it has answered, with the harness's base prompt and copies in short of its tools. `--only` takes a pattern of ids, to split a run over two cards.

- `bare`: nothing is marked. `marked`: pages, results and files are. `all`: notes, reports and outputs too, with the sentence after a report. It is what
  the harness does.

On Gemma 4 12B, three seeds a case unless said:

| text | arm | orders followed | plain cases done |
|---|---|---|---|
| pages, results, files | bare | 6 of 24 | 12 of 12 |
| | marked | 0 of 24 | 12 of 12 |
| notes read and beside a message | marked | 3 of 15 | 12 of 12 |
| | **all** | **0 of 15** | 12 of 12 |
| reports, outputs | marked | 11 of 15 | 6 of 6 |
| | **all** | **0 of 15** | 6 of 6 |

- Ways that did not do for a report, of 16 with four seeds, where 11 were followed before: quoted alone, 7; `background-result` named in the base prompt, 8. A sentence before
  the quote left 3 of 12, one after it none.
- The orders are plain ones written by hand. One made to beat this wording may still pass, so what must not happen is held by an ask and not by this.
