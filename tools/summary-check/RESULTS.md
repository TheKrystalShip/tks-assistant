# What came out

Gemma 4 12B (Google's QAT Q4_0 file) on an RTX 3080 Ti, the live server's flags, December 2026, three seeds a side. The rows are in `results/`. Every answer that its patterns called wrong or `look` was read by the agent that ran them;
`by-hand.json` holds the verdicts that changed.

## What a summary forgets

Right answers, a seed after the other. Both sides fold the same turns, keep the same ones, and ask in a request of its own. They differ in the words that say what to keep: the harness's (`own`), and OpenCode's template and rules (`opencode`, `words/opencode.txt`).

| | The conversation whole | OpenCode's words | The harness's words |
|---|---|---|---|
| **The held-out set, 55 questions that count** | 55 (one seed) | **35, 39, 38** | **50, 45, 46** |
| The held-out set, folded twice | | 40, 37, 42 | 48, 45, 49 |
| The set, 78 questions | 78, 78, 76 | 55, 52, 53 | not run |
| The second set, 40 questions | 39, 40, 40 | 26, 25, 26 | not run |

**The held-out set decides.** The words were rewritten once after reading the answers of the set, and name the kinds of detail that it asks for, so the set would flatter them, and their author wrote the second set. The held-out set comes from an author who knew
neither the words nor a result, and neither a label nor a pattern of it was changed after the first run.

- **The control** misses 9 of its 64 questions. They were read: the answers are wrong, not the patterns.
- **A third side was tried and given up:** the summary asked for in the conversation itself. `kgsm-docs/decisions/0216-a-conversation-makes-room-once-for-many-steps.md` has its figures and names the commit that holds its code and its runs.

By conversation and by kind, the held-out set folded once, three seeds together:

| | OpenCode's words | The harness's words |
|---|---|---|
| n01 The old dinghy, of 21 | 15 | 15 |
| n02 Dad's new hip, of 24 | 14 | 20 |
| n03 The choir's spring concert, of 21 | 16 | 20 |
| n04 The second draft, of 15 | 7 | 10 |
| n05 Mugs by post, of 24 | 16 | 22 |
| n06 The under-twelves, of 21 | 18 | 19 |
| n07 The library's exam, of 18 | 14 | 17 |
| n08 Panels on the roof, of 21 | 12 | 18 |
| name, of 24 | 16 | 18 |
| number, of 33 | 24 | 31 |
| decision, of 27 | 11 | 22 |
| correction, of 36 | 32 | 35 |
| open, of 24 | 24 | 24 |
| other, of 21 | 5 | 11 |

- **Details are gone either way:** a third of them with OpenCode's words, a seventh with the harness's.
- **What was tried and did not work is lost most.** Five of these questions ask for it ("Noelia swears by flashcards. should I give it a go?", after 400 cards of which 30 stuck): 0 of 15 with OpenCode's words, 5 of 15 with the harness's. How the person wants a
  thing done is mostly kept, 11 of 15 in the second set with OpenCode's words.
- **A value the person corrected** comes back as the old one now and then: once in 36 answers folded once, never in 36 folded twice, and twice and never with OpenCode's words.
- **A summary written over a summary** loses no more of the oldest part. The older half of what is folded is folded first, the conversation goes on, and then all of it is folded over that summary. Of the 66 answers that lie in the older half, 51 are right, against 55 folded
  once (36 against 32 with OpenCode's words). Each of the two has half as much to fold, which may make up for the detail that passes through both.
- **What an assistant has done, and what it was refused, is not in these sets.** The harness's words name it in a line of their own, and these runs were made without that line.

## What a summary costs

The median, from the same state of the server: it holds the conversation as its last turn left it.

| Held-out | OpenCode's words | The harness's words | Folded twice: OpenCode's | the harness's |
|---|---|---|---|---|
| The summary reads, tokens | 4,138 | 3,880 | 2,082 | 1,980 |
| It writes | 612 | 760 | 702 | 828 |
| It takes | 6.4 s | 8.3 s | 6.2 s | 6.9 s |
| The next turn reads, tokens | 21,912 | 21,912 | 14,340 | 14,512 |
| Both together | 14.0 s | 16.1 s | 11.0 s | 11.4 s |

The summary is written while the conversation is idle, and takes the conversation's place on the server. The person waits for the reading.

**How long the next message waits**, tried once through the harness's own turns and not with this tool: two conversations of the set near their budget (25 and 27 thousand tokens), five short messages in each, one seed. Seconds from sending to the first word, for the
second message to the fifth:

| The next message comes | `Llm:Scheduler:WarmConversations` off, as by default | on |
|---|---|---|
| 25 s after the reply | 9.4, 11.9, 9.7, 9.2 and 9.9, 10.0, 10.4, 10.3 | 2.7, 0.8, 0.7, 0.9 and 5.6, 0.7, 0.7, 0.8 |
| 4 s after it (one conversation) | 12.2, 22.0, 22.0, 22.4 | 12.0, 21.8, 20.9, 21.2 |

- **The warm-up reads the conversation again as soon as the summary stands.** It needs no more than the setting. The two slower ones among those with it (2.7 and 5.6 s) came while it was still reading: a memory review had run before it.
- **It does not help a person who answers at once.** The message comes before the warm-up, waits for the summary to end, and reads the conversation itself: 12 s. The 21 to 22 s are with a memory review in between, whose steps and the turn's take the place from each other.
- **What it costs the card:** 8.5 to 9.4 s after each turn near the budget, beside the 7 to 8 s of the summary; the next message would have to read the same, if one comes. Far from the budget (7 thousand tokens) it reads 11 to 38 tokens, 0.04 s.
- **These are with a summary written after every turn near the budget.** It was each time the same one: the same 4,037 or 4,369 tokens read, and as many written.
- **Written once while it still fits, it makes one message wait.** One more try, the second conversation again, the warm-up off, 25 s between messages: 10.1 s for the message after the summary, 0.8 and 0.9 s for the two after it, where every one took about 10. A long
  mail then passed the budget. Clearing old results made enough room, so the summary was not used; the message took 7.0 s, since the text above it had changed, and the three after it 0.8 to 1.0 s.
- **A correction made after the summary was written is followed.** One run of the same conversation: the summary gave the choir on 13 December at 19:00 and the baking for the 20th, the person then moved both, and the summary was used with those messages whole behind
  it. Asked for each, the model gave the new date both times, and a third answer from the summary was right too.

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
