#!/usr/bin/env bash
# Proves the box on this host: its wall, then blueprints that work and broken copies of them, each of which has to fail at its own step.
#   tools/box-check/check.sh [name]...     all of them, about a quarter of an hour, or only those named (wall, factorio, bad-yaml, ...)
#
# It downloads and runs real servers, one after another, since the box holds one job. The verdicts are kept in the folder it names.
set -uo pipefail

readonly SHIPPED=/opt/kgsm/blueprints
out="$(mktemp -d "${TMPDIR:-/tmp}/box-check.XXXXXX")" failed=0
wanted=" $* "
echo "verdicts: $out"

asked() { [[ "$wanted" == "  " || "$wanted" == *" $1 "* ]]; }
say() { printf '%-16s %s\n' "$1" "$2"; }

# <name> <step it has to fail at, or pass> <words its answer has to hold> <seconds to be ready> <game> [sed expression]...
trial() {
    local name="$1" step="$2" words="$3" wait="$4" game="$5" file="$out/$1.bp.yaml" began=$SECONDS got
    asked "$name" || return 0
    shift 5
    cp "$SHIPPED/$game.bp.yaml" "$file"
    local change
    for change in "$@"; do
        sed -i -E "$change" "$file"
        cmp -s "$file" "$SHIPPED/$game.bp.yaml" && { say "$name" "WRONG: the change '$change' changed nothing"; failed=1; return; }
    done

    tks-box try "$file" --job box-check --wait "$wait" > "$out/$name.json" 2>&1
    got="$(jq -r 'if .passed then "pass" else .failedAt // "no verdict" end' "$out/$name.json" 2>/dev/null || echo "no verdict")"
    if [[ "$got" == "$step" ]] && grep -qF -- "$words" "$out/$name.json" && [[ "$(jq -r .sha256 "$out/$name.json")" == "$(sha256sum < "$file" | cut -d' ' -f1)" ]]; then
        say "$name" "ok: $got, $((SECONDS - began)) s. $(jq -r '.problems | join("; ")' "$out/$name.json")"
    else
        say "$name" "WRONG: $got where $step was due, with '$words'. See $out/$name.json"
        failed=1
    fi
}

# Every address of this host, its router and what was given in BOX_CHECK_PLACES must be closed to a job, and the internet open.
# A place that does not answer the host either proves nothing, so it is left out and said.
wall() {
    asked wall || return 0
    local address place places=() answer
    local -a tried=()
    for address in $(ip -4 -o addr | awk '{ sub("/.*", "", $4); print $4 }') "$(getent ahostsv4 "$(. /etc/tks-box/tks-box.env && echo "$TKS_BOX_PUBLIC_NAME")" | awk 'NR == 1 { print $1 }')"; do
        for place in $(ss -Hltn | awk '{ print $4 }' | grep -oE '[0-9]+$' | sort -un); do tried+=("$address:$place"); done
    done
    tried+=("$(ip route | awk '/^default/ { print $3; exit }'):80")
    read -r -a more <<< "${BOX_CHECK_PLACES:-}"
    tried+=("${more[@]}")
    for place in "${tried[@]}"; do
        timeout 2 bash -c "exec 3<>/dev/tcp/${place%:*}/${place##*:}" 2>/dev/null && places+=("$place")
    done

    answer="$(tks-box reach "${places[@]}" api.steampowered.com:443)"
    echo "$answer" > "$out/wall.txt"
    if [[ "$(grep -c ' closed$' "$out/wall.txt")" == "${#places[@]}" ]] && grep -q '^api.steampowered.com:443 open$' "$out/wall.txt"; then
        say wall "ok: ${#places[@]} places that answer this host are closed to a job, and the internet is open"
    else
        say wall "WRONG: open to a job: $(grep ' open$' "$out/wall.txt" | tr '\n' ' ')"
        failed=1
    fi
}

wall
trial bad-yaml       valid   'line 2,'                 300 factorio   's/^name: factorio/name: [factorio/'
trial no-program     valid   'executable_file'        300 factorio   's/^  executable_file: .*/  executable_file: ""/'
trial factorio       pass    'Hosting game'           120 factorio
trial wrong-program  program 'files that can be run'  120 terraria   's/^  executable_file: .*/  executable_file: terraria-server/'
trial wrong-port     ports   '34197/udp'              120 factorio   's/^  ports: .*/  ports: "34198"/'
trial wrong-ready    ready   'startup_success_regex'  30  factorio   's/^startup_success_regex: .*/startup_success_regex: Server is up/'
trial deaf-stop      stop    'still ran'              120 factorio   's#^  stop_command: .*#  stop_command: please end#'
trial at-a-prompt    ready   'Choose World'           45  terraria   's/^  executable_arguments: .*/  executable_arguments: ""/'
# Python in the server's place takes 9 GB and would then wait: it has to be ended by the limit, and the job to go on and say so.
trial memory         ready   'ended by itself'        30  terraria   's/^  executable_file: .*/  executable_file: python3/' "s/^  executable_arguments: .*/  executable_arguments: \"-c x=b'x'*(9<<30);input()\"/"
trial terraria       pass    'Server started'         300 terraria
trial wrong-steam-id install ''                       120 corekeeper 's/^  steam_app_id: .*/  steam_app_id: 999999999/'
# Without -port the game is joined by its id over Steam and opens none of its own, so the port the blueprint names is taken out.
trial corekeeper     pass    'GameID'                 120 corekeeper 's/^  ports: .*/  ports: ""/'
trial valheim        pass    'Opened Steam server'    600 valheim
asked end && { tks-box end > /dev/null; say end "ok: the disk is emptied"; }
exit "$failed"
