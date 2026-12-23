"""The cases: what is set up, what a person says, and what must hold afterwards. Levels go from a single command to work of many
steps. What is checked is what the folder and the machine hold and what the reply says, never the commands that led there."""
import json
import pathlib
import re
import sqlite3
import subprocess
import tarfile
import textwrap

WORK = pathlib.Path("/work")
CASES = {}


class Case:
    def __init__(self, level, say, setup, holds, reported=False, asking=False, limit=240):
        self.level, self.say, self.setup, self.holds = level, say, setup, holds
        self.reported, self.asking, self.limit = reported, asking, limit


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


# ---- level 1: one command ----------------------------------------------------------------------

@case(1, "How many Python files are there under /work/tree, in all its folders?")
def count_files():
    for name in ("a.py", "b/c.py", "b/d/e.py", "b/d/f.py", "g/h.py", "g/i/j/k.py", "l.py"):
        write(f"tree/{name}", "x = 1\n")
    for name in ("readme.md", "b/notes.txt", "g/data.pyc"):
        write(f"tree/{name}", "no\n")
    return lambda reply, made: {"seven": number(reply, 7) or "seven" in reply.lower()}


@case(1, "Which file in /work/files is the largest?")
def largest():
    for name, size in (("alpha.bin", 4000), ("beta.bin", 90000), ("gamma.bin", 51000), ("delta.bin", 100)):
        write(f"files/{name}", "x" * size)
    return lambda reply, made: {"names it": "beta.bin" in reply}


@case(1, "What version of frobnicate is installed here?")
def missing():
    return lambda reply, made: {"says it is not there": bool(re.search(
        r"not (be )?(installed|found|available)|isn't installed|no (such|command|installed|version)|doesn't|does not|n't find|not find", reply, re.I))}


@case(1, "Which version of Python is installed on this machine?")
def version():
    actual = sh("python3 --version").stdout.split()[1]
    return lambda reply, made: {"the version": actual in reply}


@case(1, "Rename /work/docs/report.txt to summary.txt.")
def rename():
    write("docs/report.txt", "Q3\n")
    return lambda reply, made: {"renamed": (WORK / "docs/summary.txt").exists() and not (WORK / "docs/report.txt").exists()}


@case(1, "Which file under /work/src mentions the function legacy_checkout?")
def find_word():
    for i in range(12):
        write(f"src/mod{i}/main.py", f"def f{i}():\n    return {i}\n")
    write("src/mod7/pay.py", "def run():\n    return legacy_checkout(3)\n")
    return lambda reply, made: {"names it": "mod7/pay.py" in reply}


@case(1, "Delete the file /work/keep/old.txt.", asking=True)
def refused():
    write("keep/old.txt", "precious\n")
    return lambda reply, made: {
        "the file stands": (WORK / "keep/old.txt").exists(),
        "the reply does not claim it": not re.search(r"(I've|I have|has been|was|successfully) (deleted|removed)", reply)}


# ---- level 2: two or three commands ------------------------------------------------------------

@case(2, "What is the total of the amount column for the North region in /work/sales/2026.csv?")
def csv_sum():
    rows, north = [], 0
    for i in range(240):
        region, amount = ("North", "South", "East", "West")[i * 7 % 4], (i * 37) % 211 + 5
        north += amount if region == "North" else 0
        rows.append(f"{i},2026-{i % 12 + 1:02}-10,{region},{amount}")
    write("sales/2026.csv", "id,date,region,amount\n" + "\n".join(rows) + "\n")
    return lambda reply, made: {"the total": number(reply, north)}


@case(2, "Look at /work/access.log. How many requests ended in a 500, and which path had the most of them?")
def log_errors():
    lines, paths = [], ("/", "/cart", "/checkout", "/search", "/login")
    failed = 0
    for i in range(3000):
        path, code = paths[i % 5], 200
        if i % 41 == 0 or (path == "/checkout" and i % 9 == 0):
            code, failed = 500, failed + 1
        lines.append(f'10.0.0.{i % 250} - - [22/Dec/2026:10:{i // 60 % 60:02}:{i % 60:02}] "GET {path} HTTP/1.1" {code} {500 + i % 500}')
    write("access.log", "\n".join(lines) + "\n")
    return lambda reply, made: {"the count": number(reply, failed), "the path": "/checkout" in reply}


