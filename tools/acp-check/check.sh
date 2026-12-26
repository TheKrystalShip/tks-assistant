#!/usr/bin/env bash
# The protocol's own test kit against tks-acp: a harness of the run's own, with the stdio sample as its agent, and the kit
# on the adapter in front of it. The kit runs in parts, all at once, each as a person of its own: most of its time is spent
# waiting for what must not come, and the model server queues what it has no slot for. It stops everything it started.
#
#   tools/acp-check/check.sh [--bin <dir>] [--out <dir>] [-k <expression>]...
#
# --bin reuses the binaries an earlier run published there (harness/, acp/, sample/), --out keeps the reports and the logs.
# Each -k names a part by the kit's own test names; without one the kit runs whole, in the parts below. The model server
# is the one standalone-check uses, found the same way. The live assistant takes the model away while nobody uses it, so a
# run goes through tools/suite/alone.sh.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
kit="git+https://github.com/agentclientprotocol/acp-tck@v0.6.0"

bin="" out="" parts=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --bin) bin="$2"; shift 2 ;;
        --out) out="$2"; shift 2 ;;
        -k) parts+=("$2"); shift 2 ;;
        *) echo "check.sh: unknown argument $1" >&2; exit 2 ;;
    esac
done
first="test_cancel or test_permission or test_prompt.py or test_content or test_background"
second="test_item_controls or test_patches or test_idempotency"
third="test_subagent or test_session_config or test_session_options or test_session_titles or test_initial_config or test_prompt_"
[[ ${#parts[@]} -gt 0 ]] || parts=(
    "$first" "$second" "$third"
    "test_session_capabilities and resume" "test_session_capabilities and not resume"
    "not ($first or $second or $third or test_session_capabilities)"
)
# Some tests stop the assistant while it writes, and others wait for it to end: this keeps it busy for some seconds.
long_answer="Write a story of about two hundred words."

model="${Llm__Endpoint:-http://127.0.0.1:8081}"
key_file="${TKS_SUITE_MODEL_KEY_FILE:-$HOME/.config/tks-assistant-suite/model-key}"
[[ -s "$key_file" ]] || { echo "No model key in $key_file" >&2; exit 2; }

root="$(mktemp -d "${TMPDIR:-/tmp}/tks-acp-check.XXXXXX")"
out="${out:-$root/out}"
socket="$root/harness.sock"
mkdir -p "$root/home" "$out"
pids=()

teardown() {
    local status=$?
    # The kit does not end on a plain signal. Everything the run started names its directory, the agent aside, which ends with
    # the harness.
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    for _ in 1 2 3 4 5 6; do pgrep -f "$root/" >/dev/null || break; sleep 0.5; done
    pkill -KILL -f "$root/" || true
    if [[ $status -eq 0 || $out != "$root/out" ]]; then rm -rf "$root"; else echo "Kept in $root"; fi
    exit $status
}
trap teardown EXIT

publish() { dotnet publish "$repo/$1" -c Release -r linux-x64 -o "$bin/$2" -v q -nologo; }
if [[ -z $bin ]]; then
    bin="$root/bin"
    # The harness builds what the others use, so it goes first; the other two at once.
    publish src/Harness/TheKrystalShip.Harness.csproj harness
    publish src/Acp/TheKrystalShip.Acp.csproj acp & acp=$!
    publish tests/Agent.Mcp.Core.Sample/Agent.Mcp.Core.Sample.csproj sample
    wait "$acp"
fi

# The key goes to the harness in its environment, and nothing else of this shell's does.
(
    cd "$bin/harness"
    key="$(<"$key_file")" path="$PATH" user="${USER:-}"
    for name in $(compgen -e); do unset "$name" 2>/dev/null || true; done
    export PATH="$path" HOME="$root/home" USER="$user"
    export Harness__Listen="unix:$socket" Llm__Endpoint="$model" Llm__LlamaCpp__ApiKey="$key"
    export Llm__Family=gemma4 Llm__Variant=12b
    export Assistant__Agents__local__Name="This machine" Assistant__Agents__local__Command="$bin/sample/agent-mcp-core-sample"
    exec ./tks-assistant >"$out/harness.log" 2>&1
) &
pids+=($!)

ready() { curl -sf --unix-socket "$socket" http://localhost/agents | grep -q '"profileHash"'; }
for ((i = 0; i < 120; i++)); do ready && break; sleep 0.5; done
ready || { echo "The harness did not read its agent's definition; see $out/harness.log" >&2; exit 1; }

runs=()
for i in "${!parts[@]}"; do
    uvx --from "$kit" acp-tck --protocol-version 2 --agent-cwd "$root/home" --timeout 60 --test-timeout 180 --cancel-prompt "$long_answer" \
        --report-json "$out/part-$i.json" -v -k "${parts[$i]}" -- \
        "$bin/acp/tks-acp" --agent local --person "kit-$i" --harness "unix:$socket" >"$out/part-$i.log" 2>&1 &
    runs+=($!)
    pids+=($!)
done
for run in "${runs[@]}"; do wait "$run" || true; done

python3 -I "$here/report.py" "$out"/part-*.json
