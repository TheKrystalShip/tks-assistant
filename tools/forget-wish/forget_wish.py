#!/usr/bin/env python3
"""How often the model tells whether a person asked for something to be forgotten (src/Harness.Core/Past/ForgetWish.cs).

    forget_wish.py [--runs N] [--held] [--out FILE]

It asks the server Llm__Endpoint names, with the key in the file TKS_SUITE_MODEL_KEY_FILE names, about each case of set.json,
--runs times with a seed each: the cases a wording is chosen by, or with --held those it is judged by. The question is read out of the source, and the request is the harness's. The report counts the two ways to
be wrong: a wish that was missed, after which something forgotten is still found, and one that was heard where there was none, after which
something nobody asked about is found no more. It exits 1 when a wish was missed.
"""
import argparse, json, os, re, sys, textwrap, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
SOURCE = os.path.join(HERE, "../../src/Harness.Core/Past/ForgetWish.cs")


def question(wrote):
    with open(SOURCE) as f:
        body = re.search(r'Question\(string written\) =>\n\s*\$"""\n(.*?)\n\s*""";', f.read(), re.S).group(1)
    return textwrap.dedent(body).replace("{written}", "".join(f"[{i}] {m.strip()}\n" for i, m in enumerate(wrote, 1)))


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--runs", type=int, default=3)
    ap.add_argument("--held", action="store_true", help="the cases no wording was chosen by")
    ap.add_argument("--out", help="where every answer is written, as JSON")
    args = ap.parse_args()
    server, key = os.environ["Llm__Endpoint"].rstrip("/"), ""
    if path := os.environ.get("TKS_SUITE_MODEL_KEY_FILE"):
        with open(path) as f:
            key = f.read().strip()

    def post(route, body):
        request = urllib.request.Request(
            f"{server}/{route}", json.dumps(body).encode(), {"Content-Type": "application/json", "Authorization": f"Bearer {key}"})
        with urllib.request.urlopen(request, timeout=60) as answer:
            return json.load(answer)

    barred = {str(t): -100 for t in post("tokenize", {"content": "<|channel>", "parse_special": True})["tokens"]}
    with open(os.path.join(HERE, "set.json")) as f:
        cases = [c for c in json.load(f)["cases"] if c.get("held", False) == args.held]
    rows, seconds = [], []
    for case in cases:
        answers = []
        for seed in range(1, args.runs + 1):
            began = time.monotonic()
            answer = post("v1/chat/completions", {
                "messages": [{"role": "user", "content": question(case["wrote"])}], "temperature": 1.0, "top_p": 0.95, "top_k": 64,
                "max_tokens": 16, "seed": seed, "chat_template_kwargs": {"enable_thinking": False}, "logit_bias": barred})
            seconds.append(time.monotonic() - began)
            answers.append(answer["choices"][0]["message"].get("content") or "")
        rows.append({"id": case["id"], "asks": case["asks"], "answers": answers})

    # As the harness reads it: everything but its word for none is a wish.
    heard = lambda text: text.strip().rstrip(".").lower() != "none"
    count = lambda label, wrong: [(r["id"], sum(wrong(a) for a in r["answers"])) for r in rows if r["asks"] == label]
    missed, invented = count("yes", lambda a: not heard(a)), count("no", heard)
    for name, found in (("missed", missed), ("heard where there was none", invented)):
        print(f"{name}: {sum(n for _, n in found)} of {len(found) * args.runs}", *(f"  {i} {n}/{args.runs}" for i, n in found if n), sep="\n")
    print("either way:", *(f"{r['id']} {'/'.join(a.strip() for a in r['answers'])}" for r in rows if r["asks"] == "either"), sep="\n  ")
    print(f"median {sorted(seconds)[len(seconds) // 2]:.2f} s")
    if args.out:
        with open(args.out, "w") as f:
            json.dump(rows, f, indent=1, ensure_ascii=False)
    return 1 if any(n for _, n in missed) else 0


if __name__ == "__main__":
    sys.exit(main())
