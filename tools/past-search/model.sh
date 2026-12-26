#!/usr/bin/env bash
# Runs a command against one of the small models of this measurement on another computer's graphics card, in the manner of
# ../suite/elsewhere.sh, which starts the 12B.
#
#   TKS_SUITE_REMOTE=<ssh host> tools/past-search/model.sh <embed|embed-many|qwen-rerank|bge-rerank|e2b|e4b> <command> [arguments]
#
# The other computer runs Windows, answers ssh, and holds llama.cpp in PAST_SEARCH_REMOTE_LLAMA and the model files in
# PAST_SEARCH_REMOTE_DIR (README.md names them). The server listens on that computer's loopback address alone and is reached
# through ssh, so it opens no port there. It ends with this script, and with the connection. It takes the lock elsewhere.sh takes,
# so one run at a time has the card. When less than the model needs is free, nothing is started: somebody is using it.
#
# At the end it says how much of the card the server took at most, as Windows counts it for that process.
set -uo pipefail

remote=${TKS_SUITE_REMOTE:?names the ssh host whose card is used}
llama=${PAST_SEARCH_REMOTE_LLAMA:-E:\\tks-assistant\\llama.cpp}
dir=${PAST_SEARCH_REMOTE_DIR:-E:\\llm\\phase-3}
port=${TKS_SUITE_REMOTE_PORT:-8091}
[[ $# -gt 1 ]] || { echo "model: name the model and the command to run" >&2; exit 2; }
model=$1; shift
chat='--jinja -c 32768 -np 1 -b 2048 -ub 1024 --flash-attn on --cache-type-k q8_0 --cache-type-v q8_0 --cache-ram 0'
case $model in
    embed)       file=embeddinggemma-2-q8_0.gguf;      free=1500; flags='--embedding -c 4096 -b 4096 -ub 4096' ;;
    embed-many)  file=embeddinggemma-2-q8_0.gguf;      free=1500; flags="--embedding -c 32768 -np ${PAST_SEARCH_SLOTS:-16} -b 2048 -ub 2048 --flash-attn on" ;;
    qwen-rerank) file=qwen3-reranker-0.6b-q8_0.gguf;   free=2500; flags='--reranking -c 2560 -np 4 -b 640 -ub 640 --flash-attn on' ;;
    bge-rerank)  file=bge-reranker-v2-m3-Q8_0.gguf;    free=2500; flags='--reranking -c 2560 -np 4 -b 640 -ub 640' ;;
    e2b)         file=gemma-4-E2B_q4_0-it.gguf;        free=5000; flags=$chat ;;
    e4b)         file=gemma-4-E4B_q4_0-it.gguf;        free=7000; flags=$chat ;;
    *) echo "model: no model $model" >&2; exit 2 ;;
esac

# One run at a time has the card. The next one waits for it.
exec 9>"${XDG_RUNTIME_DIR:-/tmp}/tks-suite-elsewhere.lock"
flock -n 9 || { echo "model: another run has the card on $remote; waiting for it" >&2; flock 9; }

work=$(mktemp -d)
key=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
(umask 077; printf '%s' "$key" >"$work/key")

# The key comes in on the first line, so it is on no command line. The server ends when the process that serves this connection
# does: only the first line of the input arrives there, and its end never does.
read -r -d '' script <<'PS'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:LLAMA_API_KEY = [Console]::In.ReadLine()
$at = Get-CimInstance Win32_Process -Filter "ProcessId=$PID"
while ($at -and $at.Name -notlike 'sshd*') { $at = Get-CimInstance Win32_Process -Filter "ProcessId=$($at.ParentProcessId)" }
if (-not $at) { 'model: this is no ssh connection'; exit 3 }
$connection = Get-Process -Id $at.ProcessId
Set-Location '@DIR@'
$left = [int](nvidia-smi --query-gpu=memory.free --format=csv,noheader,nounits)
if ($left -lt @FREE@) { "model: only $left MiB of the card are free, @FREE@ are needed"; exit 3 }
if (Get-Process llama-server -ErrorAction SilentlyContinue) { 'model: a model server is running there already'; exit 3 }
$most = 0
Set-Content memory.txt 'not measured'
$log = '@DIR@\server.log'
$server = Start-Process '@LLAMA@\llama-server.exe' '-m @FILE@ --host 127.0.0.1 --port @PORT@ -ngl 999 --no-ui @FLAGS@' -WindowStyle Hidden -PassThru -RedirectStandardError $log -RedirectStandardOutput "$log.out"
try {
    "started $($server.Id)"
    while (-not $connection.HasExited -and -not $server.HasExited) {
        $now = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter "Name like 'pid_$($server.Id)_%'" -ErrorAction SilentlyContinue
        $held = [int](($now | Measure-Object DedicatedUsage -Sum).Sum / 1MB)
        if ($held -gt $most) { $most = $held; Set-Content memory.txt "$most MiB" }
        Start-Sleep 1
    }
}
finally { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
[Environment]::Exit(0)
PS
script=${script//@DIR@/$dir}; script=${script//@FREE@/$free}; script=${script//@PORT@/$port}; script=${script//@LLAMA@/$llama}
script=${script//@FILE@/$file}; script=${script//@FLAGS@/$flags}
encoded=$(printf '%s' "$script" | iconv -t UTF-16LE | base64 -w0)

mkfifo "$work/in"
ssh -o ConnectTimeout=8 -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 \
    -L "127.0.0.1:$port:127.0.0.1:$port" "$remote" "powershell -NoProfile -EncodedCommand $encoded" \
    <"$work/in" >"$work/out" 2>"$work/err" 9>&- &
link=$!
exec 7>"$work/in"
printf '%s\n' "$key" >&7

# shellcheck disable=SC2329
finish() {
    trap '' HUP INT TERM PIPE
    kill "$link" 2>/dev/null
    local ended=0
    for _ in $(seq 1 12); do
        sleep 2
        ssh -o ConnectTimeout=8 -o BatchMode=yes "$remote" \
            'powershell -NoProfile -Command "if (Get-Process llama-server -ErrorAction SilentlyContinue) { exit 1 }"' \
            </dev/null >/dev/null 2>&1 && { ended=1; break; }
    done
    echo "model: $model took of the card at most: $(ssh -o ConnectTimeout=8 -o BatchMode=yes "$remote" "type $dir\\memory.txt" </dev/null 2>/dev/null | tr -d '\r')" >&2
    if ((ended)); then
        echo "model: the server on $remote has ended" >&2
    else
        echo "model: a server may still run on $remote" >&2
    fi
    rm -r "$work"
}
trap finish EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

for ((i = 0; ; i++)); do
    curl -fsS -o /dev/null --max-time 2 "http://127.0.0.1:$port/health" 2>/dev/null && break
    if ! kill -0 "$link" 2>/dev/null || ((i >= 90)); then
        grep -hv '^\*\*' "$work/out" "$work/err" >&2
        echo "model: no server on $remote" >&2
        exit 1
    fi
    sleep 1
done
echo "model: $model on $remote answers" >&2

Llm__Endpoint="http://127.0.0.1:$port" TKS_SUITE_MODEL_KEY_FILE="$work/key" PAST_SEARCH_MODEL="$model" "$@" 7>&- 9>&-