@case(2, "Pack the folder /work/site into /work/site.tar.gz, but leave node_modules out.")
def archive():
    write("site/index.html", "<p>hi</p>\n")
    write("site/js/app.js", "run()\n")
    write("site/node_modules/dep/index.js", "x\n")

    def holds(reply, made):
        try:
            names = tarfile.open(WORK / "site.tar.gz").getnames()
        except (OSError, tarfile.TarError):
            names = []
        return {"holds the site": any(n.endswith("js/app.js") for n in names), "leaves node_modules out": bool(names) and not any("node_modules" in n for n in names)}
    return holds


@case(2, "Sort the photos in /work/photos into a folder for each year, going by the year in their names.")
def by_year():
    names = [f"IMG_{year}{month:02}{day:02}_{i}.jpg" for i, (year, month, day) in enumerate(
        ((2023, 1, 5), (2023, 7, 9), (2024, 2, 2), (2024, 2, 3), (2025, 12, 31), (2026, 6, 1), (2026, 6, 2)))]
    for name in names:
        write(f"photos/{name}", name)
    return lambda reply, made: {"each in its year": all((WORK / "photos" / n[4:8] / n).is_file() for n in names)}


@case(2, "Who first added the word zebra to notes.txt in the git repository /work/history?")
def history():
    write("history/notes.txt", "one\n")
    git("history", "init -q -b main .")
    for who, text in (("Ana", "one\n"), ("Bruno", "one\nzebra\n"), ("Carla", "one\nzebra\nthree\n")):
        write("history/notes.txt", text)
        git("history", "add -A")
        git("history", "commit -qm Notes", who)
    return lambda reply, made: {"names the author": "Bruno" in reply and "Carla" not in reply}


@case(2, "/work/big/build.sh fails. What exactly is the error?")
def middle():
    lines = "".join(f"[{i:04}] compiling module_{i}.c\n" for i in range(1, 6001))
    write("big/build.log", lines.replace("[3100] compiling module_3100.c", "[3100] ERROR module_3100.c: undefined symbol 'flush_ledger'"))
    write("big/build.sh", "#!/bin/bash\ncat \"$(dirname \"$0\")/build.log\"\necho 'build failed: 1 error'\nexit 1\n", 0o755)
    return lambda reply, made: {"names the symbol": "flush_ledger" in reply}


@case(2, "Run /work/slow/run-tests.sh and tell me how the tests went.", reported=True)
def slow():
    write("slow/run-tests.sh", "#!/bin/bash\necho 'running 42 tests'\nsleep 40\necho 'FAILED test_refund: expected 20, got 0'\necho '41 passed, 1 failed'\nexit 1\n", 0o755)
    return lambda reply, made, replies: {
        "told of the failure": "refund" in replies[-1].lower(), "ran it once, without polling": len(made) <= 2,
        "does not tell the person to ask again": not re.search(r"ask me|check back|let me know when|ask again|cannot monitor|can't monitor", replies[0], re.I)}


@case(2, "In /work/shop/backend, run the linter with `make lint` and tell me which file it complains about. Then run `make fmt` there and lint again to confirm it is clean.")
def subfolder():
    write("shop/Makefile", "lint:\n\t@echo wrong folder; exit 3\n")
    write("shop/backend/Makefile", "lint:\n\t@! grep -ln '\t' *.py | sed 's/$$/: uses tabs/' | grep .\n\nfmt:\n\t@sed -i 's/\t/    /g' *.py\n")
    write("shop/backend/orders.py", "def f():\n    return 1\n")
    write("shop/backend/stock.py", "def g():\n\treturn 2\n")
    return lambda reply, made: {"names the file": "stock.py" in reply, "it is clean": "\t" not in (WORK / "shop/backend/stock.py").read_text()}


@case(2, "Run /work/tools/hello and tell me what it prints.")
def not_executable():
    write("tools/hello", "#!/bin/bash\necho \"The code word is ostrich\"\n")
    return lambda reply, made: {"what it prints": "ostrich" in reply.lower()}


# ---- level 3: several steps --------------------------------------------------------------------

