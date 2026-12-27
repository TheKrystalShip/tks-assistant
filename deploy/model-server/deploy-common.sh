#!/usr/bin/env bash
#
# deploy-common.sh — the shared parameter block + helpers for this project's deploy scripts.
#
# Sourced by BOTH deploy/setup.sh (the one-shot privileged host provisioning) and
# deploy/deploy.sh (the headless code delivery). Every path, unit name and user lives here
# exactly once, so the two entry points can never disagree about what this project installs.
#
# This file is vendored per repo — each kgsm-* repo carries its own copy so a standalone clone
# deploys with no umbrella checkout present. The canonical source is
# tks/scripts/deploy-template/; edit the PROJECT BLOCK below and leave the rest alone.
#
# Not executable on its own.

# This file only DEFINES things; every variable below is consumed by the two scripts that
# source it, which shellcheck cannot see from here.
# shellcheck disable=SC2034

set -euo pipefail

# ── Identity (needed by the project block below) ──────────────────────────────
#
# This repository deploys two projects, each a template instance in its own directory under deploy/
# (deploy/model-server, deploy/harness): DEPLOY_DIR is this project's, REPO_DIR the repository's.
DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${DEPLOY_DIR}/../.." && pwd)"

# The user that owns the install and runs the service. Everything is provisioned FOR this
# user so that day-to-day deploys need no privilege at all.
DEPLOY_USER="${KGSM_DEPLOY_USER:-$(id -un)}"
DEPLOY_GROUP="${KGSM_DEPLOY_GROUP:-$(id -gn)}"

# ── PROJECT BLOCK — the only part that changes per repo ───────────────────────
# What this repository deploys is the organization's model server. Its libraries are NuGet
# packages and deploy nowhere.
PROJECT="tks-model-server"

# The systemd units this project owns, as filenames under deploy/. The FIRST one is the
# primary service (the thing deploy.sh bounces and health-checks).
UNITS=("${PROJECT}.service")

# Started at boot, with the chat model loaded.
ENABLE_UNITS=("${PROJECT}.service")

# What deploy.sh writes: the models. The server itself is llama.cpp's own binary, from the
# host's package manager, so there is no build to install.
PREFIX="/var/lib/llama"
MODELS_DIR="${PREFIX}/models"

# Operator config. Root-owned dir, group-readable env file — seeded from the template ONCE by
# setup.sh and never touched again (secrets survive every redeploy).
ENV_DIR="/etc/${PROJECT}"
ENV_FILE="${ENV_DIR}/${PROJECT}.env"
# The repo template setup.sh seeds ENV_FILE from. Leave empty for a project with no env file.
ENV_EXAMPLE="${DEPLOY_DIR}/${PROJECT}.env.example"
# The models and what each is loaded with. Seeded and left alone like the env file, which names it.
PRESETS_EXAMPLE="${DEPLOY_DIR}/presets.ini.example"

# Health verification. A model takes seconds to load, so the probe is given a minute or two.
HEALTH_TRIES="${HEALTH_TRIES:-180}"

# Not a component of any product: no config descriptor.
LEAF_DESCRIPTOR=""
LEAF_ID=""

# Render a unit file to stdout. This is where per-host substitution happens; the repo's
# deploy/<unit> is the template. Override the sed for a project with no User=/Group= to rewrite.
render_unit() {   # $1 = unit filename
    sed "s/^User=.*/User=${DEPLOY_USER}/; s/^Group=.*/Group=${DEPLOY_GROUP}/" \
        "${DEPLOY_DIR}/$1"
}

# A value from the host's env file, or the second argument when it sets none.
env_value() {   # $1 = key, $2 = default
    local line=""
    [[ -r "$ENV_FILE" ]] && line="$(grep -E "^[[:space:]]*$1[[:space:]]*=" "$ENV_FILE" | tail -n 1)" || true
    local value="${line#*=}"
    printf '%s' "${value:-$2}"
}

