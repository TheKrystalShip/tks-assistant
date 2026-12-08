# photo-check

How an assistant finds a screenshot a person kept: by the picture's own vector, by the vector of a model's reading of
it, or by the words of that reading. Each of the 30 fixtures is searched for with three kinds of query, and each search
is scored by whether it puts the right screenshot first and in the top three, so a change of embedding model, image
reader or word matching is measured rather than assumed. The design it informs is
`../../../kgsm-docs/decisions/0169-a-picture-is-found-by-its-own-vector.md`.

```bash
PHOTO_CHECK_PYTHON=<venv>/bin/python tools/photo-check/run.sh [OUT]
```

`run.sh` stops `tks-model-server` and `tks-vision` for the model work and starts them again however it ends, then writes
`tables.md` and `results.json` into `OUT` (`tools/photo-check/out` by default, not kept).

- **The Python** is a virtual environment with `requirements.txt` installed: LiteRT-LM's Python build, which runs the
  same `.litertlm` files a phone runs.
- **The models** are read from `PHOTO_CHECK_MODELS` (Pocket's model folder, `~/.local/share/tks-pocket/models`, by
  default): `gemma-4-E2B-it.litertlm` reads each screenshot with the memory's reading instruction
  (`MemoryReading.RequestOn`), `embeddinggemma-2-text-vision-440m.litertlm` embeds the pictures and the queries in its
  space, and `embeddinggemma-2-text-270m.litertlm` embeds the readings and the queries in its own.

## What it scores

| Search | What a screenshot is found by |
|---|---|
| picture vectors | the picture embedded itself; nothing read first |
| reading vectors | Gemma's reading, embedded as text with the document template |
| words | SQLite FTS5 over the reading, bm25, the query's words made as the memory's search makes them (`MemoryMatches.ContentWords`, whose function words `score.py` reads from the source) |
| words, numbers | the same, with bare numbers kept as words |
| reading, fused | reading vectors and words by reciprocal rank, k = 60 |

The queries, in `queries.json`, were written from each screenshot's content before any score existed:

- **names the value:** the value with the kind of screen ("the boarding pass with seat 14C");
- **asked as a person would:** the need without the value ("which seat was I given on the plane");
- **the value alone:** the fixture's value and nothing else ("K7Q2XP"), made by `score.py` from `fixtures.json`;
- **nothing matches:** ten queries no screenshot answers, three of them near misses on a screen's words. The table
  gives their best cosine beside the lowest cosine of a right screenshot, which is where a floor would have to sit.

The table also counts the values Gemma's reading holds verbatim: a value the reading drops can be found only by the
picture's vector.

## The fixtures

`fixtures/` holds the 30 screenshots and `fixtures.json` (id, kind, value, file): ten kinds of phone screen, three each
(a chat, a receipt, a booking, a settings page, a boarding pass, a delivery, a bank transfer, a Wi-Fi card, an error
dialog, a calendar entry), at 1080x2340, each holding one invented value. `render.mjs` draws them with Playwright's
Chromium and the Liberation fonts (`CHROME` names another Chromium build):

```bash
cd tools/photo-check/fixtures && node ../render.mjs
```
