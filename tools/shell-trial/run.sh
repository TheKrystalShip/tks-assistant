#!/usr/bin/env bash
# The shell tried by the live model on a machine of its own: a container holding the harness, ordinary development tools and
# nothing of this host's. The one service of the host it reaches is the model server, through a socket.
#
#   tools/shell-trial/run.sh [--bin <dir>] [--out <dir>] [--jobs <n>] [--repeat <n>] [--think] [case | level]...
#   tools/shell-trial/run.sh --check         the cases themselves, with no model
#
# Another agent is tried the same way: --agent names its program, started with the argument /work, and --cases the folder of its
# cases.py, with answers.py for --check. Both options come before --check.
#
# --jobs is how many containers share the cases (1). Each holds a harness of its own, and every harness begins with the same slot of the
# model server, so two at once read each other's conversations out of it: slower, and a long answer of one cuts off the other. A case is named, or a level from 1 (one
# command) to 5 (a longer piece of work); all of them without either. --think has the model reason before it acts, with twice the time.
# --bin reuses a published harness (and publishes the sample agent beside it when it is not there). Each case's transcript is
# written to --out (default a new temporary directory, named at the end). The model's key is read as the suites read it.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
agent="" own="" bin="" out="" jobs=1 repeat=1 think=false cases=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --bin) bin="$2"; shift 2 ;;
        --out) out="$2"; shift 2 ;;
        --jobs) jobs="$2"; shift 2 ;;
        --repeat) repeat="$2"; shift 2 ;;
        --think) think=true; shift ;;
        --agent) agent="$(realpath "$2")"; shift 2 ;;
        --cases) own="$(realpath "$2")"; shift 2 ;;
        --check)
            docker build -q -t tks-shell-trial "$here" >/dev/null
            exec docker run --rm --init -e PYTHONDONTWRITEBYTECODE=1 -v "$here:/trial:ro" ${own:+-v "$own:/cases:ro" -e TRIAL_CASES=/cases} tks-shell-trial python3 /trial/selfcheck.py "${@:2}" ;;
        *) cases+=("$1"); shift ;;
    esac
done
model="${Llm__Endpoint:-http://127.0.0.1:8081}"
key_file="${TKS_SUITE_MODEL_KEY_FILE:-$HOME/.config/tks-assistant-suite/model-key}"
[[ -s "$key_file" ]] || { echo "No model key in $key_file" >&2; exit 2; }

root="$(mktemp -d "${TMPDIR:-/tmp}/tks-shell-trial.XXXXXX")"
out="${out:-$root/out}"
mkdir -p "$out" "$root/link"
chmod 777 "$out"
name="tks-shell-trial-$$"
teardown() {
    for ((j = 1; j <= jobs; j++)); do docker rm -f "$name-$j" >/dev/null 2>&1 || true; done
    [[ -n "${forward:-}" ]] && kill "$forward" 2>/dev/null || true
    rm -rf "$root/link" "$root/env" "$root/bin"
}
trap teardown EXIT
workers=()

bin="${bin:-$root/bin}"
[[ -x "$bin/harness/tks-assistant" ]] ||
    dotnet publish "$repo/src/Harness/TheKrystalShip.Harness.csproj" -c Release -r linux-x64 -o "$bin/harness" -v q -nologo
[[ -n "$agent" || -x "$bin/sample/agent-mcp-core-sample" ]] ||
    dotnet publish "$repo/tests/Agent.Mcp.Core.Sample/Agent.Mcp.Core.Sample.csproj" -c Release -r linux-x64 -o "$bin/sample" -v q -nologo
docker build -q -t tks-shell-trial "$here" >/dev/null

address="${model#*://}"
python3 "$here/forward.py" "$root/link/model.sock" "${address%%:*}" "${address##*:}" &
forward=$!
# The key goes in a file only this account reads, never on a command line.
(umask 077; printf 'Llm__LlamaCpp__ApiKey=%s\n' "$(<"$key_file")" >"$root/env")
until [[ -S "$root/link/model.sock" ]]; do sleep 0.1; done
chmod 755 "$root" "$root/link"; chmod 666 "$root/link/model.sock"

program=/opt/trial/sample/agent-mcp-core-sample
[[ -z "$agent" ]] || program=/opt/agent
start() {
docker run -d --name "$1" --init --memory 6g --pids-limit 1024 --cap-drop ALL --security-opt no-new-privileges \
    --env-file "$root/env" -e Llm__Endpoint=http://127.0.0.1:8081 -e Llm__Family="${Llm__Family:-gemma4}" -e Llm__Variant="${Llm__Variant:-12b}" \
    -e Assistant__Agents__local__Name="This machine" -e Assistant__Agents__local__Command="$program" ${agent:+-e Assistant__Agents__local__Arguments__0=/work} \
    -e Harness__Shell__Enabled=true -e Harness__Shell__Directory=/work -e Harness__Shell__ForegroundWait=00:00:20 -e PYTHONDONTWRITEBYTECODE=1 -e Llm__Think="$think" \
    ${agent:+-v "$agent:$program:ro"} ${own:+-v "$own:/cases:ro" -e TRIAL_CASES=/cases} \
    -v "$root/link:/link:ro" -v "$bin:/opt/trial:ro" -v "$here:/trial:ro" -v "$out:/out" \
    tks-shell-trial bash -c '
        socat TCP-LISTEN:8081,bind=127.0.0.1,fork,reuseaddr UNIX-CONNECT:/link/model.sock &
        cd /opt/trial/harness
        Harness__Shell__Ask=none ./tks-assistant >/tmp/harness.log 2>&1 &
        Harness__Listen=http://127.0.0.1:8092 Conversation__DatabasePath=/home/dev/asking/assistant.db ./tks-assistant >/tmp/asking.log 2>&1 &
        wait' >/dev/null
}

ready() { docker exec "$1" bash -c 'for p in 8082 8092; do curl -sf -H "X-Assistant-Agent: local" "http://127.0.0.1:$p/tools" >/dev/null || exit 1; done'; }
work() {
    local box="$name-$1"
    start "$box"
    for ((i = 0; i < 120; i++)); do ready "$box" && break; sleep 0.5; done
    ready "$box" || { echo "The harness did not start in the container:" >&2; docker exec "$box" tail -20 /tmp/harness.log /tmp/asking.log >&2; return 1; }
    docker exec "$box" python3 /trial/trial.py --repeat "$repeat" ${cases[@]+"${cases[@]}"} || true
    docker cp -q "$box:/tmp/harness.log" "$out/harness-$1.log"
}
rm -rf "$out/claims"
for ((j = 1; j <= jobs; j++)); do work "$j" & workers+=($!); done
wait "${workers[@]}" || true
rm -rf "$out/claims" 2>/dev/null || true
status=0
python3 "$here/summary.py" "$out" || status=$?
echo "Transcripts: $out"
exit $status