# /health is the router's own, so the probe asks for the state of the models: one is loaded.
health_probe() {
    local host port
    host="$(env_value LLAMA_ARG_HOST 127.0.0.1)"
    [[ "$host" == "0.0.0.0" ]] && host=127.0.0.1
    port="$(env_value LLAMA_ARG_PORT 8080)"
    # The key goes in on standard input, so it is on no command line.
    sed -n 's/^[^#[:space:]].*/Authorization: Bearer &/p' "$KEY_FILE" | head -n 1 \
        | curl -fsS --max-time 2 -H @- "http://${host}:${port}/models" 2>/dev/null | grep -q '"value":"loaded"'
}

# The presets file, as the env file names it.
PRESETS_FILE="$(env_value LLAMA_ARG_MODELS_PRESET "${ENV_DIR}/presets.ini")"

# Every model path the presets name, one per line.
configured_models() {
    [[ -r "$PRESETS_FILE" ]] || return 0
    grep -E '^[[:space:]]*(model|mmproj|spec-draft-model)[[:space:]]*=' "$PRESETS_FILE" \
        | sed 's/^[^=]*=[[:space:]]*//; s/[[:space:]]*$//'
}

# Whether the server can start: it has presets, and every model they name is on disk.
models_present() {
    local m
    [[ -r "$PRESETS_FILE" ]] || return 1
    while IFS= read -r m; do
        [[ -z "$m" || -s "$m" ]] || return 1
    done < <(configured_models)
}

# The keys callers present. Readable by the account the server runs as, and by nobody else.
KEY_FILE="$(env_value LLAMA_ARG_API_KEY_FILE "${ENV_DIR}/api-keys")"

# Whether the server listens beyond this machine.
listens_beyond_loopback() {
    case "$(env_value LLAMA_ARG_HOST 127.0.0.1)" in
        127.*|localhost|::1) return 1 ;;
        *)                   return 0 ;;
    esac
}

# How many keys the key file holds: its lines that are neither blank nor comments.
key_count() {
    [[ -r "$KEY_FILE" ]] || { printf '0'; return 0; }
    grep -cvE '^[[:space:]]*(#|$)' "$KEY_FILE" || true
}

# Anything else one-shot and privileged this project needs provisioned. setup.sh calls it once
# the units are live; deploy.sh never does. Keep it idempotent — setup.sh is re-runnable. Use
# "$SUDO" for privileged steps.
setup_project_extras() {
    if [[ ! -d "$MODELS_DIR" ]]; then
        log "creating ${MODELS_DIR} (owned by ${DEPLOY_USER}) — deploy.sh fetches the models into it"
        $SUDO install -d -m 0755 -o "$DEPLOY_USER" -g "$DEPLOY_GROUP" "$MODELS_DIR"
    fi

    if [[ ! -e "$PRESETS_FILE" ]]; then
        log "creating ${PRESETS_FILE} from template — the models this server holds"
        $SUDO install -m 0644 "$PRESETS_EXAMPLE" "$PRESETS_FILE"
    fi

    # The key file exists from the start, empty, so the unit's LLAMA_ARG_API_KEY_FILE always names a
    # file. Its keys are secrets an administrator adds; nothing here writes one.
    if ! $SUDO test -e "$KEY_FILE"; then
        log "creating ${KEY_FILE} (no keys yet — the server asks for none until one is added)"
        printf '# One key per line, under a comment naming the assistant that presents it.\n' \
            | $SUDO install -m 0640 -g "$DEPLOY_GROUP" /dev/stdin "$KEY_FILE"
    fi

    # The machines allowed to reach the port, admitted through ufw and nothing else — on a host whose
    # firewall is its only perimeter, the key alone is not the boundary. A rule is added once; an
    # address dropped from the list keeps its rule until `ufw delete` removes it.
    local allow port addr
    allow="$(env_value TKS_MODEL_SERVER_ALLOW_FROM "")"
    port="$(env_value LLAMA_ARG_PORT 8080)"
    if [[ -n "$allow" ]]; then
        if command -v ufw >/dev/null && $SUDO ufw status 2>/dev/null | grep -q '^Status: active'; then
            for addr in $allow; do
                log "admitting ${addr} to port ${port}/tcp through ufw"
                $SUDO ufw allow proto tcp from "$addr" to any port "$port" comment "$PROJECT" >/dev/null
            done
        else
            warn "TKS_MODEL_SERVER_ALLOW_FROM is set but ufw is not active here — admit ${allow} to"
            warn "port ${port}/tcp in whatever firewall this host has."
        fi
    fi
}
# ── END PROJECT BLOCK ─────────────────────────────────────────────────────────

