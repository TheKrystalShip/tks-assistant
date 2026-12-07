# Scores one run of the check. The texts subcommand writes what the embedding runs read: the queries (each fixture's
# value alone added to queries.json's) and the readings as documents. The tables subcommand ranks the 30 screenshots
# for every query, five ways, and writes tables.md and results.json:
#   picture vectors   the picture embedded itself, nothing read first
#   reading vectors   Gemma's reading embedded as text
#   words             FTS5 over the reading, the query's words made as the memory's search makes them (bm25)
#   words, numbers    the same, bare numbers kept as words
#   reading, fused    reading vectors and words by reciprocal rank (k = 60)
import argparse, json, os, re, sqlite3, unicodedata

HERE = os.path.dirname(os.path.abspath(__file__))
MATCHES = os.path.join(HERE, "..", "..", "src", "Harness.Core", "Person", "MemoryMatches.cs")
MARKER, DAY, CHARS, K = "It is:", "Day:", 2000, 60.0
load = lambda p: json.load(open(p))


def queries(fixtures, path):
    qs = load(path)
    alone = [{"id": f"a-{f['id']}", "shot": f["id"], "kind": "alone", "text": f["value"]} for f in load(fixtures)]
    return qs + alone


def split(answer):
    """MemoryReading.Split: the Day line dropped, the It-is line the title, the rest the body."""
    lines = answer.replace("\r\n", "\n").strip().split("\n")
    if lines and lines[-1].lstrip().lower().startswith(DAY.lower()):
        lines.pop()
    marked = max((i for i, l in enumerate(lines) if l.lstrip().lower().startswith(MARKER.lower())), default=-1)
    if marked < 0:
        return "\n".join(lines).strip(), None
    title = lines[marked].lstrip()[len(MARKER):].strip().rstrip(".")
    return "\n".join(lines[:marked] + lines[marked + 1:]).strip(), title


def texts(a):
    qs = queries(a.fixtures, a.queries)
    json.dump([{"id": str(q["id"]), "kind": "query", "text": q["text"]} for q in qs], open(a.queries_out, "w"), ensure_ascii=False)
    docs = []
    for key, r in load(a.readings)["readings"].items():
        body, title = split(r["text"]) if r["text"].strip() else ("", None)
        docs.append({"id": key, "kind": "document", "title": title, "text": (body or title or "")[:CHARS]})
    json.dump(docs, open(a.docs_out, "w"), ensure_ascii=False, indent=1)


FUNC = set(re.findall(r'"([^"]+)"', open(MATCHES, encoding="utf-8").read().split("FunctionWords = new(", 1)[1].split("};", 1)[0]))


def fold(word):
    d = unicodedata.normalize("NFD", word.lower())
    return unicodedata.normalize("NFC", "".join(c for c in d if unicodedata.category(c) != "Mn"))


def content_words(message, numbers):
    """MemoryMatches.ContentWords: letters and digits folded, two characters or more, no function words, each once;
    bare numbers only when numbers is set."""
    out, word = [], []
    for c in message + " ":
        if c.isalnum():
            word.append(c)
            continue
        if word:
            f = fold("".join(word)); word = []
            if len(f) > 1 and (numbers or not f.isdigit()) and f not in FUNC and f not in out:
                out.append(f)
    return out


def cosine_order(qv, dv, ids):
    def cos(a, b):
        return sum(x * y for x, y in zip(a, b))  # both are normalised
    scores = {i: cos(qv, dv[i]) for i in ids}
    return sorted(ids, key=lambda i: -scores[i]), scores


