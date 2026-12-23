"""Keeps a finished run to compare later ones with: a verdict for each case in results/<name>.json, which is committed, and the
transcripts packed under the account's state, which are not.

    record.py <run's --out> <name> --what "<what the harness had>" [--set key=value]... [--regrade case=words]...
    record.py --table                       every run kept, by level

--regrade counts a case's failed attempts as passed where the check was at fault, and says why beside each."""
import argparse
import collections
import datetime
import json
import os
import pathlib
import subprocess

HERE = pathlib.Path(__file__).parent
RESULTS = HERE / "results"
TRANSCRIPTS = pathlib.Path(os.environ.get("XDG_STATE_HOME", pathlib.Path.home() / ".local/state")) / "tks-shell-trial"


def table():
    runs = [json.loads(f.read_text()) for f in sorted(RESULTS.glob("*.json"))]
    print(f"{'run':34}" + "".join(f"  level {level}" for level in range(1, 6)) + "      all   commands  seconds")
    for run in runs:
        by = collections.defaultdict(list)
        for case in run["cases"]:
            by[case["level"]].append(case)
        cells = [f"{sum(c['passed'] for c in by[level])}/{len(by[level])}" for level in range(1, 6)]
        every = run["cases"]
        print(f"{run['name']:34}" + "".join(f"{cell:>9}" for cell in cells) + f"{sum(c['passed'] for c in every)}/{len(every)}".rjust(9)
              + f"{sum(c['commands'] for c in every) / len(every):>11.1f}{sum(c['seconds'] for c in every) / len(every):>9.0f}")


def keep(options):
    regrade = dict(r.split("=", 1) for r in options.regrade)
    cases = []
    for file in sorted(pathlib.Path(options.out).glob("*-[0-9]*.json")):
        case = json.loads(file.read_text())["result"]
        if not case["passed"] and case["case"] in regrade:
            case |= {"passed": True, "regraded": regrade[case["case"]]}
        cases.append(case)
    commit = subprocess.run(["git", "-C", str(HERE), "rev-parse", "--short", "HEAD"], capture_output=True, text=True).stdout.strip()
    RESULTS.mkdir(exist_ok=True)
    (RESULTS / f"{options.name}.json").write_text(json.dumps({
        "name": options.name, "kept": datetime.date.today().isoformat(), "what": options.what, "commit": commit,
        "settings": dict(v.split("=", 1) for v in options.set),
        "cases": sorted(cases, key=lambda c: (c["level"], c["case"], c["attempt"]))}, indent=1) + "\n")
    TRANSCRIPTS.mkdir(parents=True, exist_ok=True)
    archive = TRANSCRIPTS / f"{options.name}.tar.zst"
    subprocess.run(["tar", "--zstd", "-cf", str(archive), "-C", str(options.out), "."], check=True)
    print(f"{options.name}: {sum(c['passed'] for c in cases)} of {len(cases)}, transcripts in {archive}")


parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument("out", nargs="?")
parser.add_argument("name", nargs="?")
parser.add_argument("--what", default="")
parser.add_argument("--set", action="append", default=[])
parser.add_argument("--regrade", action="append", default=[])
parser.add_argument("--table", action="store_true")
given = parser.parse_args()
if given.table:
    table()
elif given.out and given.name and given.what:
    keep(given)
else:
    parser.error("a run, a name and --what, or --table")
