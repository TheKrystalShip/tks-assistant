# The set

Ten conversations between one invented person and their assistant: a bathroom, a trip, a server's disks, a deposit, a stall, a script, a dog, a new job, a car, and one of this and that. Everything in them is
made up: the people, the shops, the numbers, the pages.

| | |
|---|---|
| `conversations/` | one file each |
| `results/` | the long pages, logs and papers their tool calls answered with, written by `results.py` from fixed seeds |
| `questions.json` | the questions and the right answers |
| `agent.md` | the instructions of the personal assistant, so that a request here is as long as a real one |

## A conversation

```
# c03 The home server's disks          its id and title
@ 2026-11-02 19:10                     when it begins
> the server beeps                     what the person wrote, one line
! read {"path":"/x.txt"} < smart.txt   a call, answered with results/smart.txt
! web_search {"query":"..."}           a call, answered with the lines below it, up to </search_results>
Any other line is the assistant's reply.
@ 2026-11-12 20:30                     from here on, the turns a fold keeps word for word
```

## A question

| Field | |
|---|---|
| `kind` | `name`, `number`, `decision` (why something was chosen or turned down), `correction` (a value that was changed later), `open` (what was still to be done or asked), `other` (what was tried and failed, how the person wants something done) |
| `turns` | the turns that hold the answer, all of them in the folded part |
| `ask` | what the person writes next |
| `said` | the right answer, for a reader |
| `holds` | patterns a right answer matches, every one of them |
| `old` | a pattern of the value that was corrected |

## The other two sets

Both have the same form.

- **`../held-out/` decides.** Eight conversations (a dinghy, a hip operation, a choir's concert, a novel, mugs sold by post, a handball team, a public exam, solar panels) written by an author who saw this page, the check
  and two conversations of this set, and neither an instruction for a summary nor any result.
- **`../second-set/`** has five (an allotment, a building's president, a half marathon, a great-grandfather, bees), written by the author of the instruction of `SummaryOnPrefix` after the instruction was.

An instruction that is improved by reading the answers of a set is judged by another, and an author who knows the instruction does not write the set that judges it. Once the held-out answers have been used to change an
instruction, a new set takes their place.

`summary-check check` holds a set to its own rules: the turns a question names hold its answer, and the part that is kept does not. For a number only what was said is looked at in the kept part, since a page of
figures holds nearly any number.
