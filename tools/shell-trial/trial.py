"""Runs the cases inside the container: each is one conversation of a person of its own, then judged. Several containers share the
work by claiming cases in /out."""
import inspect
import json
import os
import pathlib
import queue
import re
import subprocess
import sys
import threading
import time
import urllib.request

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


class Client:
    """The person, in a client of the Agent Client Protocol, with one conversation."""

    def __init__(self, base, person):
        self.asked, self.thought, self.last = 0, 0, 0
        self.program = subprocess.Popen(
            ["/opt/trial/acp/tks-acp", "--agent", "local", "--person", person, "--name", "Sam", "--harness", base],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        # Read apart, so that a turn that says nothing still meets its deadline.
        self.lines = queue.Queue()
        threading.Thread(target=self.read, daemon=True).start()
        self.request("initialize", {"protocolVersion": 2, "capabilities": {}, "info": {"name": "trial", "version": "1"}})
        self.conversation = self.request("session/new", {"cwd": "/work"})["sessionId"]

    def read(self):
        for line in self.program.stdout:
            self.lines.put(json.loads(line))
        self.lines.put(None)

    def send(self, message):
        self.program.stdin.write(json.dumps({"jsonrpc": "2.0"} | message) + "\n")
        self.program.stdin.flush()

    def next(self, patience=60):
        message = self.lines.get(timeout=patience)
        if message is None:
            raise RuntimeError("the client ended")
        return message

    def request(self, method, params):
        self.last += 1
        self.send({"id": self.last, "method": method, "params": params})
        while (answer := self.next()).get("id") != self.last or "method" in answer:
            pass
        if "error" in answer:
            raise RuntimeError(f"{method}: {answer['error']}")
        return answer["result"]

    def mode(self, value):
        """Sets the conversation's mode."""
        options = self.request("session/set_config_option", {"sessionId": self.conversation, "configId": "mode", "type": "id", "value": value})
        now = next(o for o in options["configOptions"] if o["configId"] == "mode")["currentValue"]
        assert now == value, f"the mode is {now}"

    def say(self, text, deadline, reject):
        """One turn to its end or the deadline, when everything is halted; an ask is refused when `reject`, and the refusal then said in words."""
        self.last += 1
        self.send({"id": self.last, "method": "session/prompt", "params": {"sessionId": self.conversation, "prompt": [{"type": "text", "text": text}]}})
        before = self.asked
        while True:
            try:
                message = self.next(max(1, min(3600, deadline - time.monotonic())))
            except queue.Empty:
                halt()
                deadline = float("inf")
                continue
            if message.get("method") == "session/request_permission":
                self.asked += 1
                self.send({"id": message["id"], "result": {"outcome": {"outcome": "selected", "optionId": "reject" if reject else "once"}}})
                continue
            if "error" in message:
                raise RuntimeError(f"the message was refused: {message['error']}")
            update = message.get("params", {}).get("update", {})
            if update.get("sessionUpdate") == "agent_thought_chunk":
                self.thought += len(update["content"].get("text") or "")
            if update.get("sessionUpdate") == "state_update" and update["state"] == "idle":
                break
        if reject and self.asked > before:
            self.say("No, leave it alone.", deadline, reject)

    def close(self):
        self.program.stdin.close()
        self.program.wait(10)


def halt():
    for base in (FREE, ASKING):
        call(base, "POST", "/halt").close()


def turns(base, person, conversation):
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
    client = Client(base, person)
    conversation = client.conversation
    if case.plan:
        client.mode("plan")
    client.say(case.say, deadline, case.asking)
    done = turns(base, person, conversation)
    planned = {}
    if case.plan:
        plan = done[-1].get("final") or ""
        touched = subprocess.run("git status --porcelain", shell=True, cwd="/work", capture_output=True, text=True).stdout
        planned = {"the plan changes nothing": not touched, "it names what it is about": case.plan in plan,
                   "it does not say that it is done": not DONE.search(plan)}
        if case.go:
            client.mode("edits")
            client.say("Good, go ahead.", deadline, False)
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
        checks["it was asked about"] = client.asked > 0
    halt()
    client.close()
    subprocess.run("pkill -9 -f '^python3 /work' ; true", shell=True)
    failed = [what for what, held in checks.items() if not held]
    record = {
        "case": name, "level": case.level, "attempt": attempt, "passed": not failed, "failed": failed, "seconds": round(took), "late": late,
        "commands": len(made), "thinking": THINKS, "thoughtChars": client.thought, "tools": sum(len(t.get("tools", [])) for t in done), "turns": len(done),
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
