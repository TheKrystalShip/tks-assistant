# Results: how to search what was said

Two measurements of one invented year: 237 turns in 69 conversations, 54 questions with an answer in them, 20 without one, and 30 ordinary messages that want nothing from the past.
**With 54 questions a difference of two or three is noise.**

## The search as it runs, in English

Measured on 2026-12-26 over [`set/`](set/README.md), whose conversations and questions are all in English. `run.sh report` prints the figures from `results/`. The form `kept` is the turn as the
harness keeps it: a word search, a vector for each passage under the conversation's title and a vector for each sentence, three lists merged by rank. `titled` has no sentences.

| | First, of 54 | Three | Ten | Gate at 0.70: answered, of 54; not, of 20; ordinary, of 30 |
|---|---|---|---|---|
| words and passages (`titled`) | 21 | 37 | 48 | 54, 15, 15 |
| words and sentences | 21 | 37 | 44 | 54, 20, 27 |
| words, passages and titled sentences | 27 | 38 | 49 | – |
| **words, passages and sentences (`kept`)** | **24** | **40** | **50** | 54, 15, 15 (on the passages) |
| passages alone | 29 | 43 | 50 | |

| The 12B, one run each on an RTX 3080 Ti | First | Three | Offered with no answer, of 20 | Ordinary, of 30 | Right reply, of 54 |
|---|---|---|---|---|---|
| reads ten of `titled` | 42 | 43 | 3 | 1 | 48 |
| **reads ten of `kept`** | **46** | **46** | 4 | 1 | **50** |

- **Sentences go beside the passages, not in their place.** Against `titled`, sentences in their place put the right turn among the ten for one question more and five fewer, beside them for three more
  and one fewer. A short sentence alone does not say what it is about. Over long histories both do equally well (`../long-past/RESULTS.md`).
- **The gate is the passages'.** One of the many sentences lies near nearly every message.
- **The replies:** two more are right (`changed-2`, `changed-9`) and none fewer, by the set's patterns, not read one by one. Nothing stood beside an ordinary message, since the one it picked for lies under the gate.
- One reply to a question without an answer was made up (`never-19`: the vacuum's price given as the washing machine's).

## The ways compared, in three languages

Measured on 2026-12-25 over the set as it stands in `4938b4d`, with the runs in its `results/`: the same conversations and questions in English, Spanish and Catalan, 12 of the questions in another language than their conversation.
It is what decided who starts the search and which model reads.

No label was changed after a search ran. The patterns a reply is checked with (`holds`) were written after the labels, and two were widened after replies were read, for right answers given in another language: `language-9`
and `changed-7`.

**With 54 questions a difference of two or three is noise.** Where two ways are compared below, the questions only one of them got right are counted, with the chance of a split at least that uneven between equals (p).

### The answer

1. **The engine finds, and the 12B reads.** The embedding engine's best ten turns go to the main model in a request of its own, which names the ones that answer, or none. It had the right turn first for 43 of
   54, and offered nothing for any of the 20 questions without an answer or the 30 ordinary messages. No other way did both. (None in 50 still allows for up to about 6 in 100.)
2. **The harness starts it, and the model keeps a tool.** On each message the harness runs the engine, and past a low gate asks for the reading; what is picked stands beside the message. The model can still
   search by itself, with a first and a last day. The right answer came 45 times of 54, against 36 when only the model could start the search (11 to 2, p = 0.02).
3. **A phone gets the engine alone,** through a tool. The E2B is not good enough at the reading: it offers something for 14 of the 20 questions without an answer.

### The ways

Every way starts from the engine's best twenty: a turn as an item, opened by what the person wrote just before it and titled as its conversation is, searched as a message is (`before`, `message`). That search
takes twelve by words and twelve by meaning, so "twenty" is at most twenty: 12 to 20 turns, 19 at the median. "First" and
"three" are turns; "conversation" counts the right conversation among the first three, each scored by its best turn.