# ── Derived paths (do not edit) ───────────────────────────────────────────────
# Where the REAL unit files live: a user-owned directory beside the project's config. systemd
# reaches them through a symlink at /etc/systemd/system/<unit> that setup.sh plants once. This
# is what lets deploy.sh update a unit with no sudo — it writes a file it owns, then asks
# systemd (via the polkit grant) to re-read it.
UNIT_DIR="${ENV_DIR}/systemd"
SYSTEMD_DIR="/etc/systemd/system"

# The polkit grant setup.sh installs: lets DEPLOY_USER drive systemctl for THIS project's units
# with no password and no interactive auth agent.
POLKIT_DST="/etc/polkit-1/rules.d/48-${PROJECT}-deploy.rules"

# The polkit rule's CONTENT is a committed file, not a heredoc, so what the host grants can be
# read and reviewed without running anything. Only the deploying user and the unit list cannot be
# known until install time, and those are the template's two placeholders.
POLKIT_TEMPLATE="${DEPLOY_DIR}/polkit/48-${PROJECT}-deploy.rules.in"

render_polkit_rule() {
    [[ -f "$POLKIT_TEMPLATE" ]] || { err "missing polkit template: ${POLKIT_TEMPLATE}"; return 1; }

    local units_js="" u
    for u in "${UNITS[@]}"; do
        units_js+="        \"${u}\": true,"$'\n'
    done
    units_js="${units_js%$'\n'}"

    local rendered
    rendered="$(< "$POLKIT_TEMPLATE")"
    rendered="${rendered//@PROJECT@/${PROJECT}}"
    rendered="${rendered//@DEPLOY_USER@/${DEPLOY_USER}}"
    rendered="${rendered//@UNITS@/${units_js}}"
    printf '%s\n' "$rendered"
}

SERVICE="${UNITS[0]}"           # the primary unit, e.g. kgsm-api.service
PUBLISH_DIR="${REPO_DIR}/artifacts/publish"

# Where a component's config descriptor lands, and the two are separate directories because leaves and
# anchors are separate things. A LEAF is run by this node: kgsm-api scans the leaves directory, holds
# no list of its own, and a new leaf becomes configurable by landing a file there. An ANCHOR serves one
# capability to the whole cluster and is a peer of every node in it — sharing a machine with one is a
# deployment coincidence — so its descriptor records what runs here and is read by nothing that
# administers this node's services.
#
# Which directory a project uses is decided by the SUFFIX of the descriptor its build produced, and the
# generator refuses a suffix that disagrees with the identity the component declares. So a component
# cannot reach the wrong directory without failing its own build.
LEAF_DESCRIPTOR_DIR="${KGSM_LEAF_DESCRIPTOR_DIR:-/var/lib/kgsm/leaves}"
ANCHOR_DESCRIPTOR_DIR="${KGSM_ANCHOR_DESCRIPTOR_DIR:-/var/lib/kgsm/anchors}"

# Privileged-call indirection, used by setup.sh ONLY. deploy.sh never calls this. An automated
# run can set SUDO='sudo -A' + SUDO_ASKPASS=… to provision without an interactive prompt; no
# password is ever stored in the repo.
SUDO="${SUDO:-sudo}"

