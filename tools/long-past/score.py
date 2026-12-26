#!/usr/bin/env python3
"""The figures of a run of `search`: how much of each question's answer lies among the first turns, for each way of merging the lists.

    python3 -I score.py [lists.jsonl]

The measure is the share of the turns that hold the answer among the best ten, which is what the main model reads. "Today" is the
engine's own merge: its word search and the passages, twelve of each. The two ways held against it are the ones named before the
sentences were embedded: sentences in the place of passages (memhole's), and sentences beside both.
"""
import collections
import json
import math
import pathlib
import random
import statistics
import sys

RANK = 60  # the engine's constant for merging by rank
CANDIDATES = 12
WAYS = {
    "today: words, passages": ("words", "passages"),
    "words, sentences": ("words", "sentences"),
    "words, passages, sentences": ("words", "passages", "sentences"),
    "passages alone": ("passages",),
    "sentences alone": ("sentences",),
}
TODAY = next(iter(WAYS))


def merged(row, lists):
    if len(lists) == 1:
        return row[lists[0]]
    score = collections.defaultdict(float)
    for name in lists:
        for rank, turn in enumerate(row[name][:CANDIDATES]):
            score[turn] += 1 / (RANK + rank + 1)
    return sorted(score, key=score.get, reverse=True)  # on a tie the list read first keeps its order


def found(row, lists, most):
    return len(set(row["gold"]) & set(merged(row, lists)[:most])) / len(row["gold"])


def chance(better, worse):
    """How often equals would split at least this unevenly."""
    n = better + worse
    return min(1, 2 * sum(math.comb(n, i) for i in range(min(better, worse) + 1)) / 2**n) if n else 1


def spread(changes):
    pick = random.Random(1)
    means = sorted(statistics.mean(pick.choices(changes, k=len(changes))) for _ in range(4000))
    return 100 * means[100], 100 * means[3899]


here = pathlib.Path(__file__).resolve().parent
with open(sys.argv[1] if len(sys.argv) > 1 else here / "results/lists.jsonl") as file:
    rows = [json.loads(line) for line in file]
for share in sorted({row["share"] for row in rows}):
    held = [row for row in rows if row["share"] == share]
    print(f"\n{len(held)} questions, about {statistics.mean(r['turns'] for r in held):.0f} turns and {statistics.mean(r['sentence_count'] for r in held):.0f} sentences"
          f" each (scan {statistics.median(r['scan'] for r in held):.0f} ms)")
    print(f"{'way':28} {'@5':>5} {'@10':>5} {'@20':>5}  better, worse than today, p       change [95%]")
    for way, lists in WAYS.items():
        changes = [found(r, lists, 10) - found(r, WAYS[TODAY], 10) for r in held]
        better, worse = sum(c > 0 for c in changes), sum(c < 0 for c in changes)
        low, high = spread(changes)
        print(f"{way:28} " + " ".join(f"{100 * statistics.mean(found(r, lists, n) for r in held):5.1f}" for n in (5, 10, 20))
              + f"  {better:6} {worse:6}   {chance(better, worse):.3f}   {100 * statistics.mean(changes):+5.1f} [{low:+.1f}, {high:+.1f}]")

most = max(row["share"] for row in rows)
print("\nThe best ten by kind of question, in the largest past")
for kind in sorted({row["kind"] for row in rows}):
    held = [row for row in rows if row["share"] == most and row["kind"] == kind]
    print(f"{kind:26} " + ", ".join(f"{way.split(':')[0]} {100 * statistics.mean(found(r, lists, 10) for r in held):.1f}" for way, lists in list(WAYS.items())[:3]))
