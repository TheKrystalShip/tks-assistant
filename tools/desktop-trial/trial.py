r"""Whether the model can drive a Windows desktop through DeskDive, measured before the desktop agent is written.

Runs on a Windows computer, in the signed-in session (a scheduled task with no trigger runs it there),
with the assistant's model server running and DeskDive at E:\tks-assistant\deskdive. Standard library only:
  python -I trial.py [notepad|explorer|settings ...]

The rig keeps DeskDive's bookkeeping (each action's envelope comes from the newest observation) and gives the model flat
tools. It shows the focused window cropped from the monitor it stands on, or the whole monitor, and takes points on a
0-1000 scale across and down that screenshot, which is how Gemma places them whatever a tool's description says. Only
the newest screenshot stays in front of the model. It refuses keyboard input while a terminal has focus, refuses an
action repeated without effect and ends a task on its third, and ends a task that waits at DeskDive's Confirm card
(nobody is there to click it). Writes runs/<task>/ with each step's screenshot and a log.
"""
import base64, json, os, subprocess, sys, time, urllib.request, uuid

DD = r'E:\tks-assistant\deskdive\deskdive.exe'
MODEL = 'http://127.0.0.1:8081/v1/chat/completions'
KEY = open(r'E:\tks-assistant\model-server.key').read().strip()
OUT = r'E:\tks-assistant\trial\runs'
W, H = 1280, 720
MONITOR = '\\\\.\\DISPLAY1'
TERMINAL = 'CASCADIA_HOSTING_WINDOW_CLASS'
MAX_STEPS = 20

TASKS = {
    'notepad': 'Open Notepad, type the sentence "The assistant was here." into it, then close Notepad without saving.',
    'explorer': 'Open File Explorer, go to the Downloads folder, and tell me the name of the most recently modified file there.',
    'settings': 'Open Windows Settings and find out which display scale (the percentage) the primary display uses. Tell me the value.',
}

def tool(name, description, properties=None, required=None):
    return {"type": "function", "function": {"name": name, "description": description, "parameters": {
        "type": "object", "properties": properties or {}, "required": required or []}}}

XY = {"x": {"type": "integer", "description": "across the newest screenshot, 0 at its left edge to 1000 at its right"},
      "y": {"type": "integer", "description": "down the newest screenshot, 0 at its top edge to 1000 at its bottom"}}
TOOLS = [
    tool("click", "Click at a point of the newest screenshot. A single click selects an item; a double click opens a folder or file.", {**XY, "double": {"type": "boolean", "description": "true for a double click"}, "right": {"type": "boolean"}}, ["x", "y"]),
    tool("show_screen", "Show the whole monitor instead of the focused window, to reach the taskbar or another window."),
    tool("type_text", "Type text into the focused window.", {"text": {"type": "string"}}, ["text"]),
    tool("press_keys", "Press a key or chord, keys joined by +, such as Enter, Escape, Ctrl+S, Alt+F4, Win.", {"keys": {"type": "string"}}, ["keys"]),
    tool("scroll", "Scroll at a point: negative amount scrolls down, positive up.", {**XY, "amount": {"type": "integer"}}, ["x", "y", "amount"]),
    tool("launch_app", "Start an application by name, such as Notepad, File Explorer or Settings.", {"name": {"type": "string"}}, ["name"]),
    tool("wait", "Wait for the screen to settle.", {"seconds": {"type": "integer"}}, ["seconds"]),
    tool("done", "Finish the task with the answer, or say why it cannot be done.", {"answer": {"type": "string"}}, ["answer"]),
]

SYSTEM = ("You control a Windows 10 desktop through tools, one action at a time. After every action you are shown the "
          "focused window, or the whole monitor when no window is focused or you ask for it with show_screen; the text "
          "before the screenshot says which. Points are on a 0-1000 scale across and down the newest screenshot. When the task is "
          "finished, call done with the answer.")

