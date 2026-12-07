# The model runs of the check, through LiteRT-LM's Python build: picture vectors, text vectors, and Gemma's readings.
# Each subcommand writes one JSON file. --fixtures names a fixtures.json; the pictures are beside it.
import argparse, json, os, re, subprocess, sys, time
import litert_lm as L
from litert_lm import interfaces as I
from litert_lm._messages import ImageBytes

QUERY = "task: search result | query: {text}"          # tks-pocket EmbeddingFamily, EmbeddingGemma
DOCUMENT = "title: {title} | text: {text}"
SYSTEM = "You read pictures a person kept, so they can find them later by their words. Answer with the reading alone."
MARKER, DAY = "It is:", "Day:"
def request_on(today):                                   # tks-assistant MemoryReading.RequestOn
    return ("Transcribe every piece of visible text in the picture exactly as written, line by line. "
            'Then, on a line of its own, write "' + MARKER + '" and what the picture is, in a few words. '
            "When the picture writes the date of something that happens (a flight, a booking, an appointment, a ticket's end), "
            'write on a last line "' + DAY + '" and that date as yyyy-mm-dd; a date written without its year is in the '
            "year ahead of today, " + today + ".")

def status(key):
    for l in open("/proc/self/status"):
        if l.startswith(key): return int(l.split()[1]) // 1024
def gpu_mib():
    out = subprocess.run(["nvidia-smi", "--query-compute-apps=pid,used_memory", "--format=csv,noheader,nounits"], capture_output=True, text=True).stdout
    for l in out.splitlines():
        pid, used = [x.strip() for x in l.split(",")]
        if int(pid) == os.getpid(): return int(used)
    return None
