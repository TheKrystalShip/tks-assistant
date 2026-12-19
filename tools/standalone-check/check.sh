#!/usr/bin/env bash
# The assistant standalone, end to end on this machine: the harness and a front that signs nobody in, published Native AOT,
# with a model server beside them and nothing else. The agent is a program the harness starts (the stdio sample), and the
# person is a page in a browser on the agent's own site. It asserts the answer, the guards' refusals, where the state is
# kept and the program's lifecycle, then stops everything it started and checks that nothing is left.
#
#   tools/standalone-check/check.sh [--bin <dir>]
#
# --bin reuses binaries an earlier run published there (harness/, front/, sample/). The model server is Llm__Endpoint
# (default http://127.0.0.1:8081), its key read from TKS_SUITE_MODEL_KEY_FILE (default ~/.config/tks-assistant-suite/model-key),
# as the behaviour suites read it; the key is handed to the harness's environment and never printed. Playwright is the
# one in PLAYWRIGHT_DIR (default the workspace's scripts/visual-harness/node_modules/playwright). The chat page is the one
# built in page/dist (PAGE_DIR names another); KEEP_SCREENSHOT names a file to keep the chat's screenshot in.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
workspace="$(cd "$repo/.." && pwd)"
[[ -d "$workspace/scripts" ]] || workspace="$(cd "$repo/../.." && pwd)"

bin=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --bin) bin="$2"; shift 2 ;;
        *) echo "check.sh: unknown argument $1" >&2; exit 2 ;;
    esac
done

model="${Llm__Endpoint:-http://127.0.0.1:8081}"
key_file="${TKS_SUITE_MODEL_KEY_FILE:-$HOME/.config/tks-assistant-suite/model-key}"
playwright="${PLAYWRIGHT_DIR:-$workspace/scripts/visual-harness/node_modules/playwright}"
page="${PAGE_DIR:-$repo/page/dist}"
family="${Llm__Family:-gemma4}"
variant="${Llm__Variant:-12b}"
[[ -s "$key_file" ]] || { echo "No model key in $key_file" >&2; exit 2; }
[[ -d "$playwright" ]] || { echo "No Playwright at $playwright" >&2; exit 2; }

harness_port=18182 front_port=18183 site_port=18190 other_port=18191
for port in $harness_port $front_port $site_port $other_port; do
    if ss -ltnH "sport = :$port" | grep -q .; then echo "Port $port is taken" >&2; exit 2; fi
done

root="$(mktemp -d "${TMPDIR:-/tmp}/tks-standalone-check.XXXXXX")"
home="$root/home"
mkdir -p "$home" "$root/site" "$root/other" "$root/logs"
cp "$here/page.html" "$root/site/page.html"
cp "$here/page.html" "$root/other/page.html"

harness="http://127.0.0.1:$harness_port"
front="http://127.0.0.1:$front_port"
site="http://127.0.0.1:$site_port"
other="http://127.0.0.1:$other_port"
pids=()
failures=0

pass() { echo "  ✓ $*"; }
fail() { echo "  ✗ $*"; failures=$((failures + 1)); }
check() { local what="$1"; shift; if "$@"; then pass "$what"; else fail "$what"; fi; }

# Waits for a condition, giving up after a bound so a run that cannot reach it ends.
until_true() {
    local tries="$1"; shift
    for ((i = 0; i < tries; i++)); do "$@" && return 0; sleep 0.5; done
    return 1
}

teardown() {
    local status=$?
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
    for pid in "${pids[@]}"; do wait "$pid" 2>/dev/null || true; done
    local left
    left="$(pgrep -f "$root/" || true)"
    if [[ -n "$left" ]]; then
        echo "  ✗ processes left under $root: $left"
        kill -9 $left 2>/dev/null || true
        status=1
    fi
    for port in $harness_port $front_port $site_port $other_port; do
        if ss -ltnH "sport = :$port" | grep -q .; then echo "  ✗ port $port still bound"; status=1; fi
    done
    if [[ $status -ne 0 ]]; then
        echo "Logs kept in $root/logs"
    else
        rm -rf "$root"
    fi
    exit $status
}
trap teardown EXIT

