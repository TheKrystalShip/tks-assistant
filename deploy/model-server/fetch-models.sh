#!/usr/bin/env bash
# Downloads the GGUFs the model server's env file names into the models directory. Skips anything
# already there, so it is safe to re-run and cheap when nothing is missing. Runs as whoever owns the
# directory — deploy.sh calls it unprivileged.
#
# These come from the models' own GGUF repositories, never from an Ollama blob store: Ollama's blobs
# are not portable GGUFs, and mainline llama.cpp refuses some of them ("wrong number of tensors").
#
#   usage: fetch-models.sh [--dir /var/lib/llama/models]
set -euo pipefail

DIR=/var/lib/llama/models
[[ ${1:-} == --dir ]] && DIR=${2:?--dir needs a path}

HF=https://huggingface.co
# name|url — one line per model, so adding one is one line and the loop stays dumb.
MODELS=(
  # Google's own build: weights trained for this very quantization, with Google's current chat template inside.
  "gemma-4-12b-it-qat-q4_0.gguf|$HF/google/gemma-4-12B-it-qat-q4_0-gguf/resolve/main/gemma-4-12b-it-qat-q4_0.gguf"
  "gemma-4-12b-it-qat-mmproj.gguf|$HF/google/gemma-4-12B-it-qat-q4_0-gguf/resolve/main/mmproj-gemma-4-12b-it-qat-q4_0.gguf"
  "mtp-gemma-4-12b-q8_0.gguf|$HF/unsloth/gemma-4-12B-it-qat-GGUF/resolve/main/MTP/mtp-gemma-4-12B-it-Q8_0.gguf"
  # The embedding server's folder: every model in it is one the router serves.
  "embedding/embeddinggemma-2-q8_0.gguf|$HF/ggml-org/embeddinggemma-2-GGUF/resolve/main/embeddinggemma-2-Q8_0.gguf"
)

# The rest of the family, tens of gigabytes: each file only where the host's presets name it.
PRESETS=/etc/tks-model-server/presets.ini
CHOICES=()
for size in 26b:26B:26B-A4B e4b:E4B:E4B e2b:E2B:E2B; do
    IFS=: read -r name file repo <<<"$size"
    CHOICES+=(
      "gemma-4-$name-it-qat-q4_0.gguf|$HF/google/gemma-4-$repo-it-qat-q4_0-gguf/resolve/main/gemma-4-${file}_q4_0-it.gguf"
      "gemma-4-$name-it-qat-mmproj.gguf|$HF/google/gemma-4-$repo-it-qat-q4_0-gguf/resolve/main/gemma-4-$file-it-mmproj.gguf"
      "mtp-gemma-4-$name-q8_0.gguf|$HF/unsloth/gemma-4-$repo-it-qat-GGUF/resolve/main/MTP/mtp-gemma-4-$repo-it-Q8_0.gguf"
    )
done
for entry in "${CHOICES[@]}"; do
    grep -qsE "^[^#]*/${entry%%|*}[[:space:]]*$" "$PRESETS" && MODELS+=("$entry")
done

mkdir -p "$DIR"
echo "models → $DIR"

for entry in "${MODELS[@]}"; do
    name=${entry%%|*}
    url=${entry#*|}
    target="$DIR/$name"
    if [[ -s $target ]]; then
        printf '  have  %-32s %s\n' "$name" "$(du -h "$target" | cut -f1)"
        continue
    fi
    printf '  fetch %-32s\n' "$name"
    mkdir -p "$(dirname "$target")"
    # Downloaded beside the target and renamed, so an interrupted run never leaves a half file the
    # next run would take for a present one.
    curl -fL --progress-bar -o "$target.part" "$url"
    mv "$target.part" "$target"
    printf '        %s\n' "$(du -h "$target" | cut -f1)"
done
