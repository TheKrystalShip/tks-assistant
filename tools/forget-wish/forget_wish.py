#!/usr/bin/env python3
"""How often the model tells whether a person asked for a saved line to be forgotten (src/Harness.Core/Past/ForgetWish.cs).

    forget_wish.py [--seeds N,N] [--held] [--only TEXT] [--out FILE]

It asks the server Llm__Endpoint names, with the key in the file TKS_SUITE_MODEL_KEY_FILE names, about each case of set.json, once with
each seed: the cases a wording is chosen by, or with --held those it is judged by. The question and the most tokens are read out of the
source, and the request is the harness's. The report counts the two ways to be wrong: a wish that was missed, after which something
forgotten is still found, and one that was heard where there was none, after which something nobody asked about is found no more. Each is
printed as it comes, and --out keeps every answer with its reasoning. It exits 1 when a wish was missed.
"""
import argparse, concurrent.futures, json, os, re, sys, textwrap, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(HERE, "../../src/Harness.Core/Past/ForgetWish.cs")) as source:
    SOURCE = source.read()
TOKENS = int(re.search(r"const int Tokens = ([\d_]+);", SOURCE).group(1).replace("_", ""))


def question(line, wrote):
    body = re.search(r'Question\(string line, string written\) =>\n\s*\$"""\n(.*?)\n\s*""";', SOURCE, re.S).group(1)
    return textwrap.dedent(body).replace("{line}", line).replace("{written}", "".join(f"[{i}] {m.strip()}\n" for i, m in enumerate(wrote, 1)))


def read(held):
    with open(os.path.join(HERE, "set.json")) as f:
        kept = json.load(f)
    by_id = {c["id"]: c for c in kept["cases"]}
    pairs = [] if held else [{"id": f"{a} x {b}", "asks": "no", "line": by_id[b]["line"], "wrote": by_id[a]["wrote"]} for a, b in kept["apart"]]
    return [c for c in kept["cases"] if c.get("held", False) == held] + pairs


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--seeds", default="1,2,3", help="one answer a case for each")
    ap.add_argument("--held", action="store_true", help="the cases no wording was chosen by")
    ap.add_argument("--only", default="", help="the cases whose id holds this")
    ap.add_argument("--out", help="where every answer is written, one JSON object a line")
    args = ap.parse_args()
    server, key = os.environ["Llm__Endpoint"].rstrip("/"), ""
    if path := os.environ.get("TKS_SUITE_MODEL_KEY_FILE"):
        with open(path) as f:
            key = f.read().strip()

    def ask(case, seed):
        request = urllib.request.Request(
            f"{server}/v1/chat/completions", json.dumps({
                "model": "gemma4-12b", "messages": [{"role": "user", "content": question(case["line"], case["wrote"])}], "temperature": 1.0, "top_p": 0.95, "top_k": 64,
                "max_tokens": TOKENS, "seed": seed, "chat_template_kwargs": {"enable_thinking": True}}).encode(),
            {"Content-Type": "application/json", "Authorization": f"Bearer {key}"})
        began = time.monotonic()
        with urllib.request.urlopen(request, timeout=300) as answer:
            body = json.load(answer)
        message = body["choices"][0]["message"]
        return {"id": case["id"], "asks": case["asks"], "seed": seed, "answer": (message.get("content") or "").strip(),
                "finish": body["choices"][0]["finish_reason"], "tokens": body["usage"]["completion_tokens"],
                "seconds": round(time.monotonic() - began, 2), "reasoning": message.get("reasoning_content")}

    # As the harness reads it: everything but its no is a wish.
    heard = lambda row: row["answer"].rstrip(".").lower() != "no"
    kinds = {("yes", False): "missed", ("no", True): "heard where there was none"}
    cases, seeds = [c for c in read(args.held) if args.only in c["id"]], [int(s) for s in args.seeds.split(",")]
    rows, out = [], open(args.out, "a") if args.out else None
    # Two at a time, as many as the server serves at once.
    with concurrent.futures.ThreadPoolExecutor(2) as two:
        for row in two.map(lambda job: ask(*job), [(c, s) for s in seeds for c in cases]):
            rows.append(row)
            if out:
                print(json.dumps(row, ensure_ascii=False), file=out, flush=True)
            if kind := kinds.get((row["asks"], heard(row))):
                print(f"{kind}: {row['id']}, seed {row['seed']}: {row['answer'] or row['finish']}", flush=True)

    for (asks, is_heard), kind in kinds.items():
        of = [r for r in rows if r["asks"] == asks]
        print(f"{kind}: {sum(heard(r) == is_heard for r in of)} of {len(of)}")
    print("either way:", *(f"{r['id']} {r['answer'] or r['finish']}" for r in rows if r["asks"] == "either"), sep="\n  ")
    seconds, tokens = sorted(r["seconds"] for r in rows), sorted(r["tokens"] for r in rows)
    print(f"median {seconds[len(seconds) // 2]:.1f} s and {tokens[len(tokens) // 2]} tokens, at most {seconds[-1]:.1f} s and {tokens[-1]} tokens")
    return 1 if any(r["asks"] == "yes" and not heard(r) for r in rows) else 0


if __name__ == "__main__":
    sys.exit(main())