if [[ -z "$bin" ]]; then
    bin="$root/bin"
    echo "Publishing the harness, the front and the stdio sample (Native AOT)…"
    dotnet publish "$repo/src/Harness/TheKrystalShip.Harness.csproj" -c Release -r linux-x64 -o "$bin/harness" -v q -nologo >"$root/logs/publish.log"
    dotnet publish "$repo/src/Front/TheKrystalShip.Assistant.Front.csproj" -c Release -r linux-x64 -o "$bin/front" -v q -nologo >>"$root/logs/publish.log"
    dotnet publish "$repo/tests/Agent.Mcp.Core.Sample/Agent.Mcp.Core.Sample.csproj" -c Release -r linux-x64 -o "$bin/sample" -v q -nologo >>"$root/logs/publish.log"
fi
sample="$bin/sample/agent-mcp-core-sample"
# The sample runs from the run's own copy, so every process this run starts is found under its directory.
mkdir -p "$root/agent" && cp "$sample" "$root/agent/" && sample="$root/agent/agent-mcp-core-sample"

# The harness with nothing of a host's: its state goes to the account's profile (a home of the run's own), and the one
# agent is the sample, started as its child.
# Runs a program with the environment given and nothing else of this shell's: every exported variable is dropped first,
# so a value (the model's key among them) is handed over in the environment and never on a command line.
clean() {
    local name
    for name in $(compgen -e); do unset "$name" 2>/dev/null || true; done
}

start_harness() {
    (
        cd "$bin/harness"
        key="$(<"$key_file")"
        path="$PATH" user="${USER:-}"
        clean
        export PATH="$path" HOME="$home" USER="$user"
        export Harness__Listen="$harness"
        export Llm__Endpoint="$model" Llm__LlamaCpp__ApiKey="$key" Llm__Family="$family" Llm__Variant="$variant"
        export Assistant__Agents__local__Name="This machine" Assistant__Agents__local__Command="$sample"
        exec ./tks-assistant >>"$root/logs/harness.log" 2>&1
    ) &
    harness_pid=$!
    disown "$harness_pid" 2>/dev/null || true
    pids+=("$harness_pid")
}

start_harness
# The person's name is not the machine owner's, so a reply that names the owner read it from the program's tool.
(
    cd "$bin/front"
    path="$PATH" user="${USER:-}"
    clean
    export PATH="$path" HOME="$home" USER="$user"
    export Front__Listen="$front" Front__Harness__Address="$harness" Front__Agents__local__Origin="$site"
    export Front__Person__DisplayName="Sam Tester"
    exec ./tks-assistant-front >"$root/logs/front.log" 2>&1
) &
front_pid=$!
pids+=("$front_pid")
(exec python3 -m http.server "$site_port" --bind 127.0.0.1 --directory "$root/site" >"$root/logs/site.log" 2>&1) &
pids+=($!)
(exec python3 -m http.server "$other_port" --bind 127.0.0.1 --directory "$root/other" >"$root/logs/other.log" 2>&1) &
pids+=($!)

registered() { curl -sf "$front/health" | grep -q '"registered":true'; }
echo "Starting…"
until_true 120 registered || { fail "the harness read the program's definition"; exit 1; }
pass "the harness read the program's definition, and the front says the agent is there"

status() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
person="$(id -un)"

echo "The person, from a page on the agent's site:"
result="$(node "$here/page.mjs" "$playwright" "$site/page.html" "$other/page.html" "$front" "$harness")"
field() {
    python3 -c '
import json, sys
value = json.loads(sys.argv[1])
for key in sys.argv[2].split("."):
    value = value.get(key) if isinstance(value, dict) else None
print("" if value is None else value)' "$result" "$1"
}
check "the turn is answered (200)" test "$(field turn.status)" = 200
reply="$(field turn.body.text)"
echo "    reply: $reply"
check "the reply names the machine's owner, $person" grep -qi -- "$person" <<<"$reply"
conversation="$(curl -s -H 'X-Assistant-Agent: local' "$harness/people/local/conversations/standalone-check")"
check "the model called the program's tool" grep -q 'what_time' <<<"$conversation"
check "the page cannot reach the harness itself" test -n "$(field siteToHarness.rejected)"
check "the page cannot post to the harness itself" test -n "$(field siteToHarnessPost.rejected)"