def tables(a):
    fx = load(a.fixtures); ids = [f["id"] for f in fx]
    qs = queries(a.fixtures, a.queries)
    pic, picq = load(os.path.join(a.out, "picture-vectors.json"))["vectors"], load(os.path.join(a.out, "picture-queries.json"))["vectors"]
    rd, rdq = load(os.path.join(a.out, "reading-vectors.json"))["vectors"], load(os.path.join(a.out, "reading-queries.json"))["vectors"]
    docs = {d["id"]: d for d in load(os.path.join(a.out, "docs.json"))}
    db = sqlite3.connect(":memory:")
    db.execute("CREATE VIRTUAL TABLE t USING fts5(summary, body, key UNINDEXED, tokenize = 'unicode61 remove_diacritics 2')")
    for i in ids:
        db.execute("INSERT INTO t VALUES (?, ?, ?)", (docs[i]["title"] or "", docs[i]["text"], i))

    def words(text, numbers):
        ws = content_words(text, numbers)
        if not ws:
            return []
        expr = " OR ".join(f'"{w}"*' for w in ws)
        return [r[0] for r in db.execute("SELECT key FROM t WHERE t MATCH ? ORDER BY bm25(t)", (expr,))]

    SEARCHES = ["picture vectors", "reading vectors", "words", "words, numbers", "reading, fused"]
    rows = []
    for q in qs:
        qid = str(q["id"])
        p_order, p_scores = cosine_order(picq[qid], pic, ids)
        r_order, r_scores = cosine_order(rdq[qid], rd, ids)
        w, wn = words(q["text"], False), words(q["text"], True)
        rv, rw = {d: n + 1 for n, d in enumerate(r_order)}, {d: n + 1 for n, d in enumerate(w)}
        fused = sorted(ids, key=lambda d: (-(1 / (K + rv[d]) + (1 / (K + rw[d]) if d in rw else 0)), -r_scores[d]))
        orders = dict(zip(SEARCHES, [p_order, r_order, w, wn, fused]))
        row = {"id": qid, "kind": q["kind"], "shot": q.get("shot"), "text": q["text"],
               "best": {"picture vectors": p_scores[p_order[0]], "reading vectors": r_scores[r_order[0]]},
               "rank": {s: (o.index(q["shot"]) + 1 if q.get("shot") in o else None) for s, o in orders.items()},
               "answered": {s: len(o) > 0 for s, o in orders.items()}}
        if q.get("shot"):
            row["right"] = {"picture vectors": p_scores[q["shot"]], "reading vectors": r_scores[q["shot"]]}
        rows.append(row)

    readings = load(os.path.join(a.out, "readings.json"))["readings"]
    squash = lambda s: re.sub(r"\s+", "", s).lower()
    kept = sum(squash(f["value"]) in squash(readings[f["id"]]["text"]) for f in fx)
    timing = {name: load(os.path.join(a.out, f"{name}.json"))["info"] for name in ("picture-vectors", "readings")}

    L = ["| Search | Query | Right first | Top 3 | Not found |", "|---|---|---:|---:|---:|"]
    for s in SEARCHES:
        for kind, label in (("value", "names the value"), ("person", "asked as a person would"), ("alone", "the value alone")):
            rs = [r["rank"][s] for r in rows if r["kind"] == kind]
            L.append(f"| {s} | {label} | {sum(x == 1 for x in rs)}/{len(rs)} | {sum(x is not None and x <= 3 for x in rs)}/{len(rs)} | {sum(x is None for x in rs)} |")
    none = [r for r in rows if r["kind"] == "none"]
    L += ["", "| Nothing-matches queries | Best cosine, lowest to highest | Right screenshot's cosine, lowest (value, person) |", "|---|---|---|"]
    for s in ("picture vectors", "reading vectors"):
        best = sorted(r["best"][s] for r in none)
        right = [min(r["right"][s] for r in rows if r["kind"] == k) for k in ("value", "person")]
        L.append(f"| {s} | {best[0]:.3f} to {best[-1]:.3f} | {right[0]:.3f}, {right[1]:.3f} |")
    L.append(f"| words | answered {sum(r['answered']['words'] for r in none)} of {len(none)} | |")
    L += ["", f"Value in the reading, verbatim: {kept} of {len(fx)}.",
          f"A picture's vector: median {timing['picture-vectors']['image']['median_ms']} ms. A reading: median {timing['readings']['median_s']} s."]
    open(os.path.join(a.out, "tables.md"), "w").write("\n".join(L) + "\n")
    json.dump({"queries": rows, "value_in_reading": kept, "timing": timing}, open(os.path.join(a.out, "results.json"), "w"), indent=1, ensure_ascii=False)
    print("\n".join(L))


ap = argparse.ArgumentParser(); sub = ap.add_subparsers(dest="cmd", required=True)
t = sub.add_parser("texts")
for name in ("--fixtures", "--queries", "--readings", "--queries-out", "--docs-out"):
    t.add_argument(name, required=True)
s = sub.add_parser("tables")
for name in ("--fixtures", "--queries", "--out"):
    s.add_argument(name, required=True)
a = ap.parse_args()
{"texts": texts, "tables": tables}[a.cmd](a)
