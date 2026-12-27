#!/usr/bin/env python3
"""How well the model server reads screenshots: the share of the fixtures' values it answers exactly.

Each fixture (fixtures/fixtures.json) is a screenshot, a question, and the values its answer must hold.
Every fixture is asked --runs times; a value counts when it appears in the answer, whitespace and case
aside, and a watchlist's title counts with its year on the same line. The report gives the share of
values exact overall, by kind and by fixture, the turns that held every value, and the tokens an image
took (the prompt's tokens less the same request's without the image).

    python3 vision_check.py [--endpoint URL] [--prompt request.json] [--runs N] [--think] [--min PERCENT]

The key is VISION_CHECK_KEY, or the first key in --key-file (default /etc/tks-model-server/api-keys,
which is root's to read). --prompt is a captured chat-completions request: its system message, tools and
sampling settings are reused, so the check reads as an assistant reads; without it the question is asked
alone. --min exits 1 when fewer values than that came back exact.

A screenshot is asked about as the harness asks: scaled to fill --budget in whole 48-pixel tiles, before its question, with
Google's sampling. --as-is sends the file's own bytes and leaves the scaling to the server. Needs Pillow.
"""
import argparse, base64, collections, copy, io, json, math, os, re, sys, time, urllib.request

from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
FIXTURES = os.path.join(HERE, "fixtures")


def read_key(path):
    key = os.environ.get("VISION_CHECK_KEY")
    if key:
        return key.strip()
    with open(path) as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#"):
                return line.split()[-1]
    return ""


def fitted(data, budget):
    """The picture at the size the harness sends it (src/Llm/Models/PictureScale.cs)."""
    picture = Image.open(io.BytesIO(data)).convert("RGB")
    by = math.sqrt(budget * 48 * 48 / (picture.width * picture.height))
    size = max(48, int(picture.width * by // 48) * 48), max(48, int(picture.height * by // 48) * 48)
    out = io.BytesIO()
    (picture if size == picture.size else picture.resize(size, Image.Resampling.BICUBIC)).save(out, "PNG", compress_level=1)
    return out.getvalue()


def norm(s):
    return re.sub(r"\s+", "", s.lower())


def score(fixture, text):
    whole, lines = norm(text), [norm(l) for l in text.splitlines()]
    hits = 0
    for fact in fixture["facts"]:
        if "|" in fact:
            title, year = fact.split("|")
            hits += any(norm(title) in l and year in l for l in lines)
        else:
            hits += norm(fact) in whole
    return hits


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--endpoint", default="http://127.0.0.1:8081")
    ap.add_argument("--key-file", default="/etc/tks-model-server/api-keys")
    ap.add_argument("--prompt", help="a captured chat-completions request whose system message, tools and settings are reused")
    ap.add_argument("--fixtures", default=FIXTURES, help="a directory of fixtures and their fixtures.json, as render.mjs writes them")
    ap.add_argument("--runs", type=int, default=3)
    ap.add_argument("--think", action="store_true", help="let the model reason before answering")
    ap.add_argument("--budget", type=int, default=1120, help="the tokens a picture is scaled to: 70, 140, 280, 560 or 1120")
    ap.add_argument("--as-is", action="store_true", help="send each file as it is")
    ap.add_argument("--min", type=float, help="exit 1 below this percentage of values exact")
    args = ap.parse_args()

    key = read_key(args.key_file)
    headers = {"Content-Type": "application/json", **({"Authorization": "Bearer " + key} if key else {})}

    def call(body):
        body = {"model": "gemma4-12b", **body}
        req = urllib.request.Request(args.endpoint.rstrip("/") + "/v1/chat/completions", json.dumps(body).encode(), headers)
        return json.load(urllib.request.urlopen(req, timeout=900))

    base = json.load(open(args.prompt)) if args.prompt else {"messages": [], "temperature": 1.0, "top_p": 0.95, "top_k": 64}
    system = [m for m in base.get("messages", []) if m.get("role") == "system"]
    if not args.think:
        base["chat_template_kwargs"] = {**base.get("chat_template_kwargs", {}), "enable_thinking": False}
    else:
        base["chat_template_kwargs"] = {**base.get("chat_template_kwargs", {}), "enable_thinking": True}
        base.pop("logit_bias", None)  # the harness biases a token only for a turn that does not reason

    def request(content, max_tokens):
        b = copy.deepcopy(base)
        b["messages"] = system + [{"role": "user", "content": content}]
        b["max_tokens"] = max_tokens
        b["stream"] = False
        return b

    fixtures = json.load(open(os.path.join(args.fixtures, "fixtures.json")))
    rows = []
    for fx in fixtures:
        data = open(os.path.join(args.fixtures, fx["file"]), "rb").read()
        image = "data:image/png;base64," + base64.b64encode(data if args.as_is else fitted(data, args.budget)).decode()
        without = call(request(fx["question"], 1))["usage"]["prompt_tokens"]
        for run in range(args.runs):
            started = time.time()
            r = call(request([{"type": "image_url", "image_url": {"url": image}}, {"type": "text", "text": fx["question"]}], 1200))
            message = r["choices"][0]["message"]
            answer = message.get("content") or ""
            rows.append({"fixture": fx["name"], "kind": fx["name"].split("-")[0], "hits": score(fx, answer), "of": len(fx["facts"]),
                         "image_tokens": r["usage"]["prompt_tokens"] - without, "secs": time.time() - started,
                         "tool_call": bool(message.get("tool_calls"))})
            print(f"  {fx['name']:12} run {run + 1}: {rows[-1]['hits']}/{rows[-1]['of']}", file=sys.stderr, flush=True)

    hits, of = sum(r["hits"] for r in rows), sum(r["of"] for r in rows)
    exact = 100 * hits / of
    print(f"values exact {hits}/{of} {exact:.1f}%   turns with every value {sum(r['hits'] == r['of'] for r in rows)}/{len(rows)}"
          f"   tool calls {sum(r['tool_call'] for r in rows)}   median turn {sorted(r['secs'] for r in rows)[len(rows) // 2]:.1f}s")
    by_kind = collections.defaultdict(lambda: [0, 0])
    for r in rows:
        by_kind[r["kind"]][0] += r["hits"]; by_kind[r["kind"]][1] += r["of"]
    print("by kind: " + "  ".join(f"{k} {100 * h / o:.0f}%" for k, (h, o) in sorted(by_kind.items())))
    for fx in fixtures:
        rs = [r for r in rows if r["fixture"] == fx["name"]]
        print(f"  {fx['name']:12} {str(fx['px']):13} {100 * sum(r['hits'] for r in rs) / sum(r['of'] for r in rs):5.0f}%"
              f"   image {rs[0]['image_tokens']} tokens")
    if args.min is not None and exact < args.min:
        print(f"below the minimum of {args.min}%", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
