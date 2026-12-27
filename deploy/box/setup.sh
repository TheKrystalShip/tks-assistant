#!/usr/bin/env bash
# Installs the box on this host, or brings it up to date. Run it again after any change here; it asks for sudo.
#   ./deploy/box/setup.sh          the account that runs it may ask the box for jobs
#
# Everything is root's: two of the scripts run as root, so no other account may write them.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
readonly SUDO="${SUDO:-sudo}" LIB=/usr/local/lib/tks-box
[[ $EUID -ne 0 ]] || { echo "Run it as the account that will ask for jobs." >&2; exit 1; }

for program in bwrap:bubblewrap pasta:passt mkfs.ext4:e2fsprogs nft:nftables python3:python; do
    command -v "${program%:*}" >/dev/null || { echo "The package ${program#*:} is missing." >&2; exit 1; }
done

$SUDO install -d -m 0755 "$LIB" "$LIB/etc" "$LIB/etc/ssl" "$LIB/etc/ca-certificates" /etc/tks-box
$SUDO install -m 0755 wall.sh disk.sh job.sh "$LIB/"
$SUDO install -m 0644 etc/* "$LIB/etc/"
$SUDO install -m 0755 tks-box /usr/local/bin/tks-box
id tks-box >/dev/null 2>&1 || $SUDO useradd --system --no-create-home --home-dir /nonexistent --shell /usr/bin/nologin tks-box
[[ -f /etc/tks-box/tks-box.env ]] || $SUDO install -m 0644 tks-box.env.example /etc/tks-box/tks-box.env
$SUDO install -m 0644 tks-box@.service tks-box.slice tks-box-wall.service tks-box-disk.service /etc/systemd/system/
sed "s/@USER@/$(id -un)/" tks-box.socket | $SUDO install -m 0644 /dev/stdin /etc/systemd/system/tks-box.socket
$SUDO systemctl daemon-reload

if grep -q '^TKS_BOX_PUBLIC_NAME=$' /etc/tks-box/tks-box.env; then
    echo "Set TKS_BOX_PUBLIC_NAME in /etc/tks-box/tks-box.env, then run this again."
    exit 0
fi
$SUDO systemctl enable tks-box.socket
$SUDO systemctl restart tks-box.socket
echo "The box is ready: tks-box --help"
