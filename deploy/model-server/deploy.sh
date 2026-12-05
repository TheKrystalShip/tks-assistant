#!/usr/bin/env bash
#
# deploy.sh — deploy the organization's model server. Fully headless: no sudo, no prompts, ever.
#
#   ./deploy/model-server/deploy.sh
#
# Assumes deploy/model-server/setup.sh has already provisioned this host (models directory owned by you, the unit
# symlinked out of a directory you own, polkit grant in place). If it has not, this script says so and
# stops before touching anything — it never half-deploys and never blocks on a password.
#
# What it does:
#   1. fetches any model the env file names that is not on disk (as you — the running server is
#      untouched while it downloads),
#   2. refreshes the systemd unit if it changed (writing a file you own + daemon-reload),
#   3. restarts the server when its unit or its env file changed since the last deploy, and starts it
#      when it is not running — otherwise leaves it alone, because a restart empties every slot and
#      each assistant's next turn re-reads its whole prompt,
#   4. verifies with a REAL health probe — the server answers /health only once the model is loaded.
#
# Knobs: HEALTH_TRIES.
#
set -euo pipefail

source "$(dirname "${BASH_SOURCE[0]}")/deploy-common.sh"

trap 'err "deploy failed (line ${LINENO})."; exit 1' ERR

# ── Preflight ─────────────────────────────────────────────────────────────────
refuse_root
require_setup

[[ -r "$ENV_FILE" ]] || { err "${ENV_FILE} is not readable by $(id -un) — re-run ${DEPLOY_DIR}/setup.sh"; exit 1; }

# A server reachable from the network answers whoever reaches it unless it asks for a key.
if listens_beyond_loopback && [[ "$(key_count)" -eq 0 ]]; then
    err "LLAMA_ARG_HOST=$(env_value LLAMA_ARG_HOST '') listens beyond this machine, and ${KEY_FILE}"
    err "holds no key. Add one per assistant (the env file says how), or listen on 127.0.0.1."
    exit 1
fi

# ── 1. The models ─────────────────────────────────────────────────────────────
"${DEPLOY_DIR}/fetch-models.sh" --dir "$MODELS_DIR"
if ! models_present; then
    err "${ENV_FILE} names a model that is not on disk and fetch-models.sh does not know:"
    configured_models | while IFS= read -r m; do [[ -s "$m" ]] || err "    $m"; done
    exit 1
fi

# ── 2. Refresh the unit if it changed (we own the file; systemd reads it via the symlink) ──
# Each server restarts only for what it reads: a restart of the chat model empties every slot.
unit_sum() { sha256sum "${UNIT_DIR}/$1" 2>/dev/null | cut -d' ' -f1; }
EMBEDDING="tks-embedding-server.service"
chat_before="$(unit_sum "$SERVICE")"
embedding_before="$(unit_sum "$EMBEDDING")"
install_units_unprivileged
CHAT_UNIT_CHANGED=0
[[ "$(unit_sum "$SERVICE")" == "$chat_before" ]] || CHAT_UNIT_CHANGED=1
EMBEDDING_UNIT_CHANGED=0
[[ "$(unit_sum "$EMBEDDING")" == "$embedding_before" ]] || EMBEDDING_UNIT_CHANGED=1
if [[ "$UNIT_CHANGED" -eq 1 ]]; then
    log "reloading systemd"
    sysctl_do daemon-reload
fi

# ── 3. Restart on a change, start when down ───────────────────────────────────
# The env file and the key file are the host's and are edited outside this script, so what was last
# deployed is recorded beside the unit and compared. llama-server reads both only when it starts.
ENV_STAMP="${UNIT_DIR}/.${PROJECT}.env.sha256"
env_sum="$(cat "$ENV_FILE" "$KEY_FILE" 2>/dev/null | sha256sum | cut -d' ' -f1)"
ENV_CHANGED=0
[[ "$(cat "$ENV_STAMP" 2>/dev/null)" == "$env_sum" ]] || ENV_CHANGED=1

if [[ "$CHAT_UNIT_CHANGED" -eq 1 || "$ENV_CHANGED" -eq 1 ]]; then
    log "restarting ${SERVICE} — its $( [[ "$CHAT_UNIT_CHANGED" -eq 1 ]] && echo unit || echo configuration ) changed"
    sysctl_do restart "$SERVICE"
elif ! systemctl is-active --quiet "$SERVICE"; then
    log "starting ${SERVICE}"
    sysctl_do start "$SERVICE"
else
    log "${SERVICE} is running and nothing it reads changed — left alone"
fi
printf '%s\n' "$env_sum" > "$ENV_STAMP"

# The embedding router reads its unit and the key file; it holds no model until the harness asks for one.
KEY_STAMP="${UNIT_DIR}/.tks-embedding-server.keys.sha256"
key_sum="$(sha256sum "$KEY_FILE" 2>/dev/null | cut -d' ' -f1)"
if [[ "$EMBEDDING_UNIT_CHANGED" -eq 1 || "$(cat "$KEY_STAMP" 2>/dev/null)" != "$key_sum" ]]; then
    log "restarting ${EMBEDDING} — what it reads changed"
    sysctl_do restart "$EMBEDDING"
elif ! systemctl is-active --quiet "$EMBEDDING"; then
    log "starting ${EMBEDDING}"
    sysctl_do start "$EMBEDDING"
else
    log "${EMBEDDING} is running and nothing it reads changed — left alone"
fi
printf '%s\n' "$key_sum" > "$KEY_STAMP"

# ── 4. Verify (the real pass/fail) ────────────────────────────────────────────
log "waiting for ${SERVICE} to serve ..."
if wait_health; then
    log "${PROJECT} is up and serving ✓"
    if ! curl -sf -o /dev/null --max-time 5 "http://127.0.0.1:8084/health"; then
        err "${EMBEDDING} does not answer /health."
        journalctl -u "$EMBEDDING" -n 30 --no-pager || true
        exit 1
    fi
    log "${EMBEDDING} is up and serving ✓"
    systemctl --no-pager --lines=0 status "$SERVICE" 2>/dev/null | head -n 4 || true
else
    err "the server did not answer /health within ${HEALTH_TRIES}s."
    err "recent logs:"
    journalctl -u "$SERVICE" -n 30 --no-pager || true
    exit 1
fi
