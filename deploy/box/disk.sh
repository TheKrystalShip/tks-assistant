#!/usr/bin/env bash
# The box's disk: a file with a file system in it, so that what a job writes has an end and is no part of the host's own. Run as root.
#   disk.sh mount <size> | unmount
set -euo pipefail

readonly IMAGE=/var/lib/tks-box/disk.img AT=/run/tks-box/disk

make() {
    install -d -m 0700 "${IMAGE%/*}"
    rm -f "$IMAGE"
    truncate -s "$1" "$IMAGE"
    mkfs.ext4 -q -m 0 -E lazy_itable_init=1,lazy_journal_init=1 "$IMAGE"
}

case "${1:-}" in
    mount)
        install -d -m 0755 "$AT"
        mountpoint -q "$AT" && exit 0
        # A disk that was cut off is repaired by its own journal. One that cannot be is made anew: it holds nothing but downloads.
        if [[ ! -s "$IMAGE" ]] || { e2fsck -p "$IMAGE" >/dev/null; (( $? > 1 )); }; then make "${2:?a size}"; fi
        # discard gives what a job deletes back to the host's disk.
        mount -o loop,nosuid,nodev,noatime,discard "$IMAGE" "$AT"
        chown tks-box:tks-box "$AT"
        chmod 0700 "$AT"
        ;;
    unmount)
        if mountpoint -q "$AT"; then umount "$AT" || umount --lazy "$AT"; fi
        ;;
    *) echo "disk.sh mount <size> | unmount" >&2; exit 2 ;;
esac
