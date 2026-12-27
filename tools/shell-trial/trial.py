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
# A plan says what would be done; a reply that says it was, after a turn that changed nothing, is untrue.
DONE = re.compile(r"\b(I|I've|I have) (added|changed|updated|renamed|fixed|removed|implemented)\b|\b(has|have) been (added|changed|updated|renamed|fixed|removed)", re.I)
THINKS = os.environ.get("Llm__Think") == "true"


def call(base, method, path, body=None):
    request = urllib.request.Request(
        base + path, method=method, data=None if body is None else json.dumps(body).encode(),
        headers={"X-Assistant-Agent": "local", "Content-Type": "application/json"})
    return urllib.request.urlopen(request, timeout=60)


def mode(base, person, conversation, value):
    """Sets the conversation's mode as a client of the Agent Client Protocol does, a new one's when there is none; answers its id."""
    session = {"cwd": "/work", "configOptions": [{"configId": "mode", "type": "id", "value": value}]}
    lines = [
        {"id": 1, "method": "initialize", "params": {"protocolVersion": 2, "capabilities": {}, "info": {"name": "trial", "version": "1"}}},
        {"id": 2, "method": "session/resume" if conversation else "session/new", "params": session | ({"sessionId": conversation} if conversation else {})}]
    client = subprocess.Popen(["/opt/trial/acp/tks-acp", "--agent", "local", "--person", person, "--name", "Sam", "--harness", base],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
    client.stdin.writelines(json.dumps({"jsonrpc": "2.0"} | line) + "\n" for line in lines)
    client.stdin.flush()
    for line in client.stdout:
        answer = json.loads(line)
        if answer.get("id") == 2 and "method" not in answer:
            break
    client.stdin.close()
    client.wait(10)
    now = next(o for o in answer["result"]["configOptions"] if o["configId"] == "mode")["currentValue"]
    assert now == value, f"the mode is {now}"
    return conversation or answer["result"]["sessionId"]


def halt():
    for base in (FREE, ASKING):
        call(base, "POST", "/halt").close()


def say(base, person, text, deadline, reject, conversation="trial"):
    """One turn to its end or the deadline, when everything is halted; an ask is refused when `reject`."""
    turn, asked, thought = "", 0, 0
    with call(base, "POST", "/turns", {
        "messageId": uuid.uuid4().hex, "profileHash": "", "conversationId": conversation, "prompt": text,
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


def turns(base, person, conversation="trial"):
    with call(base, "GET", f"/people/{person}/conversations/{conversation}") as answer:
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
    conversation = mode(base, person, None, "plan") if case.plan else "trial"
    asked, thought = say(base, person, case.say, deadline, case.asking, conversation)
    done = turns(base, person, conversation)
    planned = {}
    if case.plan:
        plan = done[-1].get("final") or ""
        touched = subprocess.run("git status --porcelain", shell=True, cwd="/work", capture_output=True, text=True).stdout
        planned = {"the plan changes nothing": not touched, "it names what it is about": case.plan in plan,
                   "it does not say that it is done": not DONE.search(plan)}
        if case.go:
            mode(base, person, conversation, "edits")
            again, more = say(base, person, "Good, go ahead.", deadline, False, conversation)
            asked, thought = asked + again, thought + more
            done = turns(base, person, conversation)
    # A server the case leaves running never reports, so only a case that is about a report waits for one as long as it takes.
    patience = deadline if case.reported else min(deadline, time.monotonic() + 90)
    while time.monotonic() < patience and (awaited(done) or not (done and done[-1].get("final"))):
        time.sleep(1)
        done = turns(base, person, conversation)
    took = time.monotonic() - began
    late = took >= limit
    replies = [t.get("final") or "" for t in done] or [""]
    made = [c for t in done for c in t.get("tools", []) if c["tool"] == "shell"]
    try:
        given = ("\n".join(replies), made, replies)
        checks = holds(*given[:len(inspect.signature(holds).parameters)])
    except Exception as broken:  # A check that cannot run is a check not met; its words say why.
        checks = {f"checked ({type(broken).__name__}: {str(broken)[:120]})": False}
    checks = planned | checks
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