echo "A page of another site:"
check "its turn does not complete" test -n "$(field otherToFront.rejected)"
check "its read does not complete" test -n "$(field otherToFrontRead.rejected)"
conversations="$(curl -s -H 'X-Assistant-Agent: local' "$harness/people/local/conversations")"
check "no turn of it reached the harness, beside the site's own" \
    bash -c 'grep -q standalone-check <<<"$1" && ! grep -q other-site <<<"$1"' _ "$conversations"

echo "The guards, asked directly:"
check "the front refuses another origin (403)" test "$(status -H 'Origin: https://evil.example' "$front/conversations")" = 403
check "the front refuses a host beyond this machine (403)" test "$(status -H 'Host: rebound.example' "$front/conversations")" = 403
check "the front refuses another site's page with no origin (403)" test "$(status -H 'Sec-Fetch-Site: cross-site' "$front/conversations")" = 403
check "the harness refuses any origin (403)" test "$(status -H 'X-Assistant-Agent: local' -H "Origin: $site" "$harness/people/local/conversations")" = 403
check "the harness refuses a browser's request with no origin (403)" test "$(status -H 'X-Assistant-Agent: local' -H 'Sec-Fetch-Site: none' "$harness/people/local/conversations")" = 403
check "the harness answers a program (200)" test "$(status -H 'X-Assistant-Agent: local' "$harness/people/local/conversations")" = 200

echo "State and lifecycle:"
check "the state is kept in the account's profile" test -s "$home/.local/state/tks-assistant/assistant.db"
child() { pgrep -f "^$sample" || true; }
first="$(child)"
check "the program runs as the harness's one child" test "$(ps -o ppid= -p "${first:-0}" 2>/dev/null | tr -d ' ')" = "$harness_pid"
kill -9 "$harness_pid"
gone() { [[ -z "$(child)" ]]; }
check "a harness killed outright leaves no program behind" until_true 20 gone
start_harness
up() { curl -sf "$harness/health" >/dev/null; }
until_true 60 up || { fail "the harness started again"; exit 1; }
again="$(curl -s -H 'Content-Type: application/json' -d '{"prompt":"Whose machine is this? Find out with your tools.","conversationId":"standalone-again","messageId":"m1"}' "$front/turn")"
check "a program that names no site reaches the front's only agent, and is answered" grep -qi -- "$person" <<<"$again"
second="$(child)"
check "the program was started again" test -n "$second" -a "$second" != "$first"

echo "The chat page, served by the front at its own address:"
if [[ ! -f "$page/index.html" ]]; then
    fail "the page is built at $page (npm run build in page/)"
else
    kill "$front_pid"; wait "$front_pid" 2>/dev/null || true
    (
        cd "$bin/front"
        path="$PATH" user="${USER:-}"
        clean
        export PATH="$path" HOME="$home" USER="$user"
        export Front__Listen="$front" Front__Harness__Address="$harness" Front__Agents__local__Origin="$front"
        export Front__Person__DisplayName="Sam Tester" Front__PageDirectory="$page"
        exec ./tks-assistant-front >>"$root/logs/front.log" 2>&1
    ) &
    pids+=($!)
    until_true 60 registered || fail "the front started again with its page"
    chat="$(node "$here/chat.mjs" "$playwright" "$front" "$person" "$root/logs/chat.png")"
    result="$chat"
    check "the chat sends a message and the reply names the machine's owner" test "$(field answered)" = True
    check "no request of the page was refused" test "$(field refused)" = "[]"
    [[ -n "${KEEP_SCREENSHOT:-}" ]] && cp "$root/logs/chat.png" "$KEEP_SCREENSHOT"
fi

echo
if [[ $failures -eq 0 ]]; then echo "Every check passed."; else echo "$failures check(s) failed."; exit 1; fi