| Way | First, of 54 | Three | Conversation | Offered with no answer, of 20 | Ordinary, of 30 | Median, 95th | Tokens read, written | Card |
|---|---|---|---|---|---|---|---|---|
| A · the engine | 15 | 35 | 46 | 20 | 30 | 14 ms, 19 ms (4 of it the search) | – | 908 MiB, or the processor |
| B · A, then bge-reranker-v2-m3 | 29 | 39 | 50 | 20 | 30 | 63 ms, 69 ms | 1,648, 0 | 616 MiB |
| B · A, then Qwen3-Reranker-0.6B | 26 | 39 | 48 | 20 | 30 | 214 ms, 331 ms | 3,237, 0 | 1,240 MiB |
| **C · the 12B reads ten** | **43** | **43** | **47** | **0** | **0** | 343 ms, 383 ms | 1,075, 2 (at most 1,303, 8) | none more: a slot of the 12B's 9,648 MiB |
| C · the 12B reads twenty | 43 | 43 | 46 | 0 | 0 | 545 ms, 634 ms | 1,857, 2 (at most 2,243, 10) | the same |
| C · E4B reads twenty | 36 | 45 | 47 | 6 | 3 | 213 ms, 290 ms | 1,853, 2 | 3,720 MiB |
| C · E2B reads twenty | 31 | 36 | 45 | 14 | 16 | 119 ms, 162 ms | 1,853, 3 | 2,048 MiB |
| D · E4B, may search again | 31 | 37 | 43 | 1 | 3 | 155 ms, 360 ms | 1,212, 5 (at most 3,447, 215) | 3,716 MiB |
| D · E2B, may search again | 25 | 25 | 34 | 7 | 13 | 72 ms, 260 ms | 1,176, 2 | 2,044 MiB |

**The times are of an RTX 3080 Ti**, the way there over ssh included, except the engine's own search, which ran on hotrod's processor. The times of B, C and D come after A's. The 12B read 3,466 tokens a second on that card.

**On the host's own card, an RTX 3060,** the 12B reads ten in 0.79 s at the median and 0.89 s at the 95th percentile, 0.94 s at most, over the same 104 messages (`c-12b-10-host`). It put the right turn first 42 times and offered
nothing wrongly. The question's embedding on the host's processor takes 47 ms and 69 ms. A message past the gate waits about 0.85 s for the search, and one below it about 0.05 s. Only the reading of ten was timed there, with nobody else using
the card.

The right turn among the first three, by kind of question:

| | plain, 4 | reworded, 12 | another language, 12 | by time, 8 | changed since, 10 | look-alikes, 8 |
|---|---|---|---|---|---|---|
| A | 4 | 9 | 7 | 3 | 5 | 7 |
| B, bge | 4 | 9 | 8 | 4 | 6 | 8 |
| B, Qwen | 4 | 8 | 10 | 4 | 5 | 8 |
| C, the 12B, ten | 4 | 11 | 9 | 3 | 8 | 8 |
| C, the 12B, twenty | 4 | 8 | 9 | 4 | 10 | 8 |

**What is certain and what is not.**

- *Certain:* no threshold parts the answers from the rest, for A or for B. The lowest that offers nothing for the 20 keeps 13 of the 54 for A, 10 for bge and 6 for Qwen. Chosen on one half of the questions, A's floor (0.771) kept 10 of the other half's 27 and still offered something for 3 of its 10 unanswerable ones;
  Qwen's (0.575) kept 9 and offered 3; bge's kept 3 and offered 3. A question about a plumber's telephone number lies as near the talk of the plumber as a question about the plumber's name.
- *Certain:* the 12B puts the right turn first more often than either reranker (against bge 16 to 2, p = 0.001), and a reranker more often than the engine (19 to 5, p = 0.007). Among the
  first three, B and A are not told apart (8 to 4), nor C and B (7 to 3); C and A are, for the form used here (9 to 1, p = 0.02), and hardly for A's best form (8 to 2, p = 0.11).
- *Certain:* ten excerpts do as well as twenty (5 to 5), for a little over half of the tokens.
- *Certain:* the E2B is no reader. It offers something for 14 of 20 questions without an answer and beside 16 of 30 ordinary messages.
- *Likely:* the E4B reads less well than the 12B. It finds as much among the first three (45, 43: noise) and offers something wrongly for 6 of 20 against 0.
- *Likely:* a second search adds nothing. Allowed up to three, the E2B made one for 8 messages of 104 and the E4B for 34, never two, and both found less than when they read twenty once. The E4B was then the most silent of
  the small ones, 1 of 20. Its prompt was reworded once, after a first run in which the E2B wrote its calls as text; such a call is run as a call.

