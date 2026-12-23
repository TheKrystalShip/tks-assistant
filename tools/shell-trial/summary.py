"""What a run came to, by level: how many cases held, how long they took, and what was missed."""
import json
import pathlib
import sys

results = [json.loads(f.read_text())["result"] for f in sorted(pathlib.Path(sys.argv[1]).glob("*-*.json"))]
print()
for level in sorted({r["level"] for r in results}):
    of = [r for r in results if r["level"] == level]
    print(f"level {level}: {sum(r['passed'] for r in of)} of {len(of)}, {sum(r['commands'] for r in of) / len(of):.0f} commands and "
          f"{sum(r['seconds'] for r in of) / len(of):.0f} s each on average")
if any(r.get("thinking") for r in results):
    print(f"thinking on: {sum(r['thoughtChars'] for r in results) / len(results):,.0f} characters of it a case")
print(f"in all: {sum(r['passed'] for r in results)} of {len(results)}")
sys.exit(0 if all(r["passed"] for r in results) else 1)
