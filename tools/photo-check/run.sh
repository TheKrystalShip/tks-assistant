#!/usr/bin/env bash
# One run of the check, from the fixtures to tables.md: Gemma reads every screenshot, the text-and-vision embedding
# model embeds the pictures and the queries, the text build embeds the readings and the queries, and score.py ranks.
# The model work runs on the GPU as one batch, with tks-model-server and tks-vision stopped for it and started again
# however it ends.
#
#   tools/photo-check/run.sh [OUT]          OUT defaults to tools/photo-check/out
#
# PHOTO_CHECK_PYTHON names a Python with requirements.txt installed; PHOTO_CHECK_MODELS the folder holding
# gemma-4-E2B-it.litertlm, embeddinggemma-2-text-270m.litertlm and embeddinggemma-2-text-vision-440m.litertlm.
set -uo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
OUT=$(realpath -m "${1:-$HERE/out}")
PY=${PHOTO_CHECK_PYTHON:?PHOTO_CHECK_PYTHON must name a Python with requirements.txt installed}
MODELS=${PHOTO_CHECK_MODELS:-$HOME/.local/share/tks-pocket/models}
FIX=$HERE/fixtures/fixtures.json
READER=$MODELS/gemma-4-E2B-it.litertlm
TEXT=$MODELS/embeddinggemma-2-text-270m.litertlm
VISION=$MODELS/embeddinggemma-2-text-vision-440m.litertlm
for m in "$READER" "$TEXT" "$VISION"; do [[ -f $m ]] || { echo "missing model: $m" >&2; exit 1; }; done
mkdir -p "$OUT/cache"
model() { "$PY" -I "$HERE/models.py" "$@" --backend gpu --cache "$OUT/cache"; }

export SUDO_ASKPASS=${SUDO_ASKPASS:-$HOME/.local/bin/tks-askpass}
service() { systemctl "$@" 2>/dev/null || sudo -A systemctl "$@"; }
stopped=()
restore() {
  for u in "${stopped[@]}"; do service start "$u"; done
  for u in tks-model-server tks-vision; do echo "$u: $(systemctl is-active "$u")"; done
}
trap restore EXIT
trap 'exit 143' TERM INT HUP
for u in tks-model-server tks-vision; do
  if systemctl is-active --quiet "$u"; then service stop "$u" && stopped+=("$u"); fi
done

set -e
model read --model "$READER" --fixtures "$FIX" --out "$OUT/readings.json"
"$PY" -I "$HERE/score.py" texts --fixtures "$FIX" --queries "$HERE/queries.json" --readings "$OUT/readings.json" \
  --queries-out "$OUT/query-texts.json" --docs-out "$OUT/docs.json"
model embed-images --model "$VISION" --fixtures "$FIX" --out "$OUT/picture-vectors.json"
model embed-texts --model "$VISION" --texts "$OUT/query-texts.json" --out "$OUT/picture-queries.json"
model embed-texts --model "$TEXT" --texts "$OUT/docs.json" --truncate --out "$OUT/reading-vectors.json"
model embed-texts --model "$TEXT" --texts "$OUT/query-texts.json" --out "$OUT/reading-queries.json"
"$PY" -I "$HERE/score.py" tables --fixtures "$FIX" --queries "$HERE/queries.json" --out "$OUT"
