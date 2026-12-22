#!/usr/bin/env bash
# The shell tried by the live model on a machine of its own: a container holding the harness, ordinary development tools and
# nothing of this host's. The one service of the host it reaches is the model server, through a socket.
#
#   tools/shell-trial/run.sh [--bin <dir>] [--out <dir>] [case]...
#
# --bin reuses a published harness (and publishes the sample agent beside it when it is not there). Each case's transcript is
# written to --out (default a new temporary directory, named at the end). The model's key is read as the suites read it.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
bin="" out="" cases=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --bin) bin="$2"; shift 2 ;;
        --out) out="$2"; shift 2 ;;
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
    docker rm -f "$name" >/dev/null 2>&1 || true
    [[ -n "${forward:-}" ]] && kill "$forward" 2>/dev/null || true
    rm -rf "$root/link" "$root/env" "$root/bin"
}
trap teardown EXIT

bin="${bin:-$root/bin}"
[[ -x "$bin/harness/tks-assistant" ]] ||
    dotnet publish "$repo/src/Harness/TheKrystalShip.Harness.csproj" -c Release -r linux-x64 -o "$bin/harness" -v q -nologo
[[ -x "$bin/sample/agent-mcp-core-sample" ]] ||
    dotnet publish "$repo/tests/Agent.Mcp.Core.Sample/Agent.Mcp.Core.Sample.csproj" -c Release -r linux-x64 -o "$bin/sample" -v q -nologo
docker build -q -t tks-shell-trial "$here" >/dev/null

address="${model#*://}"
python3 "$here/forward.py" "$root/link/model.sock" "${address%%:*}" "${address##*:}" &
forward=$!
# The key goes in a file only this account reads, never on a command line.
(umask 077; printf 'Llm__LlamaCpp__ApiKey=%s\n' "$(<"$key_file")" >"$root/env")
until [[ -S "$root/link/model.sock" ]]; do sleep 0.1; done
chmod 755 "$root" "$root/link"; chmod 666 "$root/link/model.sock"

docker run -d --name "$name" --init --memory 6g --pids-limit 1024 --cap-drop ALL --security-opt no-new-privileges \
    --env-file "$root/env" -e Llm__Endpoint=http://127.0.0.1:8081 -e Llm__Family="${Llm__Family:-gemma4}" -e Llm__Variant="${Llm__Variant:-12b}" \
    -e Assistant__Agents__local__Name="This machine" -e Assistant__Agents__local__Command=/opt/trial/sample/agent-mcp-core-sample \
    -e Harness__Shell__Enabled=true -e Harness__Shell__Directory=/work -e Harness__Shell__ForegroundWait=00:00:15 \
    -v "$root/link:/link:ro" -v "$bin:/opt/trial:ro" -v "$here/trial.py:/trial.py:ro" -v "$out:/out" \
    tks-shell-trial bash -c '
        socat TCP-LISTEN:8081,bind=127.0.0.1,fork,reuseaddr UNIX-CONNECT:/link/model.sock &
        cd /opt/trial/harness
        Harness__Shell__Ask=false ./tks-assistant >/tmp/harness.log 2>&1 &
        Harness__Listen=http://127.0.0.1:8092 Conversation__DatabasePath=/home/dev/asking/assistant.db ./tks-assistant >/tmp/asking.log 2>&1 &
        wait' >/dev/null

ready() { docker exec "$name" bash -c 'for p in 8082 8092; do curl -sf -H "X-Assistant-Agent: local" "http://127.0.0.1:$p/tools" >/dev/null || exit 1; done'; }
for ((i = 0; i < 120; i++)); do ready && break; sleep 0.5; done
ready || { echo "The harness did not start in the container:" >&2; docker exec "$name" tail -20 /tmp/harness.log /tmp/asking.log >&2; exit 1; }

status=0
docker exec "$name" python3 /trial.py ${cases[@]+"${cases[@]}"} || status=$?
docker cp -q "$name:/tmp/harness.log" "$out/harness.log"
echo "Transcripts: $out"
exit $status
