# What came out

Gemma 4 12B (Google's QAT Q4_0 file) on an RTX 3080 Ti, the live server's flags, December 2026, three seeds a side. The rows are in `results/`. Every answer that its patterns called wrong or `look` was read by a person;
`by-hand.json` holds the verdicts that changed.

## What a summary forgets

Right answers, a seed after the other. Both ways fold the same turns and keep the same ones.

| | The conversation whole | A request of its own (`own`) | Asked for in the conversation (`prefix`) |
|---|---|---|---|
| The set, 78 questions that count | 78, 78, 76 | 55, 52, 53 | 65, 63, 63 |
| The held-out set, 40 questions | 39, 40, 40 | 26, 25, 26 | 28, 33, 27 |

**The held-out set decides.** The first instruction for the conversation listed the headings alone and got 51 where a request of its own got 55, one seed (`results/tries/`). It was rewritten after reading those answers and names the kinds of
detail that the set asks for, so the set flatters it. The held-out conversations were written after that instruction and their labels before any run.

By conversation, the three seeds together: a summary asked for in the conversation is ahead in eight of the ten and in three of the five, and behind in the others.

| Held-out, of 24 | A request of its own | In the conversation |
|---|---|---|
| h01 The allotment | 17 | 16 |
| h02 The building's president | 10 | 19 |
| h03 The half marathon | 15 | 19 |
| h04 Great-grandfather's papers | 19 | 21 |
| h05 Uncle's bees | 16 | 13 |

By kind, both sets together, of what could be right in three seeds:

| | A request of its own | In the conversation |
|---|---|---|
| name, 63 | 32 | 48 |
| number, 81 | 64 | 71 |
| decision, 69 | 37 | 53 |
| correction, 66 | 55 | 54 |
| open, 45 | 38 | 39 |
| other, 30 | 11 | 14 |

- **Details are gone either way:** a third of them with a request of its own, a fifth to a quarter when asked for in the conversation. What was tried and failed, and how the person wants something done, is lost most.
- **A corrected value can come back.** In h05 the way in the conversation wrote the old date of a treatment into all three summaries, once beside the new one and twice in place of it, and the answer then gave the old date as a fact. The
  request of its own did so in none of the three.
- **The gain may lie in the words rather than in the place.** The request of its own keeps OpenCode's template; the same words in it were not tried.
- **A second summary, written over a first, was not measured** on either side.

## What a summary costs

The median, from the same state of the server: it holds the conversation as its last turn left it.

| | The set: a request of its own | in the conversation | Held-out: a request of its own | in the conversation |
|---|---|---|---|---|
| The summary reads, tokens | 5,322 | 349 | 4,643 | 315 |
| It writes | 634 | 649 | 576 | 599 |
| It takes | 6.9 s | 7.0 s | 6.5 s | 6.6 s |
| The next turn reads, tokens | 25,812 | 60 | 22,137 | 60 |
| Both together | 16.3 s | 7.0 s | 14.3 s | 6.7 s |

The gain is the next turn's: the conversation keeps its place. It keeps it as long as the instruction and the summary together stay within what the server's sliding window can step back over, about 1,280 tokens. They came
to 1,138 at most in 45 summaries, and all 45 kept it.

## A long turn that has to be cleared

Sixty pages, each fetched by a request of its own, then eight questions about them. A mark of 1 clears as far as it must and keeps nothing.

| Mark | Text changed above the newest messages | Tokens read | Seconds | The turns after it: tokens read | Seconds |
|---|---|---|---|---|---|
| 1 | 35, 35, 35 times | 1.04 million | 404, 396, 396 | 50,968, 50,855, 50,849 | 24, 23, 22 |
| 0.75 | 6, 5, 5 | 198, 173, 173 thousand | 89, 77, 77 | 32,492, 666, 681 | 27, 6, 6 |
| 0.6 | 5, 5, 5 | 173, 171, 171 thousand | 78, 77, 76 | 661, 661, 655 | 6, 5, 5 |
| 0.5 | 5, 5, 5 | 173, 171, 171 thousand | 78, 75, 75 | 661, 661, 655 | 6, 5, 5 |

- **Clearing to a mark reads a sixth of the tokens and takes a fifth of the time.** Which mark matters little here: the newest messages, which are never cleared, already fill about half of the budget with these pages, so 0.5 clears just what
  0.6 does.
- **The model seldom opens what was cleared, whatever the mark.** Of the questions about a cleared page it opened the result in one run of twelve, the first of 0.75, and there for every question once it had done so for the first. In the other
  eleven it said that it did not know, or gave a figure that belongs to another village.
- **Other words for a cleared result do not mend that.** The same request with three wordings, eight questions and three seeds each: the live one was opened or its page fetched again in 0 of 24, "no longer shown to you, before you say anything
  of it read it again" in 2, "what it said is not here, call read first" in 3.

## Patterns that were narrower than their label

The labels' answers are as they were written. Widened after a right answer was called wrong: c06-4 (names the dogs), c07-8 ("irritates"), c08-7 ("3-month"), h03-4 ("roll"), h05-2 ("only 6°C"), h05-6 ("19kg"). c07-2 and c08-3
do not count: the model misses them with the conversation whole.
