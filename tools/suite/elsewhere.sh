#!/usr/bin/env bash
# Runs a command against a model server on another computer's graphics card, such as a whole run of the suite, while this
# computer's card stays with whoever has it.
#
#   TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh <command> [arguments]
#
# The other computer runs Windows, answers ssh, and holds llama.cpp and the model files in TKS_SUITE_REMOTE_DIR
# (E:\tks-assistant by default, the folder deploy/windows makes). The server listens on that computer's loopback address alone
# and is reached through ssh, so it opens no port there. It ends with this script, and with the connection.
#
# It takes most of a 12 GB card. When less than TKS_SUITE_REMOTE_FREE MiB is free, nothing is started: somebody is using it.
# Figures compare only between runs on the same card.
set -uo pipefail

remote=${TKS_SUITE_REMOTE:?names the ssh host whose card is used}
dir=${TKS_SUITE_REMOTE_DIR:-E:\\tks-assistant}
free=${TKS_SUITE_REMOTE_FREE:-9900}
port=${TKS_SUITE_REMOTE_PORT:-8091}
[[ $# -gt 0 ]] || { echo "elsewhere: name the command to run" >&2; exit 2; }

# One run at a time has the card. The next one waits for it.
exec 9>"${XDG_RUNTIME_DIR:-/tmp}/tks-suite-elsewhere.lock"
flock -n 9 || { echo "elsewhere: another run has the card on $remote; waiting for it" >&2; flock 9; }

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
if (-not $at) { 'elsewhere: this is no ssh connection'; exit 3 }
$connection = Get-Process -Id $at.ProcessId
Set-Location '@DIR@'
$left = [int](nvidia-smi --query-gpu=memory.free --format=csv,noheader,nounits)
if ($left -lt @FREE@) { "elsewhere: only $left MiB of the card are free, @FREE@ are needed"; exit 3 }
if (Get-Process llama-server -ErrorAction SilentlyContinue) { 'elsewhere: a model server is running there already'; exit 3 }
$env:LLAMA_ARG_MODEL = 'models\gemma-4-12b-it-qat-q4_0.gguf'
$env:LLAMA_ARG_MMPROJ = 'models\gemma-4-12b-it-qat-mmproj.gguf'
$env:LLAMA_ARG_IMAGE_MAX_TOKENS = '1120'
$env:LLAMA_ARG_SPEC_TYPE = 'draft-mtp'
$env:LLAMA_ARG_SPEC_DRAFT_MODEL = 'models\mtp-gemma-4-12b-q8_0.gguf'
$env:LLAMA_ARG_SPEC_DRAFT_CACHE_TYPE_K = 'q8_0'
$env:LLAMA_ARG_SPEC_DRAFT_CACHE_TYPE_V = 'q8_0'
$env:LLAMA_ARG_HOST = '127.0.0.1'
$env:LLAMA_ARG_PORT = '@PORT@'
$env:LLAMA_ARG_N_PARALLEL = '2'
$env:LLAMA_ARG_CTX_SIZE = '69632'
$flags = '--jinja -r </s> -ngl 999 --cache-type-k q8_0 --cache-type-v q8_0 --flash-attn on -b 2048 -ub 1280 --spec-draft-n-ubatch 512 --cache-ram 0 --ctx-checkpoints 0 --context-shift --keep 4 --no-ui'
$log = Join-Path $env:TEMP 'tks-suite-model-server.log'
$server = Start-Process 'llama.cpp\llama-server.exe' $flags -WindowStyle Hidden -PassThru -RedirectStandardError $log -RedirectStandardOutput "$log.out"
try {
    "started $($server.Id)"
    while (-not $connection.HasExited -and -not $server.HasExited) { Start-Sleep 1 }
}
finally { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
[Environment]::Exit(0)
PS
script=${script//@DIR@/$dir}; script=${script//@FREE@/$free}; script=${script//@PORT@/$port}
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
    if ((ended)); then
        echo "elsewhere: the model server on $remote has ended" >&2
    else
        echo "elsewhere: a model server may still run on $remote" >&2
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
        echo "elsewhere: no model server on $remote" >&2
        exit 1
    fi
    sleep 1
done
echo "elsewhere: the model server on $remote answers" >&2

Llm__Endpoint="http://127.0.0.1:$port" TKS_SUITE_MODEL_KEY_FILE="$work/key" "$@" 7>&- 9>&-
