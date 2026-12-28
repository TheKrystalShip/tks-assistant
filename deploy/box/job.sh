#!/usr/bin/env bash
# One job of the box. Its order comes on standard input, a line and then, for a trial, the blueprint to the end of the stream:
#   try <job> <seconds>   answers what `kgsm blueprint try --json` found, or its error report; all its server printed is in last_test.log
#   run <job> <seconds>   runs the command that follows, to the end of the stream, in a copy of the game's files that the job's trials
#                         do not see, and answers what it printed; its last line is "exit <code>", and "exit late" for one ended by the time
#   reach <host:port>...  answers which of them a job can reach
#   end                   empties the disk
#
# Every job starts with an empty home. Trials of one job in a row find the game's files and SteamCMD of the one before.
set -euo pipefail
shopt -s dotglob nullglob

readonly LIB=/usr/local/lib/tks-box DISK=/run/tks-box/disk LARGEST=1048576 PRINTED=200000
mounts=()

# Empties the disk but for the names given. What ran in the box may have left folders that cannot be read.
empty() {
    local entry keep
    for entry in "$DISK"/*; do
        for keep in lost+found "$@"; do [[ "${entry##*/}" == "$keep" ]] && continue 2; done
        chmod -R u+rwX -- "$entry" 2>/dev/null || true
        rm -rf -- "$entry"
    done
}

# Runs a command where it sees the system's programs, KGSM and the disk as its home, and no more.
inside() {
    /usr/bin/pasta --quiet --ipv4-only --config-net --no-map-gw -t none -u none -T none -U none -- \
        /usr/bin/bwrap --unshare-user --disable-userns --uid 1000 --gid 1000 --unshare-pid --unshare-ipc --unshare-uts --unshare-cgroup-try \
        --die-with-parent --new-session --cap-drop ALL --hostname box --clearenv \
        --setenv PATH /usr/bin --setenv HOME /work --setenv USER box --setenv TERM dumb --setenv LANG C.UTF-8 \
        --setenv LIBGL_ALWAYS_SOFTWARE 1 --setenv __EGL_VENDOR_LIBRARY_FILENAMES /usr/share/glvnd/egl_vendor.d/50_mesa.json \
        --setenv Journal__Directory /work/events --setenv Watchdog__Enabled false \
        --ro-bind /usr /usr --symlink usr/bin /bin --symlink usr/bin /sbin --symlink usr/lib /lib --symlink usr/lib /lib64 \
        --ro-bind /opt/kgsm /opt/kgsm --ro-bind "$LIB/etc" /etc --ro-bind /etc/ssl /etc/ssl --ro-bind /etc/ca-certificates /etc/ca-certificates \
        --proc /proc --dev /dev --tmpfs /tmp --tmpfs /run --bind "$DISK" /work --chdir /work "${mounts[@]}" -- "$@" </dev/null
}

# The disk is one job's: another's takes its place, and only what is named stays between orders of the same.
belongs() {
    local job="$1"
    shift
    if [[ "$(cat "$DISK/.job" 2>/dev/null)" != "$job" ]]; then empty; elif (( $# > 0 )); then empty .job "$@"; fi
    echo "$job" > "$DISK/.job"
}

# Whoever asked may go away before the job is done. The job is then ended, and with it everything it started, which the unit does.
python3 -c '
import os, select, sys
asker = select.poll()
asker.register(1, 0)
asker.poll()
os.kill(int(sys.argv[1]), 9)' "$$" 2>/dev/null &

read -r -t 10 -a order || { echo "no order came" >&2; exit 2; }
case "${order[0]:-}" in
    try)
        job="${order[1]:-}" seconds="${order[2]:-}"
        [[ "$job" =~ ^[a-zA-Z0-9_-]{1,64}$ && "$seconds" =~ ^[1-9][0-9]{0,3}$ ]] || { echo "try <job> <seconds>" >&2; exit 2; }
        belongs "$job" .steam kept by-hand
        head -c "$LARGEST" > "$DISK/draft.bp.yaml"
        # shellcheck disable=SC2016
        inside bash -c '
            mkdir -p events && kgsm blueprint try draft.bp.yaml --keep /work/kept --log /work/last_test.log --wait "$1" --json 2>.said >.answer
            ended=$?
            if [[ -s .answer ]]; then cat .answer; else cat .said; fi
            exit "$ended"' try "$seconds"
        ;;
    run)
        job="${order[1]:-}" seconds="${order[2]:-}"
        [[ "$job" =~ ^[a-zA-Z0-9_-]{1,64}$ && "$seconds" =~ ^[1-9][0-9]{0,3}$ ]] || { echo "run <job> <seconds>" >&2; exit 2; }
        belongs "$job"
        head -c "$LARGEST" > "$DISK/.command"
        # The files of the trial before, newest first, what its server wrote beside them laid over, and what commands changed over that: each
        # game's files have a layer of their own.
        kept=("$DISK"/kept/*[!n]/)
        if (( ${#kept[@]} > 0 )); then
            files="$(ls -1dt "${kept[@]}" | sed -n 1p)"
            layer="$DISK/by-hand/$(basename "$files")"
            mkdir -p "$layer/changed" "$layer/.at"
            chmod -R u+rwX "$layer/.at"
            mounts=(--overlay-src "$files")
            [[ -d "${files%/}.written" ]] && mounts+=(--overlay-src "${files%/}.written")
            mounts+=(--overlay "$layer/changed" "$layer/.at" /game)
        else
            mkdir -p "$DISK/by-hand/none"
            echo "[No server's files are here: they have to be downloaded first.]"
            mounts=(--bind "$DISK/by-hand/none" /game)
        fi
        # What it leaves running ends with it, since its processes are its own.
        # shellcheck disable=SC2016
        inside bash -c '
            cd /game && timeout --kill-after=5 "$1" bash /work/.command > /work/.printed 2>&1
            ended=$?
            [[ $ended == 124 || $ended == 137 ]] && ended=late
            printed=$(stat -c %s /work/.printed)
            if (( printed > $2 )); then head -c $(($2 / 2)) /work/.printed; printf "\n[%s bytes left out]\n" $((printed - $2)); tail -c $(($2 / 2)) /work/.printed; else cat /work/.printed; fi
            printf "\nexit %s\n" "$ended"' run "$seconds" "$PRINTED"
        ;;
    reach)
        for place in "${order[@]:1}"; do
            [[ "$place" =~ ^[a-zA-Z0-9.-]+:[0-9]{1,5}$ ]] || { echo "reach <host:port>..." >&2; exit 2; }
        done
        # shellcheck disable=SC2016
        inside bash -c 'for place in "$@"; do
            if timeout 3 bash -c "exec 3<>/dev/tcp/${place%:*}/${place##*:}" 2>/dev/null; then echo "$place open"; else echo "$place closed"; fi &
        done; wait' reach "${order[@]:1}"
        ;;
    end) empty; echo ended ;;
    *) echo "no such order" >&2; exit 2 ;;
esac
