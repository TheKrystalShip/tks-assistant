#!/usr/bin/env bash
# Runs a command with the graphics card and the model server to itself, such as a whole run of the suite.
#
#   tools/suite/alone.sh <command> [arguments]
#
# The live assistant is stopped first, because it lends the graphics card while nobody uses it and would stop the model server
# under it. Whatever comes of the command, every service that was active is started again and checked.
set -uo pipefail

export SUDO_ASKPASS=${SUDO_ASKPASS:-$HOME/.local/bin/tks-askpass}
model=tks-model-server
lenders=(tks-assistant-front tks-assistant kgsm-assistant)

# One run at a time has the card. A second one that found the services stopped would leave them so, and have the live assistant
# started again under it when the first ends.
exec 9>"${XDG_RUNTIME_DIR:-/tmp}/tks-suite-alone.lock"
flock -n 9 || { echo "alone: another run has the card; waiting for it" >&2; flock 9; }

child=""
active=()
for unit in "${lenders[@]}" "$model"; do
    # A unit that somebody restarts at this moment is not active for a while, and a stop now would leave it so.
    for _ in $(seq 1 120); do
        [[ -z $(systemctl show --property Job --value "$unit") ]] && break
        sleep 1
    done
    systemctl is-active --quiet "$unit" && active+=("$unit")
done

# Run by the trap below.
# shellcheck disable=SC2329
restore() {
    local failed=0
    # A second signal, as timeout sends, would end this halfway, and so would a line written to nobody.
    trap '' HUP INT TERM PIPE
    if [[ -n $child ]]; then
        kill -TERM "$child" 2>/dev/null
        wait "$child"
    fi
    for ((i = ${#active[@]} - 1; i >= 0; i--)); do
        sudo -A systemctl start "${active[$i]}"
        if systemctl is-active --quiet "${active[$i]}"; then
            echo "alone: ${active[$i]} is active" >&2
        else
            echo "alone: ${active[$i]} did NOT start again" >&2
            failed=1
        fi
    done
    return "$failed"
}
trap restore EXIT
# A shell ended by a signal runs no EXIT trap of its own accord.
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

sudo -A systemctl stop "${lenders[@]}"
sudo -A systemctl start "$model"
for _ in $(seq 1 60); do
    curl -fsS -o /dev/null http://127.0.0.1:8081/health && break
    sleep 1
done

# Waited for, since a shell hears a signal only between its commands.
"$@" 9>&- &
child=$!
wait "$child"
code=$?
child=""
exit "$code"