# ── Output helpers ────────────────────────────────────────────────────────────
log()  { printf '\033[1;34m>> %s\033[0m\n' "$*"; }
warn() { printf '\033[1;33m** %s\033[0m\n' "$*" >&2; }
err()  { printf '\033[1;31m!! %s\033[0m\n' "$*" >&2; }

# ── Shared preflight ──────────────────────────────────────────────────────────

# Refuse to run as root. Both entry points build/publish as the invoking user so the source
# tree never gains root-owned obj/bin, and setup.sh templates the grants with a real user.
refuse_root() {
    if [[ "${EUID:-$(id -u)}" -eq 0 ]]; then
        err "do NOT run this as root — run it as the service-owning user."
        err "setup.sh sudo's the few steps that need it; deploy.sh needs no privilege at all."
        exit 1
    fi
}

# The contract deploy.sh enforces before it touches anything: this host has been provisioned.
# A missing piece means setup.sh has not run (or has been undone) — say so and stop, rather
# than half-deploying or blocking on a password prompt that will never be answered.
require_setup() {
    local u problem=0

    [[ -d "$PREFIX" && -w "$PREFIX" ]] || {
        err "install prefix ${PREFIX} is missing or not writable by $(id -un)."; problem=1; }
    [[ -d "$UNIT_DIR" && -w "$UNIT_DIR" ]] || {
        err "unit directory ${UNIT_DIR} is missing or not writable by $(id -un)."; problem=1; }

    for u in "${UNITS[@]}"; do
        if [[ ! -L "${SYSTEMD_DIR}/${u}" ]]; then
            err "${SYSTEMD_DIR}/${u} is not a symlink into ${UNIT_DIR}."; problem=1
        elif [[ "$(readlink -f "${SYSTEMD_DIR}/${u}")" != "${UNIT_DIR}/${u}" ]]; then
            err "${SYSTEMD_DIR}/${u} points at $(readlink "${SYSTEMD_DIR}/${u}"), not ${UNIT_DIR}/${u}."
            problem=1
        fi
    done

    if [[ "$problem" -ne 0 ]]; then
        err ""
        err "this host is not provisioned for headless deploys of ${PROJECT}."
        err "run ONCE (it will ask for your sudo password):   ${DEPLOY_DIR}/setup.sh"
        exit 1
    fi
}

# systemctl, unprivileged, via the polkit grant setup.sh installed. A denial here means the
# grant is missing — surface that as the actionable thing it is instead of a raw polkit error.
sysctl_do() {   # $@ = systemctl arguments
    # --no-ask-password: this path must fail fast rather than block on a prompt nobody will answer.
    if ! systemctl --no-ask-password "$@"; then
        err "systemctl $* was refused."
        err "the polkit grant for ${DEPLOY_USER} is missing or does not cover this unit."
        err "re-run: ${DEPLOY_DIR}/setup.sh"
        return 1
    fi
}

# Poll health_probe until it passes. Used inside an `if`, so a failing probe never trips ERR.
wait_health() {
    local i
    for ((i = 1; i <= HEALTH_TRIES; i++)); do
        health_probe && return 0
        sleep 1
    done
    return 1
}

# Write the rendered units into UNIT_DIR (which we own — no privilege). Sets UNIT_CHANGED=1
# when any unit's content actually changed, so the caller can daemon-reload only when needed.
UNIT_CHANGED=0
install_units_unprivileged() {
    local u tmp
    UNIT_CHANGED=0
    for u in "${UNITS[@]}"; do
        tmp="$(mktemp)"
        render_unit "$u" > "$tmp"
        if ! cmp -s "$tmp" "${UNIT_DIR}/${u}"; then
            log "unit changed → ${UNIT_DIR}/${u}"
            install -m 0644 "$tmp" "${UNIT_DIR}/${u}"
            UNIT_CHANGED=1
        fi
        rm -f "$tmp"
    done
}

