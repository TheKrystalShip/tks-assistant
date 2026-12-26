# Results: the search over years of conversations

Measured on 2026-12-26 with `TheKrystalShip.Embedding` 0.4.0 and EmbeddingGemma 2 Q8_0 at 256 dimensions, over 120 questions
([`README.md`](README.md)). `python3 -I score.py` prints the figures again from `results/`, all but the table of candidates.

The measure is the share of the turns that hold the answer among the best ten, which is what the main model reads. It and the two ways to
be held against today's search (sentences in the place of passages, and sentences beside both) were set before the sentences were embedded.
**p** is the chance of a split at least that uneven between equals.

## The answer

1. **Match by the nearest sentence, not the nearest passage.** With words and sentences 85.8% of the answer is among the best ten, against
   76.2% today, in pasts of about 2,460 turns (22 questions better, 5 worse, p = 0.002).
2. **Leave the candidates at twelve.** Reading up to 150 of each search changes nothing that can be told from noise.

## Sentences

The share of the answer among the best ten, by how many turns the past holds:

| Way | 315 | 622 | 1,231 | 2,460 | Better, worse than today at 2,460 |
|---|---|---|---|---|---|
| today: words and passages | 89.4 | 84.3 | 81.9 | 76.2 | |
| words and sentences | 93.7 | 91.6 | 90.6 | 85.8 | 22, 5 (p = 0.002) |
| words, passages and sentences | 93.1 | 92.1 | 89.8 | 85.3 | 19, 1 (p < 0.001) |
| passages alone | 85.2 | 81.2 | 76.3 | 68.4 | 5, 17 (p = 0.017) |
| sentences alone | 94.6 | 92.6 | 91.8 | 87.5 | 27, 4 (p < 0.001) |

In the largest past, among the best five, ten and twenty: today 63.1, 76.2, 82.8; words and sentences 73.3, 85.8, 90.8; all three 72.4, 85.3, 92.0.

By kind of question, in the largest past, 20 each:

| Kind | Today | Words and sentences | All three |
|---|---|---|---|
| a fact that changed | 87.5 | 100 | 97.5 |
| several conversations together | 59.2 | 70.8 | 68.3 |
| what the assistant said | 100 | 100 | 100 |
| a preference | 45.8 | 68.3 | 67.5 |
| what the person said | 90.0 | 100 | 100 |
| when something was | 75.0 | 75.8 | 78.3 |

- *Certain:* sentences find more than passages from about 620 turns on. At 315 turns the split of the two ways named beforehand (8 to 2, 7 to 1) may still be chance.
- *Not told apart:* the two ways with sentences. All three lists did worse than today on the fewest questions.
- *Not told apart from them either:* sentences alone. It was not named beforehand, so its first place is no reason to drop the word search.
- *Certain:* with passages the word search earns its place, which the 54 questions of `../past-search` could not show.
- **Today's search loses about four points for each doubling of the past,** the ways with sentences between two and three.
- **Questions about when something was gain nothing.** Their loss is not one of finding a line in a long turn.

A sentence is embedded alone, under no title (memhole's way, github.com/nanafy/memhole, whose measurement led here). A turn's place is its nearest
sentence's. These pasts hold about 19 sentences a turn, and the scan of 47,000 took 72 ms at the median with six searches at once.

## Candidates

How many turns each search reads before they are merged, 2,460 turns, the share among the best ten:

| 12 (today) | 20 | 30 | 50 | 100 | 150 |
|---|---|---|---|---|---|
| 76.2 | 76.8 | 75.6 | 74.9 | 74.6 | 75.7 |
| | 3, 2 | 4, 6 | 6, 8 | 6, 9 | 7, 9 |

The second line counts the questions better and worse than with twelve. The smaller pasts say the same. The number is fixed in the engine
(`HostPolicy.Of`), so this ran on a copy of it with that number open, and its lists are not kept.

## Not measured

- **The gate and the questions without an answer.** A nearest sentence lies nearer than a nearest passage, so the gate of 0.70 does not hold for
  sentences and is measured again before they are used.
- **Spanish and Catalan.** The benchmark is English. `../past-search` has both.
- **Turns as short as people write them here.** A turn of the benchmark holds about 2,000 characters; one of the live index about 250, which is
  one to three sentences. The gain there is smaller.
- **The reply.** What the main model picks and answers from the better ten was not run.
- **A sentence under its conversation's title,** which helped passages in `../past-search`.
