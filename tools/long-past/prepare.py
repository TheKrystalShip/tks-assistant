#!/usr/bin/env python3
"""Turns LongMemEval's file into runs/questions.jsonl: for each question of questions.txt, the person's turns as the harness indexes them
(a message and its reply, under the conversation's first message as its title), and which of them hold the answer.

    python3 -I prepare.py <longmemeval_m_cleaned.json>
"""
import collections
import datetime
import json
import pathlib
import sys

here = pathlib.Path(__file__).resolve().parent
TITLED_TURNS = 50  # PastIndex.TitledTurns


def questions(path):
    """Each question of the file, which is one JSON array too large to hold."""
    decoder, held, begun = json.JSONDecoder(), "", False
    with open(path, encoding="utf-8") as file:
        while True:
            more = file.read(1 << 24)
            held += more
            if not begun:
                held, begun = held.lstrip()[1:], True
            while (held := held.lstrip(" \n\r\t,")) and held[0] != "]":
                try:
                    question, end = decoder.raw_decode(held)
                except json.JSONDecodeError:
                    break
                yield question
                held = held[end:]
            if not more:
                return


def title(text):
    """ConversationTitle.For."""
    line = " ".join(text.splitlines()).strip()
    return "New chat" if not line else line if len(line) <= 80 else line[:80].rstrip() + "…"


def turns_of(question):
    turns, gold = [], []
    for number, (session, date) in enumerate(zip(question["haystack_sessions"], question["haystack_dates"])):
        at = int(datetime.datetime.strptime(date, "%Y/%m/%d (%a) %H:%M").replace(tzinfo=datetime.timezone.utc).timestamp())
        pairs = []
        for message in session:
            text, holds = (message.get("content") or "").strip(), bool(message.get("has_answer"))
            if message["role"] == "user":
                pairs.append([text, None, holds])
            elif not pairs or pairs[-1][1] is not None:
                pairs.append(["", text, holds])
            else:
                pairs[-1][1] = text
                pairs[-1][2] |= holds
        name = title(next((said for said, _, _ in pairs if said), ""))
        for place, (said, reply, holds) in enumerate(pairs):
            if text := f"{said}\n{reply or ''}".strip():
                key = f"{number}:{place}"
                turns.append({"key": key, "conversation": str(number), "at": at, "title": name if place < TITLED_TURNS else "", "text": text})
                if holds:
                    gold.append(key)
    return turns, gold


wanted = set((here / "questions.txt").read_text().split())
kinds = collections.defaultdict(list)
for question in questions(sys.argv[1]):
    if question["question_id"] in wanted:
        turns, gold = turns_of(question)
        kinds[question["question_type"]].append({"id": question["question_id"], "kind": question["question_type"],
                                                 "text": question["question"], "gold": gold, "turns": turns})
(here / "runs").mkdir(exist_ok=True)
with open(here / "runs/questions.jsonl", "w") as out:
    # The kinds take turns, so the first questions of the file are as mixed as all of them.
    for place in range(max(map(len, kinds.values()))):
        for kind in sorted(kinds):
            if place < len(kinds[kind]):
                out.write(json.dumps(kinds[kind][place], ensure_ascii=False) + "\n")
