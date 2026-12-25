#!/usr/bin/env bash
# How often a case passes: each case whose id or group holds one of the texts is run so many times, in one run of the suite.
#
#   tools/suite/rate.sh <the product's suite folder> <times> <text>...
#
# The folder holds the product's suite.sh and cases/. It takes the graphics card as alone.sh does. What was said is in the folder's
# suite-results/rate/.
set -euo pipefail

tools=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
if (($# < 3)); then
    echo "rate.sh <suite folder> <times> <text>..." >&2
    exit 2
fi
here=$(cd "$1" && pwd)
times=$2
shift 2
copies=$(mktemp -d)
trap 'rm -rf "$copies"' EXIT
python3 -I - "$here/cases" "$copies" "$times" "$@" <<'EOF'
import glob, json, shutil, sys

cases, copies, times, texts = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4:]
# What a case attaches lies beside it.
for path in glob.glob(cases + "/*"):
    if not path.endswith(".json"):
        shutil.copy(path, copies)
for path in sorted(glob.glob(cases + "/*.json")):
    with open(path) as f:
        case = json.load(f)
    name = case["id"]
    if any(text in name or text in case["group"] for text in texts):
        for n in range(1, times + 1):
            case["id"] = f"{name}--{n:02}"
            with open(f"{copies}/{case['id']}.json", "w") as f:
                json.dump(case, f)
EOF
log=$copies/log
"$tools/alone.sh" "$here/suite.sh" --cases "$copies" --out "$here/suite-results/rate" >"$log" || true
grep -E ' FAIL ' "$log" | cut -c1-300 || true
grep -oE '^[a-z0-9-]+--[0-9]+ +(pass|FAIL)' "$log" | sed -E 's/--[0-9]+ +/ /' | sort | uniq -c | awk '
    { all[$2] += $1; if ($3 == "pass") good[$2] += $1 }
    END { for (c in all) printf "%s: %d of %d\n", c, good[c], all[c] }' | sort
