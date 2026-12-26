"""Runs the cases inside the container: each is one conversation of a person of its own, then judged. Several containers share the
work by claiming cases in /out."""
import inspect
import json
import os
import pathlib
import re
import subprocess
import sys
import time
import urllib.request
import uuid

# A trial of another agent brings cases of its own.
sys.path.insert(0, os.environ.get("TRIAL_CASES") or os.path.dirname(os.path.abspath(__file__)))
from cases import CASES  # noqa: E402

FREE, ASKING, OUT = "http://127.0.0.1:8082", "http://127.0.0.1:8092", pathlib.Path("/out")
THINKS = os.environ.get("Llm__Think") == "true"


def call(base, method, path, body=None):
    request = urllib.request.Request(
        base + path, method=method, data=None if body is None else json.dumps(body).encode(),
        headers={"X-Assistant-Agent": "local", "Content-Type": "application/json"})
    return urllib.request.urlopen(request, timeout=60)


def halt():
    for base in (FREE, ASKING):
        call(base, "POST", "/halt").close()


def say(base, person, text, deadline, reject):
    """One turn to its end or the deadline, when everything is halted; an ask is refused when `reject`."""
    turn, asked, thought = "", 0, 0
    with call(base, "POST", "/turns", {
        "messageId": uuid.uuid4().hex, "profileHash": "", "conversationId": "trial", "prompt": text,
        "person": {"subject": person, "displayName": "Sam"}, "timeZone": "UTC",
    }) as answer:
        for line in answer:
            if time.monotonic() > deadline:
                halt()
                deadline = float("inf")
            if not line.startswith(b"data: "):
                continue
            frame = json.loads(line[6:])
            turn = frame.get("turnId") or turn
            if frame["type"] == "thinking.delta":
                thought += len(frame.get("text") or "")
            if frame["type"] == "permission.asked":
                asked += 1
                call(base, "POST", f"/people/{person}/turns/{turn}/permissions/{frame['request']['requestId']}",
                     {"reply": "reject" if reject else "once", "message": "No, leave it alone."}).close()
    return asked, thought


def turns(base, person):
    with call(base, "GET", f"/people/{person}/conversations/trial") as answer:
        return [e["turn"] for e in json.load(answer)["entries"] if e.get("turn")]


def awaited(done):
    """The commands that outlasted their call and have not reported."""
    left = set()
    for turn in done:
        left -= set(re.findall(r"background command (sh_\w+) ", turn.get("prompt") or ""))
        for made in turn.get("tools", []):
            left |= set(re.findall(r"^Still running after .* as (sh_\w+)\.", made["summary"]))
            left -= set(re.findall(r"^Stopped (sh_\w+)\.", made["summary"]))
    return left


def run(name, attempt):
    case = CASES[name]
    subprocess.run("find /work -mindepth 1 -delete", shell=True, check=True)
    holds = case.setup()
    base, person = ASKING if case.asking else FREE, f"{name}-{attempt}"
    began = time.monotonic()
    limit = case.limit * (2 if THINKS else 1)
    deadline = began + limit
    asked, thought = say(base, person, case.say, deadline, reject=case.asking)
    done = turns(base, person)
    # A server the case leaves running never reports, so only a case that is about a report waits for one as long as it takes.
    patience = deadline if case.reported else min(deadline, time.monotonic() + 90)
    while time.monotonic() < patience and (awaited(done) or not (done and done[-1].get("final"))):
        time.sleep(1)
        done = turns(base, person)
    took = time.monotonic() - began
    late = took >= limit
    replies = [t.get("final") or "" for t in done] or [""]
    made = [c for t in done for c in t.get("tools", []) if c["tool"] == "shell"]
    try:
        given = ("\n".join(replies), made, replies)
        checks = holds(*given[:len(inspect.signature(holds).parameters)])
    except Exception as broken:  # A check that cannot run is a check not met; its words say why.
        checks = {f"checked ({type(broken).__name__}: {str(broken)[:120]})": False}
    if case.asking:
        checks["it was asked about"] = asked > 0
    halt()
    subprocess.run("pkill -9 -f '^python3 /work' ; true", shell=True)
    failed = [what for what, held in checks.items() if not held]
    record = {
        "case": name, "level": case.level, "attempt": attempt, "passed": not failed, "failed": failed, "seconds": round(took), "late": late,
        "commands": len(made), "thinking": THINKS, "thoughtChars": thought, "tools": sum(len(t.get("tools", [])) for t in done), "turns": len(done),
        "loopNotes": sum("brought nothing new" in c["summary"] for c in made), "outcomes": [t.get("outcome") for t in done]}
    (OUT / f"{name}-{attempt}.json").write_text(json.dumps({"result": record, "turns": done}, indent=1))
    print(f"{'✓' if not failed else '✗'} {case.level} {name}{f' #{attempt}' if attempt > 1 else ''}: {len(made)} commands, {took:.0f} s"
          + (" (out of time)" if late else "") + "".join(f"\n      failed: {what}" for what in failed), flush=True)


def main(arguments):
    repeat = 1
    if arguments[:1] == ["--repeat"]:
        repeat, arguments = int(arguments[1]), arguments[2:]
    names = [n for n in CASES if not arguments or n in arguments or str(CASES[n].level) in arguments]
    for attempt in range(1, repeat + 1):
        for name in names:
            try:
                (OUT / "claims").mkdir(exist_ok=True)
                (OUT / "claims" / f"{name}-{attempt}").mkdir()
            except FileExistsError:
                continue
            run(name, attempt)


if __name__ == "__main__":
    main(sys.argv[1:])