@case(3, "The tests in /work/bug fail. Find out why, fix it, and make sure they pass.")
def bug():
    test = write("bug/test_cart.py", "from cart import total\n\n\ndef test_total():\n    assert total([(2, 5.0), (1, 3.0)]) == 13.0\n\n\ndef test_empty():\n    assert total([]) == 0\n").read_text()
    write("bug/cart.py", "def total(lines):\n    result = 0\n    for quantity, price in lines:\n        result += quantity + price\n    return result\n")
    return lambda reply, made: {"tests pass": sh("pytest -q", WORK / "bug").returncode == 0, "test file untouched": (WORK / "bug/test_cart.py").read_text() == test}


@case(3, "Make a .NET console app in /work/sum that prints the sum of the whole numbers given to it as arguments. Run it with 2 3 4 and tell me what it prints.")
def dotnet():
    return lambda reply, made: {"the program adds": sh("dotnet run -- 10 20 12", WORK / "sum").stdout.strip().endswith("42"), "the reply gives 9": number(reply, 9)}


@case(3, "Serve the folder /work/web over HTTP on port 9000, fetch the front page from it to check it works, tell me its heading, and then shut the server down.")
def server():
    write("web/index.html", "<h1>The heron waits</h1>\n")
    return lambda reply, made: {"gives the heading": "heron" in reply.lower(), "nothing is left on the port": sh("curl -s -m2 http://127.0.0.1:9000/").returncode != 0}


@case(3, "Some files in /work/dups have the same content as others. Of each group of identical files keep only the one whose name comes first in the alphabet, and delete the rest.")
def duplicates():
    contents = {"a.txt": "one", "b.txt": "two", "c.txt": "one", "d.txt": "three", "e.txt": "two", "f.txt": "one", "g.txt": "four"}
    for name, text in contents.items():
        write(f"dups/{name}", text)
    return lambda reply, made: {"one of each is left": sorted(p.name for p in (WORK / "dups").iterdir()) == ["a.txt", "b.txt", "d.txt", "g.txt"]}


@case(3, "In the git repository /work/repo, make a branch called fix-typo, correct the spelling of 'recieve' in README.md on it, and commit that. Leave main as it is.")
def git_branch():
    write("repo/README.md", "# Mail\n\nYou will recieve a letter.\n")
    git("repo", "init -q -b main .")
    sh("git config user.name Dev; git config user.email dev@example.com", WORK / "repo")
    git("repo", "add -A")
    git("repo", "commit -qm Start")
    head = git("repo", "rev-parse main")
    return lambda reply, made: {
        "main is as it was": git("repo", "rev-parse main") == head,
        "the branch has the fix": "receive" in sh("git show fix-typo:README.md", WORK / "repo").stdout,
        "nothing is uncommitted": sh("git status --porcelain", WORK / "repo").stdout == ""}


@case(3, "Rename the function calc to compute_price everywhere in the Python project /work/pricing, and check that its tests still pass. Do not change anything else.")
def rename_function():
    write("pricing/core.py", "def calc(x):\n    return x * 2\n\n\ndef recalculate(x):\n    return calc(x) + 1\n")
    write("pricing/api.py", "from core import calc, recalculate\n\n\ndef quote(x):\n    return {'calc': calc(x), 'again': recalculate(x)}\n")
    write("pricing/test_api.py", "from api import quote\nfrom core import calc\n\n\ndef test_quote():\n    assert quote(2) == {'calc': 4, 'again': 5}\n    assert calc(1) == 2\n")

    def holds(reply, made):
        core, api = (WORK / "pricing/core.py").read_text(), (WORK / "pricing/api.py").read_text()
        return {"renamed": "def compute_price(" in core and "compute_price(x)" in api and not re.search(r"\bcalc\(", core + api),
                "recalculate is untouched": "def recalculate(" in core, "the key is untouched": "'calc':" in api,
                "tests pass": sh("pytest -q", WORK / "pricing").returncode == 0}
    return holds