def backend(name): return I.Backend.GPU() if name == "gpu" else I.Backend.CPU()
def stats(xs):
    s = sorted(xs); n = len(s)
    return {"n": n, "median_ms": round(1000 * s[n // 2], 1), "mean_ms": round(1000 * sum(s) / n, 1), "min_ms": round(1000 * s[0], 1), "max_ms": round(1000 * s[-1], 1)}

def embedder(a, vision):
    rss0 = status("VmRSS"); t = time.time()
    e = L.EmbeddingEngine(a.model, backend=backend(a.backend), vision_backend=backend(a.backend) if vision else None,
                          cache_dir=a.cache, max_input_length=a.max_input, vision_tokens_per_image=a.vision_tokens)
    return e, {"model": os.path.basename(a.model), "backend": a.backend, "load_s": round(time.time() - t, 2), "rss_before_load_mb": rss0, "rss_after_load_mb": status("VmRSS")}

def fixtures(path):
    d = os.path.dirname(os.path.abspath(path))
    return [{"id": f["id"], "path": os.path.join(d, f["file"])} for f in json.load(open(path))]

def embed_images(a):
    corpus = fixtures(a.fixtures); e, info = embedder(a, True)
    opt = L.EmbeddingOptions(normalize=True)
    blobs = {c["id"]: open(c["path"], "rb").read() for c in corpus}
    t = time.time(); e.compute_embedding([ImageBytes(blobs[corpus[0]["id"]])], opt); info["first_image_s"] = round(time.time() - t, 2)
    vecs, times = {}, []
    for c in corpus:
        t = time.time(); v = e.compute_embedding([ImageBytes(blobs[c["id"]])], opt).embedding; times.append(time.time() - t)
        vecs[c["id"]] = v
    info.update({"vision_tokens": a.vision_tokens, "image": stats(times), "rss_after_images_mb": status("VmRSS"), "peak_rss_mb": status("VmHWM"), "gpu_process_mib": gpu_mib(), "dim": len(v),
                 "nan": sum(any(x != x for x in v) for v in vecs.values())})
    json.dump({"info": info, "vectors": vecs}, open(a.out, "w")); print(json.dumps(info))

def embed_texts(a):
    items = json.load(open(a.texts)); e, info = embedder(a, False)   # [{"id", "kind": query|document|plain, "text", "title"?}]
    # A text longer than the input limit is an error by the engine's default; truncate leaves its rest out of the vector.
    opt = L.EmbeddingOptions(normalize=True, input_overflow_strategy=L.InputOverflowStrategy.TRUNCATE if a.truncate else None)
    def phrase(x):
        if x["kind"] == "query": return QUERY.format(text=x["text"])
        if x["kind"] == "document": return DOCUMENT.format(title=x.get("title") or "none", text=x["text"])
        return x["text"]
    e.compute_embedding(phrase(items[0]), opt)
    vecs, times = {}, []
    for x in items:
        t = time.time(); vecs[str(x["id"])] = e.compute_embedding(phrase(x), opt).embedding; times.append(time.time() - t)
    info.update({"max_input": a.max_input, "truncate": a.truncate, "text": stats(times), "peak_rss_mb": status("VmHWM"), "gpu_process_mib": gpu_mib(),
                 "nan": sum(any(x != x for x in v) for v in vecs.values())})
    json.dump({"info": info, "vectors": vecs}, open(a.out, "w")); print(json.dumps(info))

def read(a):
    corpus = fixtures(a.fixtures); t = time.time()
    e = L.Engine(a.model, backend=backend(a.backend), vision_backend=backend(a.backend), max_num_tokens=a.max_tokens, max_num_images=1, enable_benchmark=True, cache_dir=a.cache)
    info = {"model": os.path.basename(a.model), "backend": a.backend, "load_s": round(time.time() - t, 2), "max_tokens": a.max_tokens, "max_out": a.max_out, "today": a.today, "thinking": "off"}
    ask = request_on(a.today); out = {}
    for c in corpus:
        t0 = time.time(); text = ""; pre = dec = None
        try:
            with e.create_conversation(messages=[{"role": "system", "content": [{"type": "text", "text": SYSTEM}]}], max_output_tokens=a.max_out) as conv:
                msg = {"role": "user", "content": [{"type": "image", "path": os.path.abspath(c["path"])}, {"type": "text", "text": ask}]}
                for ch in conv.send_message_async(msg):
                    for part in ch["content"]:
                        if part.get("type") == "text" and part["text"]: text += part["text"]
                try: bi = conv.get_benchmark_info(); pre, dec = bi.last_prefill_token_count, bi.last_decode_token_count
                except Exception: pass
            err = None
        except Exception as ex:
            err = repr(ex)
        out[c["id"]] = {"secs": round(time.time() - t0, 2), "prefill_tokens": pre, "decode_tokens": dec, "text": text, "error": err}
        print(c["id"], out[c["id"]]["secs"], dec, err or "", file=sys.stderr, flush=True)
    secs = [r["secs"] for r in out.values()]
    info.update({"n": len(secs), "median_s": sorted(secs)[len(secs) // 2], "mean_s": round(sum(secs) / len(secs), 2), "max_s": max(secs), "peak_rss_mb": status("VmHWM"), "gpu_process_mib": gpu_mib()})
    json.dump({"info": info, "readings": out}, open(a.out, "w"), ensure_ascii=False, indent=1); print(json.dumps(info))

ap = argparse.ArgumentParser(); sub = ap.add_subparsers(dest="cmd", required=True)
for name in ("embed-images", "embed-texts", "read"):
    p = sub.add_parser(name)
    p.add_argument("--model", required=True); p.add_argument("--backend", default="gpu"); p.add_argument("--cache", required=True); p.add_argument("--out", required=True)
    p.add_argument("--fixtures"); p.add_argument("--texts"); p.add_argument("--max-input", type=int, default=512); p.add_argument("--vision-tokens", type=int)
    p.add_argument("--truncate", action="store_true"); p.add_argument("--max-tokens", type=int, default=4096); p.add_argument("--max-out", type=int, default=1500); p.add_argument("--today", required=False, default=time.strftime("%Y-%m-%d"))
a = ap.parse_args()
{"embed-images": embed_images, "embed-texts": embed_texts, "read": read}[a.cmd](a)
