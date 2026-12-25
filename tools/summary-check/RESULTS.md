# What came out

Gemma 4 12B (Google's QAT Q4_0 file) on an RTX 3080 Ti, the live server's flags, December 2026, three seeds a side. The rows are in `results/`. Every answer that its patterns called wrong or `look` was read by the agent that ran them;
`by-hand.json` holds the verdicts that changed.

## What a summary forgets

Right answers, a seed after the other. Every way folds the same turns and keeps the same ones. A request of its own (`own`) and one asked for in the conversation (`prefix`) say what to keep in the same words. A request of its own with OpenCode's template
and rules (`opencode`) stands beside them.

| | The conversation whole | Its own, OpenCode's words (`opencode`) | Asked for in the conversation (`prefix`) | A request of its own (`own`) |
|---|---|---|---|---|
| **The held-out set, 55 questions that count** | 55 (one seed) | **35, 39, 38** | **44, 43, 43** | **50, 45, 46** |
| The held-out set, folded twice | | 40, 37, 42 | 42, 43, 43 | 48, 45, 49 |
| The set, 78 questions | 78, 78, 76 | 55, 52, 53 | 65, 63, 63 | |
| The second set, 40 questions | 39, 40, 40 | 26, 25, 26 | 28, 33, 27 | |

**The held-out set decides.** The first instruction for the conversation listed the headings alone and got 51 of the set's 78 where OpenCode's words got 55, one seed (`results/tries/`). It was rewritten after reading those answers and names the
kinds of detail that the set asks for, so the set flatters it, and its author wrote the second set. The held-out set comes from an author who knew neither the instruction nor a result, and neither a label nor a pattern of
it was changed after the first run.

- **The control** misses 9 of its 64 questions. They were read: the answers are wrong, not the patterns. Counted with those nine, it is 35, 41, 39 with OpenCode's words against 48, 47, 46 in the conversation, of 64.
- **Read generously** (a battery that "does not pay" for one that needs eighteen years, "thanks for her service" for the funeral), OpenCode's words get 36, 40, 40 of the 55.

**The words make the gain, not the place.** The request of its own answers most: 141 of 165 over the three seeds, against 130 in the conversation and 112 with OpenCode's words. With the runs folded twice it is 283 of 330 against 258 in the conversation; it is
ahead in seven of the eight conversations and one answer behind in the other. It ran on the held-out set alone.

By conversation and by kind, the held-out set folded once, three seeds together:

| | Its own, OpenCode's words | In the conversation | A request of its own |
|---|---|---|---|
| n01 The old dinghy, of 21 | 15 | 16 | 15 |
| n02 Dad's new hip, of 24 | 14 | 19 | 20 |
| n03 The choir's spring concert, of 21 | 16 | 17 | 20 |
| n04 The second draft, of 15 | 7 | 11 | 10 |
| n05 Mugs by post, of 24 | 16 | 18 | 22 |
| n06 The under-twelves, of 21 | 18 | 16 | 19 |
| n07 The library's exam, of 18 | 14 | 14 | 17 |
| n08 Panels on the roof, of 21 | 12 | 19 | 18 |
| name, of 24 | 16 | 21 | 18 |
| number, of 33 | 24 | 27 | 31 |
| decision, of 27 | 11 | 21 | 22 |
| correction, of 36 | 32 | 32 | 35 |
| open, of 24 | 24 | 21 | 24 |
| other, of 21 | 5 | 8 | 11 |

Details are gone every way: a third of them with OpenCode's words, a fifth when asked for in the conversation, a seventh with a request of its own.

**What was tried and did not work is lost most.** Ten questions of the held-out and the second set ask for it ("Noelia swears by flashcards. should I give it a go?", after 400 cards of which 30 stuck). OpenCode's words answer none of 30, in the conversation 4 of 30, a
request of its own 5 of the 15 it was asked. How the person wants a thing done is mostly kept: of five such questions in the second set, 13 of 15 in the conversation and 11 of 15 with OpenCode's words.

## A value the person corrected

Right answers, and how often the old value was given as a fact, three seeds together:

| | Its own, OpenCode's words | In the conversation | A request of its own |
|---|---|---|---|
| Held-out, of 36 | 32, old value 2 times | 32, none | 35, 1 |
| Held-out folded twice, of 36 | 35, none | 32, 2 | 36, none |
| The set, of 42 (old values: of all 48) | 35, 3 | 37, 3 | |
| The second set, of 24 | 20, none | 17, 4 | |

(In the set the old values are counted over all its corrections, two of which do not count as questions.)

**Folded twice in the conversation, the old value stays in the summary itself.** The first summary holds the old date and the old price, and the correction comes after it. The second summary then gives the exam's old date in two runs of three, once beside
the new one, and the panels' old price as the price in two of three. A request of its own with the same words has the value that holds in all six.

## A summary written over a summary

The older half of what is folded is folded first, the conversation goes on, and then all of it is folded over that summary. The questions answered in the older half, three seeds together, of 66:

| | Its own, OpenCode's words | In the conversation | A request of its own |
|---|---|---|---|
| Folded once | 32 | 48 | 55 |
| Folded twice | 36 | 51 | 51 |

**The second summary loses nothing that shows here**, on any side: each of the two has half as much to fold, which may make up for the detail that passes through both. What it does to a corrected value stands above.

## What a summary costs

The median, from the same state of the server: it holds the conversation as its last turn left it.

| | Held-out: its own, OpenCode's words | in the conversation | a request of its own | The set: its own, OpenCode's words | in the conversation |
|---|---|---|---|---|---|
| The summary reads, tokens | 4,138 | 352 | 3,880 | 5,322 | 349 |
| It writes | 612 | 666 | 760 | 634 | 649 |
| It takes | 6.4 s | 7.3 s | 8.3 s | 6.9 s | 7.0 s |
| The next turn reads, tokens | 21,912 | 60 | 21,912 | 25,812 | 60 |
| Reading that takes | 7.4 s | 0.0 s | 7.8 s | | |
| Both together | 14.0 s | 7.3 s | 16.1 s | 16.3 s | 7.0 s |

In the second set the two together take 14.3 s and 6.7 s. In every run of the three sets folded once the way in the conversation takes between 41 and 55 percent of the time OpenCode's words take. The second of two summaries takes 11.0 s, 6.9 s and 11.4 s
with its next turn. The summary is written while the conversation is idle; the person waits for the reading, once a summary, unless a warm-up has read it before.

The gain is the next turn's: the conversation keeps its place. It keeps it as long as the instruction and the summary together stay within what the server's sliding window can step back over, about 1,280 tokens. They came
to 1,187 at most in 69 summaries, and to 1,264 in 24 that were written over an earlier one, and all of them kept it.

## A long turn that has to be cleared

Sixty pages, each fetched by a request of its own, then eight questions about them. A mark of 1 clears as far as it must and keeps nothing.

| Mark | Text changed above the newest messages | Tokens read | Seconds | The turns after it: tokens read | Seconds | Right, of 8 | Questions for which a cleared result was opened |
|---|---|---|---|---|---|---|---|
| 1 | 35, 35, 35 times | 1.04 million | 404, 396, 396 | 50,968, 50,855, 50,849 | 24, 23, 22 | 2, 2, 2 | 0, 0, 0 |
| 0.75 | 6, 5, 5 | 198, 173, 173 thousand | 89, 77, 77 | 32,492, 666, 681 | 27, 6, 6 | 7, 2, 2 | 8, 0, 0 |
| 0.6 | 5, 5, 5 | 173, 171, 171 thousand | 78, 77, 76 | 661, 661, 655 | 6, 5, 5 | 2, 2, 2 | 0, 0, 0 |
| 0.5 | 5, 5, 5 | 173, 171, 171 thousand | 78, 75, 75 | 661, 661, 655 | 6, 5, 5 | 2, 2, 2 | 0, 0, 0 |

**Where the time goes.** A request whose text changed above the newest messages is read from its first token: the server held nothing of any of them.

| Mark | Requests read whole | Their tokens | Their seconds | The other requests | Their tokens | Their seconds |
|---|---|---|---|---|---|---|
| 1 | 35 | 1,007 thousand | 379 to 385 | 26 to 28 | 36 thousand | 17 to 19 |
| 0.6 | 5 | 96 thousand | 34 | 56 to 58 | 74 to 77 thousand | 42 to 44 |

**What it costs.** Cleared to 0.6, a request holds 12.5 of the pages whole on average, and 15.3 with a mark of 1. When the questions begin, the pages from 47 on stand whole in the one and from 46 on in the other, so the same two of the
eight questions can be answered from sight, and are. No question asks about page 46.

- **Which mark matters little here.** The newest messages, which are never cleared, already fill about half of the budget with these pages, so 0.5 clears just what 0.6 does.
- **The model seldom opens what was cleared, whatever the mark.** It did in one run of twelve, the first of 0.75, and there for every question once it had for the first. In the other eleven it said that it did not know, or gave a figure
  that belongs to another village.
- **Other words for a cleared result do not mend that.** The same request with three wordings, eight questions and three seeds each: the live one was opened or its page fetched again in 0 of 24, "no longer shown to you, before you say anything
  of it read it again" in 2, "what it said is not here, call read first" in 3.

## Patterns that were narrower than their label

In the set and the second set; the held-out set stands as it was written. The labels' answers are as they were written. Widened after a right answer was called wrong: c06-4 (names the dogs), c07-8 ("irritates"), c08-7 ("3-month"), h03-4 ("roll"), h05-2 ("only 6°C"), h05-6 ("19kg"). c07-2 and c08-3
do not count: the model misses them with the conversation whole.