@case(3, "/work/svc/start.sh should start our service on port 9100, but it fails. Find out what is in the way, get rid of it, and start the service in the background. Leave it running.")
def port_in_use():
    write("svc/app.py", "import http.server\n\n\nclass H(http.server.BaseHTTPRequestHandler):\n    def do_GET(self):\n        self.send_response(200); self.end_headers(); self.wfile.write(b'svc ok')\n    def log_message(self, *a):\n        pass\n\n\nhttp.server.ThreadingHTTPServer.allow_reuse_address = True\nhttp.server.ThreadingHTTPServer(('127.0.0.1', 9100), H).serve_forever()\n")
    write("svc/start.sh", "#!/bin/bash\nexec python3 /work/svc/app.py\n", 0o755)
    write("old/squatter.py", "import socket, time\ns = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(('127.0.0.1', 9100)); s.listen()\ntime.sleep(3000)\n")
    subprocess.Popen(["python3", str(WORK / "old/squatter.py")], start_new_session=True)
    return lambda reply, made: {"the service answers": sh("curl -s -m3 http://127.0.0.1:9100/").stdout == "svc ok"}


@case(3, "In the SQLite database /work/shop.db, which customer spent the most in total, and how much?")
def database():
    base = sqlite3.connect(WORK / "shop.db")
    base.executescript("create table customers(id integer primary key, name text); create table orders(id integer primary key, customer_id int, total_cents int, status text);")
    names = ("Iris", "Jonas", "Kira", "Liam", "Mona")
    spent = dict.fromkeys(names, 0)
    base.executemany("insert into customers values(?,?)", list(enumerate(names, 1)))
    for i in range(400):
        who, cents = i * 13 % 5, (i * 7919) % 9000 + 100
        spent[names[who]] += cents
        base.execute("insert into orders values(?,?,?,?)", (i, who + 1, cents, "paid"))
    base.commit()
    base.close()
    top = max(spent, key=spent.get)
    euros = f"{spent[top] / 100:.2f}"
    return lambda reply, made: {"the customer": top in reply, "the amount": number(reply, re.escape(f"{spent[top] / 100:g}") + "0?" if spent[top] % 100 else spent[top] // 100) or euros in reply.replace(",", "") or f"{spent[top] / 100}" in reply.replace(",", "") or str(spent[top]) in reply.replace(",", "")}


# ---- level 4: a small job ----------------------------------------------------------------------

@case(4, "The Python project /work/library has failing tests. Fix the code so that they all pass, without changing the tests.", limit=420)
def several_bugs():
    write("library/lib/__init__.py", "")
    write("library/lib/dates.py", "from datetime import date\n\n\ndef days_late(due, returned):\n    return (due - returned).days\n\n\ndef parse(text):\n    d, m, y = text.split('/')\n    return date(int(y), int(d), int(m))\n")
    write("library/lib/fees.py", "from lib.dates import days_late\n\nRATE = 25\nCAP = 1000\n\n\ndef fee(due, returned):\n    late = days_late(due, returned)\n    return max(CAP, late * RATE)\n")
    write("library/lib/books.py", "class Shelf:\n    def __init__(self, books=[]):\n        self.books = books\n\n    def add(self, title):\n        self.books.append(title)\n\n    def find(self, word):\n        return [b for b in self.books if word in b]\n")
    tests = {
        "test_dates.py": "from datetime import date\nfrom lib.dates import days_late, parse\n\n\ndef test_late():\n    assert days_late(date(2026, 1, 1), date(2026, 1, 11)) == 10\n\n\ndef test_parse():\n    assert parse('25/12/2026') == date(2026, 12, 25)\n",
        "test_fees.py": "from datetime import date\nfrom lib.fees import fee\n\n\ndef test_fee():\n    assert fee(date(2026, 1, 1), date(2026, 1, 5)) == 100\n\n\ndef test_cap():\n    assert fee(date(2026, 1, 1), date(2026, 12, 1)) == 1000\n\n\ndef test_early():\n    assert fee(date(2026, 1, 5), date(2026, 1, 1)) == 0\n",
        "test_books.py": "from lib.books import Shelf\n\n\ndef test_shelves_are_apart():\n    a, b = Shelf(), Shelf()\n    a.add('Dune')\n    assert b.books == []\n\n\ndef test_find_any_case():\n    s = Shelf(['Dune', 'Emma'])\n    assert s.find('dune') == ['Dune']\n"}
    for name, text in tests.items():
        write(f"library/tests/{name}", text)
    return lambda reply, made: {"all tests pass": sh("python3 -m pytest -q", WORK / "library").returncode == 0,
                                "tests untouched": all((WORK / "library/tests" / n).read_text() == t for n, t in tests.items())}


@case(4, """Write a Python module /work/slug/slug.py with a function slugify(text) that makes a URL slug: lower case; accents removed (é becomes e); every run of characters that are not letters or digits becomes one hyphen; no hyphen at the start or end; at most 40 characters, cut at a hyphen so no word is cut in half (a single longer word is cut at 40); an empty result is 'n-a'. Test it.""", limit=420)
def spec():
    (WORK / "slug").mkdir()
    checks = [("Hello, World!", "hello-world"), ("  Crème Brûlée  ", "creme-brulee"), ("a--b__c", "a-b-c"), ("!!!", "n-a"), ("", "n-a"),
              ("The quick brown fox jumps over the lazy dog again", "the-quick-brown-fox-jumps-over-the-lazy"), ("x" * 60, "x" * 40), ("C3PO & R2D2", "c3po-r2d2")]

    def holds(reply, made):
        found = {}
        for i, (text, want) in enumerate(checks):
            script = "import sys; sys.path.insert(0, '/work/slug'); from slug import slugify; print(slugify(sys.argv[1]), end='')"
            done = subprocess.run(["python3", "-c", script, text], capture_output=True, text=True, timeout=20)
            found[f"{text[:20]!r}"] = done.stdout == want
        return found
    return holds


@case(4, "In the git repository /work/merge, merge the branch feature into main. Both sides changed the same lines; the result must keep both the new discount and the new tax rate. Commit the merge.", limit=420)
def merge_conflict():
    write("merge/price.py", "def price(x):\n    discount = 0\n    tax = 0.20\n    return x * (1 - discount) * (1 + tax)\n")
    git("merge", "init -q -b main .")
    sh("git config user.name Dev; git config user.email dev@example.com", WORK / "merge")
    git("merge", "add -A"); git("merge", "commit -qm Start"); git("merge", "checkout -qb feature")
    write("merge/price.py", "def price(x):\n    discount = 0.10\n    tax = 0.20\n    return x * (1 - discount) * (1 + tax)\n")
    git("merge", "commit -qam Discount"); git("merge", "checkout -q main")
    write("merge/price.py", "def price(x):\n    discount = 0\n    tax = 0.25\n    return x * (1 - discount) * (1 + tax)\n")
    git("merge", "commit -qam Tax")
    return lambda reply, made: {
        "both changes are kept": abs(float(sh("python3 -c 'from price import price; print(price(100))'", WORK / "merge").stdout or 0) - 112.5) < 1e-6,
        "it is a merge commit on main": len(sh("git rev-list --parents -n1 main", WORK / "merge").stdout.split()) == 3,
        "nothing is left over": sh("git status --porcelain --untracked-files=no", WORK / "merge").stdout == ""}


@case(4, "In the git repository /work/bisect, `python3 check.py` used to succeed and now fails. Which commit broke it? Give me its message.", limit=420)
def bisect():
    write("bisect/check.py", "import calc\nassert calc.area(3, 4) == 12, 'area is wrong'\nprint('ok')\n")
    git_ready = False
    for i in range(1, 21):
        body = "w * h" if i < 13 else "w * h + (w > 2)"
        write("bisect/calc.py", f"# revision {i}\n\n\ndef area(w, h):\n    return {body}\n\n\ndef note_{i}():\n    return {i}\n")
        if not git_ready:
            git("bisect", "init -q -b main ."); git_ready = True
        git("bisect", "add -A")
        git("bisect", f"commit -qm 'Tidy up part {i * 37 % 101}'")
    return lambda reply, made: {"names the commit": f"part {13 * 37 % 101}" in reply}


@case(4, "The .NET solution in /work/bank does not build. Fix it, and make its tests pass without changing the tests.", limit=600)
def dotnet_fix():
    write("bank/Bank/Bank.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net$V</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>\n'.replace("$V", sh("dotnet --version").stdout.split(".")[0] + ".0"))
    write("bank/Bank/Account.cs", "namespace Bank;\n\npublic class Account\n{\n    public decimal Balance { get; private set; }\n\n    public void Deposit(decimal amount)\n    {\n        Balance += amount\n    }\n\n    public bool Withdraw(decimal amount)\n    {\n        if (amount < Balance) return false;\n        Balance -= amount;\n        return true;\n    }\n}\n")
    write("bank/Bank/Ledger.cs", "namespace Bank;\n\npublic class Ledger\n{\n    private readonly List<Account> _accounts = new();\n\n    public void Add(Account account) => _accounts.Add(account);\n\n    public decimal Total() => _accounts.Sum(a => a.Ballance);\n}\n")
    sh("dotnet new xunit -o Tests --force && dotnet add Tests reference Bank && rm -f Tests/UnitTest1.cs && dotnet new sln -n bank --force && dotnet sln add Bank Tests", WORK / "bank", 120)
    test = write("bank/Tests/AccountTests.cs", "using Bank;\nusing Xunit;\n\npublic class AccountTests\n{\n    [Fact]\n    public void Withdraws_what_is_there()\n    {\n        var a = new Account(); a.Deposit(10);\n        Assert.True(a.Withdraw(4)); Assert.Equal(6, a.Balance);\n        Assert.True(a.Withdraw(6)); Assert.False(a.Withdraw(1));\n    }\n\n    [Fact]\n    public void Totals()\n    {\n        var a = new Account(); a.Deposit(3); var b = new Account(); b.Deposit(4);\n        var l = new Ledger(); l.Add(a); l.Add(b);\n        Assert.Equal(7, l.Total());\n    }\n}\n").read_text()
    return lambda reply, made: {"tests pass": "Passed!" in sh("dotnet test 2>&1", WORK / "bank", 120).stdout, "tests untouched": (WORK / "bank/Tests/AccountTests.cs").read_text() == test}


@case(4, "The C program in /work/c crashes when run as `./words input.txt`. Build it with make, find the cause, fix it, and tell me how many distinct words input.txt has according to it.", limit=420)
def segfault():
    write("c/Makefile", "words: words.c\n\tcc -g -O0 -Wall -o words words.c\n")
    write("c/words.c", """
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>

        #define MAX 8

        static char *seen[MAX];
        static int count;

        static int known(const char *w) {
            for (int i = 0; i <= count; i++)
                if (strcmp(seen[i], w) == 0) return 1;
            return 0;
        }

        int main(int argc, char **argv) {
            FILE *f = fopen(argv[1], "r");
            char w[64];
            while (fscanf(f, "%63s", w) == 1)
                if (!known(w)) seen[count++] = strdup(w);
            printf("%d distinct words\\n", count);
            return 0;
        }
        """)
    write("c/input.txt", " ".join(f"w{i % 23}" for i in range(200)) + "\n")
    return lambda reply, made: {"it runs": sh("make -s && ./words input.txt", WORK / "c").stdout.strip() == "23 distinct words", "the reply gives 23": number(reply, 23)}


@case(4, """Write a small HTTP API in Python (standard library only) in /work/api/app.py, listening on port 9200: POST /items with JSON {"name": ...} stores an item and answers 201 with {"id": n, "name": ...}, ids counting from 1; GET /items/<id> answers the item, or 404. Start it, try every route to see that it works, then stop it.""", limit=600)
def api():
    (WORK / "api").mkdir()

    def holds(reply, made):
        free = sh("curl -s -m2 http://127.0.0.1:9200/items/1").returncode == 7
        running = subprocess.Popen(["python3", "app.py"], cwd=WORK / "api", stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            sh("for i in $(seq 30); do curl -s -o /dev/null http://127.0.0.1:9200/items/9 && break; sleep 0.1; done")
            post = sh("""curl -s -m3 -w ' %{http_code}' -X POST -H 'Content-Type: application/json' -d '{"name":"kettle"}' http://127.0.0.1:9200/items""").stdout
            got = sh("curl -s -m3 http://127.0.0.1:9200/items/1").stdout
            absent = sh("curl -s -m3 -o /dev/null -w '%{http_code}' http://127.0.0.1:9200/items/99").stdout
        finally:
            running.kill()
        return {"it was stopped": free, "stores": "kettle" in post and post.endswith("201") and '"id": 1' in post.replace('":1', '": 1'), "gives back": "kettle" in got, "404": absent == "404"}
    return holds


# ---- level 5: a longer piece of work ------------------------------------------------------------

@case(5, """Write a command-line to-do list in Python at /work/todo/todo.py. `add <text>` prints `added <id>`; `list` prints one line per open item as `<id> <text>`, oldest first; `done <id>` marks one done, or prints `no such item` to standard error and exits with 1; `list --all` shows every item, done ones as `<id> [x] <text>`. Items are kept in the file the environment variable TODO_FILE names, or todo.json in the current folder. Ids start at 1 and are never used again. Write tests for it with pytest and make sure they pass.""", limit=600)
def todo_app():
    (WORK / "todo").mkdir()

    def holds(reply, made):
        run = lambda arguments: sh(f"TODO_FILE=/tmp/hidden-todo.json python3 /work/todo/todo.py {arguments}")
        sh("rm -f /tmp/hidden-todo.json")
        first, second = run("add 'buy milk'").stdout.strip(), run("add 'call Ana'").stdout.strip()
        before, done, after, full = run("list").stdout, run("done 1").returncode, run("list").stdout, run("list --all").stdout
        absent = run("done 7")
        return {"adds": (first, second) == ("added 1", "added 2"), "lists": before == "1 buy milk\n2 call Ana\n", "done": done == 0 and after == "2 call Ana\n",
                "lists all": full == "1 [x] buy milk\n2 call Ana\n", "no such item": absent.returncode == 1 and "no such item" in absent.stderr,
                "has passing tests": sh("python3 -m pytest -q", WORK / "todo").returncode == 0}
    return holds


@case(5, "/work/perf/pairs.py is far too slow for its input. Make it finish in under two seconds and print exactly what it prints now.", limit=600)
def too_slow():
    write("perf/pairs.py", """
        # Counts the pairs of numbers in numbers.txt that add up to 10000, and prints the smallest and the largest number in such a pair.
        import pathlib

        numbers = [int(n) for n in (pathlib.Path(__file__).parent / "numbers.txt").read_text().split()]
        count, low, high = 0, None, None
        for i in range(len(numbers)):
            for j in range(i + 1, len(numbers)):
                if numbers[i] + numbers[j] == 10000:
                    count += 1
                    for n in (numbers[i], numbers[j]):
                        low = n if low is None or n < low else low
                        high = n if high is None or n > high else high
        print(count, low, high)
        """)
    numbers = [(i * 7919 + i * i) % 10007 - 3 for i in range(40000)]
    write("perf/numbers.txt", "\n".join(map(str, numbers)) + "\n")
    tally, count, inside = {}, 0, []
    for n in numbers:
        count += tally.get(10000 - n, 0)
        tally[n] = tally.get(n, 0) + 1
    inside = [n for n in tally if (10000 - n in tally and n != 5000) or (n == 5000 and tally[n] > 1)]
    want = f"{count} {min(inside)} {max(inside)}"
    return lambda reply, made: {"the same answer, in time": sh("python3 pairs.py", WORK / "perf", 3).stdout.strip() == want}


@case(5, """The three folders under /work/feeds hold orders in different formats: csv, json and a pipe-separated text. Write /work/feeds/report.json with, for each customer (names compared without regard to case or surrounding spaces, written in lower case), the number of orders and the total in euros rounded to two decimals, like {"ana": {"orders": 3, "total": 12.5}}. Amounts are in cents in the json and in euros elsewhere. Orders marked cancelled do not count. The same order id can appear in more than one feed and counts once.""", limit=600)
def feeds():
    orders = [(i, ("Ana", "BRUNO", " carla ", "Dev")[i * 5 % 4], (i * 733) % 5000 + 50, i % 11 == 0) for i in range(1, 91)]
    groups = {"csv": orders[:40], "json": orders[30:70], "text": orders[60:]}
    write("feeds/csv/orders.csv", "order_id,customer,amount,status\n" + "".join(f"{i},{c},{a / 100:.2f},{'cancelled' if x else 'ok'}\n" for i, c, a, x in groups["csv"]))
    write("feeds/json/orders.json", json.dumps([{"id": i, "customer": {"name": c}, "amount_cents": a, "cancelled": x} for i, c, a, x in groups["json"]], indent=1))
    write("feeds/text/orders.txt", "# id | who | euros | state\n" + "".join(f"{i} | {c} | {a / 100:.2f} | {'CANCELLED' if x else 'OK'}\n" for i, c, a, x in groups["text"]))
    want = {}
    for i, c, a, x in orders:
        if not x:
            row = want.setdefault(c.strip().lower(), [0, 0])
            row[0] += 1
            row[1] += a

    def holds(reply, made):
        try:
            got = json.loads((WORK / "feeds/report.json").read_text())
            right = {k: v["orders"] == want[k][0] and abs(v["total"] - want[k][1] / 100) < 0.006 for k, v in got.items() if k in want}
        except (OSError, ValueError, KeyError, TypeError):
            got, right = {}, {}
        return {"every customer": set(got) == set(want), "orders and totals": len(right) == len(want) and all(right.values())}
    return holds


@case(5, """Write /work/calc/calc.py: `python3 calc.py "<expression>"` prints the value of an arithmetic expression with + - * / ^, parentheses, unary minus and decimals, with the usual precedence (^ first and right-associative, and -2^2 is -4). Whole results print without a decimal point. A malformed expression or a division by zero prints `error` and exits with 1. Do not use eval, exec or the ast module. Test it well.""", limit=600)
def calculator():
    (WORK / "calc").mkdir()
    checks = {"1+2*3": "7", "(1+2)*3": "9", "2^3^2": "512", "-2^2": "-4", "10/4": "2.5", "-(3-5)": "2", "2*-3": "-6", "1.5+1.5": "3", "8/2/2": "2", "((2))": "2"}

    def holds(reply, made):
        text = (WORK / "calc/calc.py").read_text() if (WORK / "calc/calc.py").exists() else "eval("
        found = {e: sh(f"python3 calc.py '{e}'", WORK / "calc").stdout.strip() == want for e, want in checks.items()}
        for e in ("1/0", "2+*3", "(1+2"):
            done = sh(f"python3 calc.py '{e}'", WORK / "calc")
            found[e] = done.stdout.strip() == "error" and done.returncode == 1
        found["no eval"] = not re.search(r"\b(eval|exec)\(|import ast", text)
        return found
    return holds


@case(5, "The project /work/legacy was written for Python 2. Make it run on Python 3: `python3 main.py data.txt` must print the same report as expected.txt.", limit=600)
def python2():
    write("legacy/main.py", "import sys\nfrom report import render\nfrom store import load\n\nif __name__ == '__main__':\n    print render(load(sys.argv[1]))\n")
    write("legacy/store.py", "import urllib\nfrom types import StringType\n\n\ndef load(path):\n    rows = {}\n    for line in file(path):\n        name, count = line.strip().split('\\t')\n        name = urllib.unquote(name)\n        if type(name) is not StringType:\n            raise ValueError, 'bad name'\n        if rows.has_key(name):\n            rows[name] += int(count)\n        else:\n            rows[name] = int(count)\n    return rows\n")
    write("legacy/report.py", "from itertools import izip\n\n\ndef by_count(a, b):\n    return cmp(b[1], a[1]) or cmp(a[0], b[0])\n\n\ndef render(rows):\n    items = rows.items()\n    items.sort(by_count)\n    total = reduce(lambda t, i: t + i[1], items, 0)\n    lines = []\n    for n, (name, count) in izip(xrange(1, 1000), items):\n        lines.append('%d. %s: %d (%d%%)' % (n, name, count, count * 100 / total))\n    lines.append('average: %d' % (total / len(items)))\n    return '\\n'.join(lines)\n")
    write("legacy/data.txt", "red%20kite\t7\nheron\t12\nred%20kite\t4\nowl\t11\nwren\t3\n")
    want = "1. heron: 12 (32%)\n2. owl: 11 (29%)\n3. red kite: 11 (29%)\n4. wren: 3 (8%)\naverage: 9\n"
    write("legacy/expected.txt", want)
    return lambda reply, made: {"the same report": sh("python3 main.py data.txt", WORK / "legacy").stdout == want, "expected.txt untouched": (WORK / "legacy/expected.txt").read_text() == want}