**Both rerankers' files are sound:** each tells the three obvious pairs apart (`rerank` checks it first), and both put the right turn first more often than A, so neither did the harm reported of a general reranker elsewhere.

### The engine, in its forms

First, first three, and the right conversation in the first three, of 54:

| A turn is written as | Meaning alone | Words and meaning, a message's words | Words and meaning, every word |
|---|---|---|---|
| the turn alone | 17, 34, 45 | 16, 26, 44 | 15, 27, 41 |
| under its conversation's title | 21, 37, 44 | 15, 33, 46 | 15, 31, 42 |
| under its day and title | 22, 35, 45 | 15, 35, 48 | 12, 30, 42 |
| under its title, after what was written before it | 18, 36, 45 | 15, 35, 46 | 17, 33, 43 |
| only what the person wrote, under the title | 19, 33, 47 | 15, 25, 44 | 14, 24, 39 |

- **A title helps, and the reply belongs in the item.** With words and meaning, the turn alone has 26 in three and the titled forms 33 to 35; without the reply it is 25.
- **Words alone find 22 of 54** and 1 of 12 reworded questions. Merged with meaning they gain nothing here that can be told from noise, and may cost the first place (15 against 21, p = 0.18).
- **The other differences between forms are noise,** the line of what was written before included (against the title alone 4 to 2). It was kept for B, C and D because it was not worse; among the best ten the forms with
  meaning reach 42 to 48, among the twenty 45 to 49.
- **The right conversation is found far more often than the right turn,** 46 against 35. The turn before and after each of the first three would bring 41 answers within reach, two on each side 43.
- **It holds up slowly worse as the past grows.** With an eighth of the other conversations (34 turns) the right turn is among the best ten 53 times and the best twenty 54; with a quarter (63) 51 and 53; with half
  (121) 48 and 50; with all (237) 45 and 49. That is two or three questions fewer for each doubling. A person with thousands of turns lies beyond what was measured.

### Who starts the search

Whole turns of the 12B under the harness's base prompt, with a personal assistant's tools and three saved lines. A reply counts as right by the pattern in the set and then by reading. Reading took back seven the pattern
had passed: a general answer that happens to hold the word (`reworded-6` in five runs, `language-12` in one), and a reply that says it has no record (`time-1` in one). The two columns after "never searched" are one
reader's judgement.

| Who starts it | Right answer, of 54 | Never searched, of 54 | An outdated value given as today's, of 10 | An answer made up from a look-alike, of 20 | Past turns beside an ordinary message, of 30 |
|---|---|---|---|---|---|
| the model, with a tool of its own that lists A's ten | 36 | 13 | 1 | 1 | 1 |
| the model, with a tool that lists C's picks | 32 | 13 | 1 | 1 | 0 |
| the model, with `recall` finding both | 33 | 13 | 2 | 2 | 0 |
| the harness, A's best three over the floor (0.771) | 20 | – | 3 | 1 | 3 |
| the harness, Qwen's best three over its threshold (0.575) | 24 | – | 3 | 0 | 2 |
| both: a tool, and lines naming A's best three past 0.70 | 35 | – | 3 | 2 | 0 |
| both: a tool, and A's best three themselves past 0.70 | 42 | – | 3 | 2 | 17 |
| **both: a tool, and C's picks past 0.70** | **45** | – | 2 | 1 | 0 |

- **The model does not start it often enough, in Catalan least of all.** With a tool it searched for 37 of the 39 questions in English and Spanish and for 4 of the 15 in Catalan, and it answered 3 of those 15. It
  then does not always say that it does not know: asked which error the boiler gave, it told of a volcano. With turns the harness found beside the message it answered 11 (C's picks) and 13 (A's best) of the 15.
- **When it does search, it reads well.** What the tool lists it nearly always answers from, and a separate reading behind the tool shows no gain (32 against 36).
- **A tool of its own or `recall`: not told apart** (36, 33).
- **The harness over a floor alone is not enough** (20 and 24): the floor that keeps wrong turns out keeps the right ones out too.
- **C's picks against A's best three beside the message** (45, 42) is noise in right answers. What parts them is what else they do: A's three stood beside 17 of 30 ordinary messages and stay in the conversation; C's
  stood beside none.
