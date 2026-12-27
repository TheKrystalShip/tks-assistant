#!/usr/bin/env python3
"""How well the model tells which saved lines a new one makes untrue.

    memory_change.py [--seeds N,N] [--held | --fresh | --all] [--full] [--only TEXT] [--out FILE]

It asks the server Llm__Endpoint names, with the key in the file TKS_SUITE_MODEL_KEY_FILE names. The
question and the most tokens are read out of the source (src/Harness.Core/Person/OutdatedLines.cs). The two ways to be wrong are counted
apart: a line that no longer holds and was left, which is how
it is without the question, and one that still holds and was ended.
"""
import argparse, concurrent.futures, json, os, re, statistics, textwrap, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(HERE, "../../src/Harness.Core/Person/OutdatedLines.cs")) as source:
    SOURCE = source.read()
TOKENS = int(re.search(r"const int Tokens = ([\d_]+);", SOURCE).group(1).replace("_", ""))
QUESTION = textwrap.dedent(re.search(r'Question\(string saved, string near\) =>\n\s*\$"""\n(.*?)\n\s*""";', SOURCE, re.S).group(1))
# With --full each new line is held against eight, as many as the harness takes at most: these have nothing to do with any case.
OTHERS = ["Is afraid of flying in small planes.", "Collects fountain pens.", "Reads science fiction before bed.", "Their blood type is A positive.",
          "Uses a standing desk.", "Can't stand the smell of lavender.", "Learned to sail as a child.", "Keeps the spare keys in the blue jar."]


def read(text, count):
    text = text.strip()
    return {int(n) for n in re.findall(r"\d{1,3}", text) if 1 <= int(n) <= count} if re.fullmatch(r"\d{1,3}(\s*(,|and|\s)\s*\d{1,3})*\.?", text) else set()


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--seeds", default="1", help="one answer a case for each"); ap.add_argument("--full", action="store_true", help="fill each case up to eight lines")
    ap.add_argument("--held", action="store_true", help="the cases no wording was chosen by"); ap.add_argument("--fresh", action="store_true", help="those written after the question was settled"); ap.add_argument("--all", action="store_true"); ap.add_argument("--only", default=""); ap.add_argument("--out")
    args = ap.parse_args()
    server, key = os.environ["Llm__Endpoint"].rstrip("/"), ""
    if path := os.environ.get("TKS_SUITE_MODEL_KEY_FILE"):
        key = open(path).read().strip()
    cases = [c for c in json.load(open(os.path.join(HERE, "set.json")))["cases"] if args.only in c["id"] and (args.all or (c.get("held", False), c.get("fresh", False)) == (args.held, args.fresh))]

    def ask(job):
        case, seed = job
        # The order of the lines is the seed's: which place the right one has is no help.
        near = sorted(case["near"] + [{"line": o, "gold": "stands"} for o in (OTHERS[:8 - len(case["near"])] if args.full else [])], key=lambda n: (sum(map(ord, n["line"])) * (seed + 6)) % 97)
        content = QUESTION.replace("{saved}", case["new"]).replace("{near}", "\n".join(f"{i}. {n['line']}" for i, n in enumerate(near, 1)))
        request = urllib.request.Request(f"{server}/v1/chat/completions", json.dumps({
            "model": "gemma4-12b", "messages": [{"role": "user", "content": content}], "temperature": 1.0, "top_p": 0.95, "top_k": 64, "max_tokens": TOKENS, "seed": seed,
            "chat_template_kwargs": {"enable_thinking": True}}).encode(), {"Content-Type": "application/json", "Authorization": f"Bearer {key}"})
        began = time.monotonic()
        with urllib.request.urlopen(request, timeout=600) as answer:
            body = json.load(answer)
        said = body["choices"][0]["message"].get("content") or ""
        ended = read(said, len(near))
        return {"id": case["id"], "group": case["group"], "seed": seed, "seconds": round(time.monotonic() - began, 2), "tokens": body["usage"]["completion_tokens"],
                "finish": body["choices"][0]["finish_reason"], "said": said, "left": [n["line"] for i, n in enumerate(near, 1) if n["gold"] == "ends" and i not in ended],
                "lost": [n["line"] for i, n in enumerate(near, 1) if n["gold"] == "stands" and i in ended], "new": case["new"]}

    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        rows = list(pool.map(ask, [(c, int(s)) for s in args.seeds.split(",") for c in cases]))
    gold = [n["gold"] for c in cases for n in c["near"]] * len(args.seeds.split(","))
    stands = gold.count("stands") + (sum(8 - len(c["near"]) for c in cases) * len(args.seeds.split(",")) if args.full else 0)
    print(f"left {sum(len(r['left']) for r in rows)} of {gold.count('ends')}, wrongly ended {sum(len(r['lost']) for r in rows)} of {stands}, "
          f"cut {sum(r['finish'] != 'stop' for r in rows)}, median {statistics.median(r['seconds'] for r in rows):.1f} s, {statistics.median(r['tokens'] for r in rows):.0f} tokens")
    for r in rows:
        for kind, what in (("left", "left standing"), ("lost", "wrongly ended")):
            for line in r[kind]:
                print(f"    {what}: {r['id']} (seed {r['seed']}): {r['new']} <- {line}")
    if args.out:
        with open(args.out, "w") as f:
            f.writelines(json.dumps(r, ensure_ascii=False) + "\n" for r in rows)


main()
