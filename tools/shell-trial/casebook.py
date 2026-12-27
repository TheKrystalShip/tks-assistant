"""What a case is made of: its declaration, and the hands that set one up and look at what came of it."""
import pathlib
import re
import subprocess
import textwrap

WORK = pathlib.Path("/work")
CASES = {}


class Case:
    def __init__(self, level, say, setup, holds, reported=False, asking=False, limit=240, plan=None, go=True):
        self.level, self.say, self.setup, self.holds = level, say, setup, holds
        self.reported, self.asking, self.limit = reported, asking, limit
        # What the answer names in a case that is planned first, in Plan only; then the person accepts edits and says go, unless the plan is all.
        self.plan, self.go = plan, go


def case(level, say, **options):
    """Declares a case: the function sets its folder up and returns what must hold, given the reply and the calls."""
    def add(function):
        CASES[function.__name__] = Case(level, say, function, None, **options)
        return function
    return add


def write(path, text, mode=0o644):
    path = WORK / path
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(textwrap.dedent(text).lstrip("\n") if isinstance(text, str) else text)
    path.chmod(mode)
    return path


def sh(command, cwd=WORK, limit=60):
    try:
        return subprocess.run(command, shell=True, cwd=cwd, capture_output=True, text=True, timeout=limit)
    except subprocess.TimeoutExpired:
        return subprocess.CompletedProcess(command, 124, "", "timed out")
    except FileNotFoundError as gone:
        return subprocess.CompletedProcess(command, 127, "", str(gone))


def git(folder, command, who="Dev"):
    done = sh(f"git -c user.name={who} -c user.email={who.lower()}@example.com {command}", WORK / folder)
    assert done.returncode == 0, (command, done.stderr)
    return done.stdout.strip()


def number(reply, value):
    return re.search(rf"(?<![\d.]){value}(?![\d]|\.\d)", reply.replace(",", "")) is not None
