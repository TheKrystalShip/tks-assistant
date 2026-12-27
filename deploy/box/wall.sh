#!/usr/bin/env bash
# Builds the wall: what the account tks-box sends reaches the public internet and nothing of this house. Run as root before each job.
#   wall.sh <a name that leads to this host's public address>
#
# It holds by account, so it holds for every process of a job, whatever that does. A job has a network of its own and pasta
# carries what leaves it, so only what leaves is judged here: a game may use its own 127.0.0.1.
set -euo pipefail

readonly NAME="${1:?a name that leads to the host\'s public address}" KEPT=/run/tks-box-wall
address="$(getent ahostsv4 "$NAME" | awk 'NR == 1 { print $1 }')" || true
if [[ ! "$address" =~ ^[0-9]+(\.[0-9]+){3}$ ]]; then
    # The name cannot be asked for now. The address known last still stands, and without one no job runs.
    address="$(cat "$KEPT" 2>/dev/null)" || { echo "The host's public address cannot be learned from $NAME." >&2; exit 1; }
fi

# In one transaction, so there is no moment without it.
nft -f - <<RULES
table inet tks_box
delete table inet tks_box
table inet tks_box {
    chain out {
        type filter hook output priority -10; policy accept;
        meta skuid "tks-box" ip daddr { 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.0.0.0/24, 192.168.0.0/16, 198.18.0.0/15, 224.0.0.0/3 } counter drop
        meta skuid "tks-box" ip daddr $address counter drop
        meta skuid "tks-box" meta nfproto ipv6 counter drop
    }
}
RULES
echo "$address" > "$KEPT"