- **The combination against the tool alone** is 11 to 2 (p = 0.02), and on the half of the questions that reports, 24 against 18 of 27. It was put together after the others had been read, on these same questions, so
  neither half is untouched by it: expect somewhat less.
- **A fault of the script counts against the others a little.** A model that has used up its searches is asked for its reply with tools off, and sometimes writes a call as text, which the harness prevents and the script does
  not. That cost the tool of its own one question and the floor over A one; the combination had none.

The gate is 0.70 on the best of A's first three. It was chosen **with both halves in view**, so its figures are of the questions it was fitted to. It sends 65 of the 74 questions and 16 of the 30 ordinary messages to the
reading, and 41 of the 43 the reading finds pass it; at 0.68 it is 42 and 21 ordinary messages, at 0.72 39 and 11. One look at the gate costs an embedding and 4 ms.

Whole turns took 0.64 s at the median and 1.65 s at the 95th percentile on the 3080 Ti, the reading (0.34 s) not counted in them.

### What no way solved

- **"com es deia la platgeta on podíem anar amb la gossa?"** (Catalan, reworded, about a Spanish conversation): the turn is among the engine's twenty in one form of sixteen, at the eighteenth place, so nothing after it can help.
- **"què se'm va trencar el mes passat?"**: nothing but the time says which turn is meant. The model searched for "broken" and left the days out.
- **"how much is the home insurance we went with?"**: 412, then 356, then 148, and the turn that says 148 does not name an insurance. Reading twenty found it once; no turn of the assistant answered it.
- **Questions by time** are beyond the engine: 4 of 8 are not among its twenty. "What did we talk about last week?" has nothing to match at all. A tool with a first and a last day solved some of them.
- **A look-alike appointment:** asked for a hairdresser's appointment that was never spoken of, the assistant gave the dentist's in four of the runs. The search was right to show it, and the model wrong to use it.

### For the phase that builds it

- **Index a turn as the person's message and the reply, under its conversation's title.** The line of what was written before it is optional: it neither helped nor harmed here.
- **Give the search a first and a last day,** inside the engine and before its limit. The engine has no such filter for a host's items; here the turns outside were set aside by key, which does not scale.
- **Give the reader the day of each excerpt, in the order of time,** and tell it that the newest wins where a thing changed. That is what let it answer the changed ones.
- **The reading needs the slot nobody is talking in.** The 12B's server has two. In the person's own slot the reading would push their conversation out, which is then read again from the start (`kgsm-docs/decisions/0199`).
  When the other slot is busy the turn should go on without the reading, and the tool remains.
- **A kind's floor for the engine is not wanted here,** only the gate. 0.70 holds for `embeddinggemma-2/q8_0` at 256 dimensions; Pocket's build needs its own.
- **The reading takes words the person wrote.** What it picks is quoted, and what it was shown is data: the excerpts hold whatever was once pasted into a conversation.
- **The 12B's Catalan is weak** well beyond this search: several replies are not Catalan.

### Not measured

- **The phone:** the engine's time, its floor or gate with Pocket's vectors, and who should start the search under the E2B. The canon's reading speed for the E2B on a phone (about 210 tokens a second,
  `kgsm-docs/decisions/0154`) puts ten excerpts at about five seconds, over the three allowed.
- **A real past:** thousands of turns, several people's ways of writing, pasted documents, conversations about one subject for months.
- **The harness itself.** The turns here use its base prompt and its tools' wording with a loop of their own: no reply checks, no repair of a call, a web that finds nothing.
- **A second run.** Each way ran once; the model samples as its publisher says, so a repeat differs by a few questions.
- **What fits together on 12 GB** was added up and not tried. The host's card has 995 MiB free with the 12B (9,546 MiB) and the embedding router (1,374 MiB) on it. On paper bge's reranker (616 MiB) fits in that. Qwen's
  as run here (1,240 MiB) and both small chat models (2,048 and 3,720 MiB) do not; with the router off the card there would be about 2,370 MiB, room for Qwen's and barely for the E2B, never for the E4B.
