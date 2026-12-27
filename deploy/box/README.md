# The box

Where a program nobody has vetted runs. What it holds and why: `../../../kgsm-docs/systems/assistant/box.md`.

```bash
sudo pacman -S --needed bubblewrap passt        # with nftables, e2fsprogs and python, which a host has
./deploy/box/setup.sh                           # once, and again after any change here
tks-box try my-game.bp.yaml --wait 300          # the verdict as JSON; ends with 0 when it passed
tools/box-check/check.sh                        # proves it on this host
```

| File | What it is |
|---|---|
| `tks-box.socket`, `tks-box@.service` | where a job is asked for, and the unit it runs in |
| `job.sh` | reads the order and runs it in bubblewrap, as `tks-box` |
| `tks-box-wall.service`, `wall.sh` | the firewall's table, built before each job, as root |
| `tks-box-disk.service`, `disk.sh` | the disk, mounted while a job needs it, as root |
| `tks-box.slice` | the limits. A host with others has a drop-in: `systemctl edit tks-box.slice` |
| `etc/` | the `/etc` a job sees |
| `tks-box` | the command that asks for a job |

Settings are in `/etc/tks-box/tks-box.env`: the name that leads to the host's public address, and the size of the disk.

**Everything it installs is root's,** in `/usr/local/lib/tks-box`: two of the scripts run as root, so there is no `deploy.sh` that
writes them without sudo.

**What fails without a word:** `NoNewPrivileges=`, or any setting of a unit that implies it (`RestrictAddressFamilies=`,
`ProtectKernelTunables=`, a system call filter), keeps bubblewrap from starting. A mount made by the job's own unit is not seen by
the job.
