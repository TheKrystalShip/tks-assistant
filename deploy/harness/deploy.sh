#!/usr/bin/env bash
#
# deploy.sh — build and deploy the assistant harness. Fully headless: no sudo, no prompts, ever.
#
#   ./deploy/harness/deploy.sh
#
# Assumes deploy/harness/setup.sh has already provisioned this host (prefix owned by you, the unit
# symlinked out of a directory you own, polkit grant in place). If it has not, this script says so and
# stops before building. Publishes the Native-AOT binary as YOU — one self-contained native binary, so
# the host needs no .NET runtime.
#
#   * the binary, its settings file and the base prompts go to /opt/tks-assistant,
#   * the systemd unit is refreshed only if it changed (a write to a file you own + daemon-reload),
#   * the service is stopped for the swap and started again on the new build,
#   * the deploy is verified by an actual 200 from GET /health.
#
# Neither the plugin key file nor the env file is touched: they hold secrets and live in
# /etc/tks-assistant. The conversation store lives in the unit's state directory, which a deploy never
# writes.
#
# Knobs: RID, HEALTH_TRIES.
#
set -euo pipefail

source "$(dirname "${BASH_SOURCE[0]}")/deploy-common.sh"

PROJECT_CSPROJ="$REPO_DIR/src/Harness/TheKrystalShip.Harness.csproj"
RID="${RID:-linux-x64}"

STOPPED=0
on_err() {
    err "deploy failed (line $1)."
    if [[ "$STOPPED" -eq 1 ]]; then
        err "the service was stopped for the swap and may be down — bringing it back up ..."
        if systemctl start "$SERVICE"; then
            err "restarted ${SERVICE} (running the PREVIOUS build)."
        else
            err "could NOT restart ${SERVICE}. Check: systemctl status ${SERVICE}"
        fi
    fi
    exit 1
}
trap 'on_err "$LINENO"' ERR

# ── Preflight ─────────────────────────────────────────────────────────────────
refuse_root
require_setup
[[ -f "$PROJECT_CSPROJ" ]] || { err "project not found: $PROJECT_CSPROJ"; exit 1; }
[[ -r "$ENV_FILE" ]] || { err "${ENV_FILE} is not readable by $(id -un) — re-run ${DEPLOY_DIR}/setup.sh"; exit 1; }
command -v clang > /dev/null 2>&1 || warn "'clang' not found — Native-AOT publish needs a C toolchain (clang + zlib). Install it if publish fails."

# ── 1. Build (Native-AOT, as the invoking user) ───────────────────────────────
log "publishing Native-AOT (${RID}) → ${PUBLISH_DIR} (ILC compile — this takes a minute)"
rm -rf "$PUBLISH_DIR"
dotnet publish "$PROJECT_CSPROJ" -c Release -r "$RID" -o "$PUBLISH_DIR"

# ── 2. Refresh the unit if it changed (we own the file; systemd reads it via the symlink) ──
install_units_unprivileged

# ── 3. The swap ───────────────────────────────────────────────────────────────
log "stopping ${SERVICE}"
sysctl_do stop "$SERVICE" || true
STOPPED=1

# --delete prunes what a previous build emitted and this one does not. The prefix holds nothing but
# the publish tree: the keys, the env file and the conversation store all live elsewhere. The base
# prompts are part of the tree, so a prompt tuned in place on the host is replaced by the repo's.
log "syncing publish tree → ${PREFIX}"
rsync -a --delete --exclude='*.pdb' --exclude='*.dbg' --exclude='*.xml' "$PUBLISH_DIR/" "$PREFIX/"

if [[ "$UNIT_CHANGED" -eq 1 ]]; then
    log "reloading systemd"
    sysctl_do daemon-reload
fi

log "starting ${SERVICE}"
sysctl_do start "$SERVICE"
STOPPED=0

# ── 4. Verify (an actual 200 from /health) ────────────────────────────────────
log "waiting for ${SERVICE} to report healthy on 127.0.0.1:$(listen_port) ..."
if wait_health; then
    log "${PROJECT} is up and healthy ✓"
    systemctl --no-pager --lines=0 status "$SERVICE" 2>/dev/null | head -n 4 || true
else
    err "service started but GET /health on 127.0.0.1:$(listen_port) did not return 200 within ${HEALTH_TRIES}s. Recent logs:"
    journalctl -u "$SERVICE" -n 30 --no-pager || true
    exit 1
fi