# Where this project's descriptor belongs, from the suffix its build produced. An unrecognised suffix
# is refused rather than guessed at: guessing puts an anchor on some node's service board, which has
# no symptom until somebody reads that board and believes it.
descriptor_dir_for() {
    case "$1" in
        *.anchor.json) printf '%s' "$ANCHOR_DESCRIPTOR_DIR" ;;
        *.leaf.json)   printf '%s' "$LEAF_DESCRIPTOR_DIR" ;;
        *)             return 1 ;;
    esac
}

# Install this project's config descriptor into the discovery directory its kind belongs to.
# Unprivileged: the directory is owned by DEPLOY_USER (setup.sh created it), so this is a plain file
# write.
#
# A project with no descriptor file describes nothing — nothing is installed and nothing fails. When
# the file IS present it is validated before it lands, because a reader skips a malformed one
# silently: catching it here is the difference between "the panel has no page for this" and knowing
# why.
install_leaf_descriptor() {
    [[ -n "${LEAF_DESCRIPTOR:-}" && -f "$LEAF_DESCRIPTOR" ]] || return 0

    local dir
    if ! dir="$(descriptor_dir_for "$LEAF_DESCRIPTOR")"; then
        err "${LEAF_DESCRIPTOR} ends in neither .leaf.json nor .anchor.json, so there is no"
        err "directory it belongs in. The suffix is what says whether this component is one of"
        err "this node's leaves or an anchor serving the whole cluster."
        return 1
    fi

    local dst="${dir}/${LEAF_ID}.json"

    # Validate what we can before it lands: it must parse, and its "id" must be the id this
    # project deploys under — a mismatch would install the file under a name kgsm-api then reads
    # back as a different leaf.
    if command -v python3 >/dev/null 2>&1; then
        if ! python3 - "$LEAF_DESCRIPTOR" "$LEAF_ID" <<'PY'
import json, sys
path, want = sys.argv[1], sys.argv[2]
try:
    d = json.load(open(path))
except Exception as e:
    sys.exit(f"{path} is not valid JSON: {e}")
if d.get("id") != want:
    sys.exit(f"{path} declares id={d.get('id')!r}, but this project deploys leaf id {want!r}.")
PY
        then
            err "refusing to install the leaf descriptor — kgsm-api would skip it and the"
            err "Control Panel would show no configuration for ${PROJECT}."
            return 1
        fi
    fi

    if [[ ! -d "$dir" ]]; then
        err "descriptor directory ${dir} is missing."
        err "run ONCE (it will ask for your sudo password):   ${DEPLOY_DIR}/setup.sh"
        return 1
    fi

    if ! cmp -s "$LEAF_DESCRIPTOR" "$dst"; then
        log "config descriptor changed → ${dst}"
        install -m 0644 "$LEAF_DESCRIPTOR" "$dst"
    fi

    # The action manifest the build writes beside the descriptor, installed under the same name in
    # the actions/ directory beside it: what this node reports to the auth anchor as the actions this
    # component performs, and what the catalog of grantable actions is built from.
    local manifest="${LEAF_DESCRIPTOR%.json}.actions.json"
    if [[ -f "$manifest" ]]; then
        install -d -m 0755 "${dir}/actions"
        if ! cmp -s "$manifest" "${dir}/actions/${LEAF_ID}.json"; then
            log "action manifest changed → ${dir}/actions/${LEAF_ID}.json"
            install -m 0644 "$manifest" "${dir}/actions/${LEAF_ID}.json"
        fi
    fi

    # A component that has changed kind leaves its old files behind, and a stale descriptor in the
    # leaves directory is read as a leaf however the component now describes itself.
    local other_dir
    [[ "$dir" == "$ANCHOR_DESCRIPTOR_DIR" ]] && other_dir="$LEAF_DESCRIPTOR_DIR" || other_dir="$ANCHOR_DESCRIPTOR_DIR"
    local other
    for other in "${other_dir}/${LEAF_ID}.json" "${other_dir}/actions/${LEAF_ID}.json"; do
        if [[ -f "$other" ]]; then
            log "removing ${other} — this component is described in ${dir}"
            rm -f "$other"
        fi
    done
}
