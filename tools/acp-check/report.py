"""Folds the reports of a kit's parts into one: a rule that failed in a part failed, and one judged in any part is judged.

Prints the rules that failed, with why, and the count of each tier. Exits 1 when a rule that decides the kit's verdict fails:
a mandatory one, or one of something the adapter offers.
"""
import collections
import json
import sys

WORST_FIRST = ["FAIL", "PASS", "SKIPPED", "NOT_TESTED"]
rules = {}
for path in sys.argv[1:]:
    with open(path, encoding="utf-8") as report:
        for rule in json.load(report)["requirements"]:
            known = rules.get(rule["id"])
            if known is None or WORST_FIRST.index(rule["status"]) < WORST_FIRST.index(known["status"]):
                rules[rule["id"]] = rule

counts = collections.defaultdict(collections.Counter)
for rule in rules.values():
    counts[rule["tier"]][rule["status"]] += 1
    if rule["status"] == "FAIL":
        print(f"FAILED {rule['id']} ({rule['tier']}): {rule['text'][:300]}")
        for test in (t for t in rule["tests"] if t["status"] == "FAIL"):
            print(f"    {test['nodeid'].split('::')[-1]}: {(test['message'] or '')[:900]}")
for tier, by_status in sorted(counts.items()):
    print(f"{tier}: " + ", ".join(f"{by_status[s]} {s.lower()}" for s in WORST_FIRST if by_status[s]))

decides = [r for r in rules.values() if r["status"] == "FAIL" and r["tier"] in ("MANDATORY", "CAPABILITY")]
sys.exit(1 if decides or not rules else 0)