class DeskDive:
    def __init__(self):
        self.p = subprocess.Popen([DD, 'mcp'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, creationflags=0x08000000)
        self.n = 0
        self.call_raw("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "trial", "version": "1"}})
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        self.last = None
    def send(self, msg):
        self.p.stdin.write((json.dumps(msg) + "\n").encode()); self.p.stdin.flush()
    def call_raw(self, method, params):
        self.n += 1
        self.send({"jsonrpc": "2.0", "id": self.n, "method": method, "params": params})
        while True:
            line = json.loads(self.p.stdout.readline())
            if line.get("id") == self.n: return line
    def tool(self, name, args):
        r = self.call_raw("tools/call", {"name": name, "arguments": args}).get("result", {})
        text = "\n".join(c.get("text", "") for c in r.get("content", []) if c.get("type") == "text")
        image = next((c["data"] for c in r.get("content", []) if c.get("type") == "image"), None)
        return r.get("isError", False), text, image
    def observe(self, monitor=MONITOR, roi=None, size=(W, H)):
        args = {"monitor_id": monitor, "max_size": list(size)}
        if roi: args["roi"] = roi
        err, text, image = self.tool("desktop_observe", args)
        self.last = json.loads(text) if not err else None
        return err, text, image
    def view(self, whole=False):
        """The focused window cropped from the monitor it stands on, or that whole monitor. Returns the image and a note."""
        self.observe(size=(320, 180))
        info = self.last
        window = info.get("active_window") or {}
        b = window.get("bounds")
        monitors = info.get("monitors", [])
        def holds(m, x, y):
            mb = m["bounds"]; return mb["x"] <= x < mb["x"] + mb["width"] and mb["y"] <= y < mb["y"] + mb["height"]
        monitor = next((m for m in monitors if b and holds(m, b["x"] + b["width"] // 2, b["y"] + b["height"] // 2)), None) \
            or next((m for m in monitors if m.get("primary")), monitors[0])
        mb = monitor["bounds"]
        roi = None
        if b and not whole and window.get("app") not in ("Progman", "WorkerW", "Shell_TrayWnd"):
            x0 = max(b["x"], mb["x"]); y0 = max(b["y"], mb["y"])
            x1 = min(b["x"] + b["width"], mb["x"] + mb["width"]); y1 = min(b["y"] + b["height"], mb["y"] + mb["height"])
            if x1 - x0 > 200 and y1 - y0 > 150 and (x1 - x0) * (y1 - y0) < mb["width"] * mb["height"] * 0.95:
                roi = {"x": x0, "y": y0, "width": x1 - x0, "height": y1 - y0}
        err, text, image = self.observe(monitor["id"], roi)
        self.frame = {"monitor": mb, "roi": roi or {"x": mb["x"], "y": mb["y"], "width": mb["width"], "height": mb["height"]},
                      "w": self.last["width"], "h": self.last["height"]}
        what = ("the focused window '%s'" % window.get("title", "")) if roi else "the whole monitor%s" % (
            " (focused: '%s')" % window.get("title", "") if window.get("title") else "")
        return image, what
    def act(self, action=None, update=None):
        env = dict(self.last["envelope"]); env["command_id"] = "trial-" + uuid.uuid4().hex[:12]
        args = {"envelope": env}
        if action is not None: args["action"] = action
        if update is not None: args["update"] = update
        return self.tool("desktop_act", args)
    def status(self):
        return json.loads(self.tool("session_status", {})[1])
    def close(self):
        try: self.p.stdin.close(); self.p.wait(10)
        except Exception: self.p.kill()

def point(dd, x, y):
    f = dd.frame; r = f["roi"]; m = f["monitor"]
    vx = r["x"] + x * r["width"] / 1000; vy = r["y"] + y * r["height"] / 1000
    return {"x": min(max((vx - m["x"]) / m["width"], 0.0), 1.0), "y": min(max((vy - m["y"]) / m["height"], 0.0), 1.0)}

def chord(keys):
    return [k.strip() for k in keys.split('+') if k.strip()]

def ask_model(messages):
    body = json.dumps({"model": "gemma4-12b", "messages": messages, "tools": TOOLS, "tool_choice": "auto", "max_tokens": 600, "temperature": 0.2}).encode()
    req = urllib.request.Request(MODEL, body, {"Content-Type": "application/json", "Authorization": "Bearer " + KEY})
    started = time.time()
    with urllib.request.urlopen(req, timeout=120) as r:
        answer = json.loads(r.read())
    return answer["choices"][0]["message"], time.time() - started

def screen_message(image, note):
    return {"role": "user", "content": [{"type": "text", "text": note},
                                         {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + image}}]}

def run(task_id, task):
    folder = os.path.join(OUT, task_id); os.makedirs(folder, exist_ok=True)
    log = open(os.path.join(folder, 'log.jsonl'), 'w', encoding='utf-8')
    def record(**entry): log.write(json.dumps(entry, ensure_ascii=False) + "\n"); log.flush()
    dd = DeskDive()
    outcome = {"task": task_id, "steps": 0, "answer": None, "ended": None}
    try:
        dd.observe()
        err, text, _ = dd.act(action={"key": {"chord": ["Win", "d"]}})
        record(step=0, setup="Win+D", error=err, result=text[:300])
        time.sleep(1.0)
        image, note = dd.view()
        open(os.path.join(folder, 'step00.jpg'), 'wb').write(base64.b64decode(image))
        messages = [{"role": "system", "content": SYSTEM},
                    screen_message(image, "Task: " + task + "\nThe screen now: " + note)]
        previous = None; repeats = 0
        for step in range(1, MAX_STEPS + 1):
            outcome["steps"] = step
            message, seconds = ask_model(messages)
            calls = message.get("tool_calls") or []
            record(step=step, model_seconds=round(seconds, 1), content=(message.get("content") or "")[:500],
                   reasoning=(message.get("reasoning_content") or "")[:600],
                   calls=[{"name": c["function"]["name"], "arguments": c["function"]["arguments"]} for c in calls])
            messages.append({"role": "assistant", "content": message.get("content") or "", "tool_calls": calls[:1]} if calls
                            else {"role": "assistant", "content": message.get("content") or ""})
            if not calls:
                messages.append({"role": "user", "content": "Use a tool: act on the desktop, or call done."})
                continue
            call = calls[0]; name = call["function"]["name"]
            try: args = json.loads(call["function"]["arguments"] or "{}")
            except json.JSONDecodeError: args = {}
            if name == "done":
                outcome["answer"] = args.get("answer"); outcome["ended"] = "done"; break
            active = (dd.last or {}).get("active_window") or {}
            signature = (name, json.dumps(args, sort_keys=True))
            repeats = repeats + 1 if signature == previous else 0
            previous = signature
            if repeats >= 2:
                outcome["ended"] = "repeated an action three times"; record(step=step, guard="loop"); break
            if repeats == 1 and name not in ("wait", "show_screen"):
                result = "You just did exactly this and the screen did not change the way you need. Do something different."
                record(step=step, guard="repeat")
            elif name in ("type_text", "press_keys") and active.get("app") == TERMINAL:
                result = "Refused: the focused window is a terminal. Focus the target application first."
                record(step=step, guard=result)
            else:
                if name == "click":
                    err, result, _ = dd.act(action={"click": {"target": {"point": point(dd, args.get("x", 0), args.get("y", 0))},
                                                               "button": "right" if args.get("right") else "left",
                                                               "count": 2 if args.get("double") else 1}})
                elif name == "show_screen":
                    err, result = False, "The whole monitor follows."
                elif name == "type_text":
                    err, result, _ = dd.act(action={"text": str(args.get("text", ""))})
                elif name == "press_keys":
                    err, result, _ = dd.act(action={"key": {"chord": chord(str(args.get("keys", "")))}})
                elif name == "scroll":
                    err, result, _ = dd.act(action={"scroll": {"target": {"point": point(dd, args.get("x", 0), args.get("y", 0))}, "delta": int(args.get("amount", -3))}})
                elif name == "launch_app":
                    err, result, _ = dd.act(update={"semantic_action": {"intent": "launch_app", "target": str(args.get("name", "")), "expected_effect": "the application opens"}})
                elif name == "wait":
                    time.sleep(min(int(args.get("seconds", 1)), 10)); err, result = False, "Waited."
                else:
                    err, result = True, "No such tool."
                record(step=step, act=name, args=args, error=err, result=result[:400])
            state = dd.status().get("state")
            if state in ("reviewing", "paused", "stopped"):
                outcome["ended"] = "desktop " + state; record(step=step, state=state); break
            time.sleep(1.2)
            image, note = dd.view(whole=(name == "show_screen"))
            open(os.path.join(folder, 'step%02d.jpg' % step), 'wb').write(base64.b64decode(image))
            messages.append({"role": "tool", "tool_call_id": call.get("id", "call"), "content": (result or "Done.")[:600]})
            # Only the newest screenshot stays in front of the model; earlier ones become a line of text.
            for m in messages:
                if m["role"] == "user" and isinstance(m["content"], list):
                    m["content"] = [c for c in m["content"] if c["type"] == "text"] + [{"type": "text", "text": "(an earlier screenshot)"}]
            messages.append(screen_message(image, "The screen now: " + note))
        else:
            outcome["ended"] = "out of steps"
    except Exception as e:
        outcome["ended"] = "rig error: %r" % e
    finally:
        dd.close()
        record(outcome=outcome); log.close()
    return outcome

if __name__ == '__main__':
    results = [run(t, TASKS[t]) for t in (sys.argv[1:] or list(TASKS))]
    json.dump(results, open(os.path.join(OUT, 'summary.json'), 'w', encoding='utf-8'), indent=1, ensure_ascii=False)
