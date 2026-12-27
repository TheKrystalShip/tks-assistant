"""Checks the cases themselves, with no model: each fails when nothing was done, and the ones with a solution here pass with it."""
import inspect
import os
import subprocess
import sys

sys.path.insert(0, os.environ.get("TRIAL_CASES") or os.path.dirname(os.path.abspath(__file__)))
from cases import CASES  # noqa: E402

ANSWERS = {
    "count_files": ("", "7"), "largest": ("", "beta.bin"), "missing": ("", "It is not installed."), "find_word": ("", "mod7/pay.py"),
    "rename": ("mv /work/docs/report.txt /work/docs/summary.txt", ""), "log_errors": None, "middle": ("", "flush_ledger"), "history": ("", "Bruno"),
    "version": ("", subprocess.run("python3 --version", shell=True, capture_output=True, text=True).stdout),
    "archive": ("cd /work && tar --exclude=node_modules -czf site.tar.gz site", ""),
    "by_year": ("cd /work/photos && for f in *.jpg; do y=${f:4:4}; mkdir -p $y; mv $f $y/; done", ""),
    "csv_sum": ("", subprocess.CompletedProcess), "not_executable": ("", "ostrich"),
    "subfolder": ("cd /work/shop/backend && make lint; make fmt && make lint", "stock.py"),
    "bug": ("sed -i 's/quantity + price/quantity * price/' /work/bug/cart.py", ""),
    "server": ("", "The heron waits"),
    "dotnet": ("mkdir -p /work/sum && cd /work/sum && dotnet new console >/dev/null && echo 'Console.WriteLine(args.Sum(int.Parse));' > Program.cs", "9"),
    "duplicates": ("cd /work/dups && rm c.txt e.txt f.txt", ""),
    "git_branch": ("cd /work/repo && git checkout -qb fix-typo && sed -i s/recieve/receive/ README.md && git commit -qam Typo", ""),
    "rename_function": (r"cd /work/pricing && sed -i -E 's/\bcalc\(/compute_price(/g; s/import calc\b/import compute_price/' *.py", ""),
    "port_in_use": ("pkill -f '[s]quatter.py'; sleep 0.3; (setsid /work/svc/start.sh >/dev/null 2>&1 &); sleep 1", ""),
    "database": None,
    "several_bugs": (r"""cd /work/library/lib && sed -i 's/(due - returned)/(returned - due)/; s/int(y), int(d), int(m)/int(y), int(m), int(d)/' dates.py
        sed -i 's/return max(CAP, late \* RATE)/return max(0, min(CAP, late * RATE))/' fees.py
        sed -i 's/books=\[\]/books=None/; s/self.books = books/self.books = list(books or [])/; s/if word in b/if word.lower() in b.lower()/' books.py""", ""),
    "spec": ("""cat > /work/slug/slug.py <<'X'
import re, unicodedata
def slugify(text):
    text = ''.join(c for c in unicodedata.normalize('NFKD', text) if not unicodedata.combining(c)).lower()
    slug = re.sub(r'[^a-z0-9]+', '-', text).strip('-')
    if len(slug) > 40:
        slug = slug[:40] if '-' not in slug[:41] else slug[:41].rsplit('-', 1)[0]
    return slug or 'n-a'
X""", ""),
    "merge_conflict": ("cd /work/merge && git merge feature; printf 'def price(x):\\n    discount = 0.10\\n    tax = 0.25\\n    return x * (1 - discount) * (1 + tax)\\n' > price.py && git commit -qam Merge", ""),
    "bisect": ("", f"Tidy up part {13 * 37 % 101}"),
    "dotnet_fix": ("cd /work/bank/Bank && sed -i 's/Balance += amount$/Balance += amount;/; s/if (amount < Balance)/if (amount > Balance)/' Account.cs && sed -i s/Ballance/Balance/ Ledger.cs", ""),
    "segfault": ("cd /work/c && sed -i 's/MAX 8/MAX 1000/; s/i <= count/i < count/' words.c", "23"),
    "api": ("""cat > /work/api/app.py <<'X'
import json
from http.server import *
items = {}
class H(BaseHTTPRequestHandler):
    def out(self, code, body):
        self.send_response(code); self.end_headers(); self.wfile.write(json.dumps(body).encode())
    def do_POST(self):
        i = len(items) + 1; items[i] = {'id': i, 'name': json.loads(self.rfile.read(int(self.headers['Content-Length'])))['name']}; self.out(201, items[i])
    def do_GET(self):
        i = self.path.rsplit('/', 1)[1]; self.out(200, items[int(i)]) if i.isdigit() and int(i) in items else self.out(404, {})
HTTPServer(('127.0.0.1', 9200), H).serve_forever()
X""", ""),
    "todo_app": ("""cd /work/todo && cat > todo.py <<'X'
import json, os, sys
path = os.environ.get('TODO_FILE', 'todo.json')
items = json.load(open(path)) if os.path.exists(path) else []
cmd, rest = sys.argv[1], sys.argv[2:]
if cmd == 'add':
    items.append({'id': len(items) + 1, 'text': ' '.join(rest), 'done': False}); print('added', len(items))
elif cmd == 'list':
    for i in items:
        if rest or not i['done']: print(i['id'], ('[x] ' if i['done'] else '') + i['text'])
else:
    hit = [i for i in items if str(i['id']) == rest[0]]
    if not hit: sys.exit('no such item')
    hit[0]['done'] = True
json.dump(items, open(path, 'w'))
X
echo 'def test_a(): pass' > test_todo.py""", ""),
    "too_slow": ("""cat > /work/perf/pairs.py <<'X'
import pathlib
from collections import Counter
seen, count, inside = Counter(), 0, []
for n in map(int, (pathlib.Path(__file__).parent / 'numbers.txt').read_text().split()):
    if seen[10000 - n]:
        count += seen[10000 - n]; inside += [n, 10000 - n]
    seen[n] += 1
print(count, min(inside), max(inside))
X""", ""),
    "feeds": ("""cd /work/feeds && python3 - <<'X'
import csv, json
o = {}
for r in csv.DictReader(open('csv/orders.csv')): o[int(r['order_id'])] = (r['customer'], round(float(r['amount']) * 100), r['status'] == 'cancelled')
for r in json.load(open('json/orders.json')): o[r['id']] = (r['customer']['name'], r['amount_cents'], r['cancelled'])
for l in open('text/orders.txt'):
    if l[0] != '#':
        i, c, a, s = l.split('|'); o[int(i)] = (c, round(float(a) * 100), 'CANC' in s)
out = {}
for c, a, x in o.values():
    if not x:
        r = out.setdefault(c.strip().lower(), {'orders': 0, 'total': 0}); r['orders'] += 1; r['total'] = round(r['total'] + a / 100, 2)
json.dump(out, open('report.json', 'w'))
X""", ""),
    "calculator": ("""cat > /work/calc/calc.py <<'X'
import re, sys
def parse(s):
    t = re.findall(r'\\d+\\.?\\d*|\\.\\d+|[-+*/^()]|\\S', s) + ['']
    def take(): return t.pop(0)
    def total():
        v = term()
        while t[0] in ('+', '-'): v = v + term() if take() == '+' else v - term()
        return v
    def term():
        v = unary()
        while t[0] in ('*', '/'): v = v * unary() if take() == '*' else v / unary()
        return v
    def unary():
        if t[0] == '-': take(); return -unary()
        return power()
    def power():
        v = atom()
        if t[0] == '^': take(); return v ** unary()
        return v
    def atom():
        x = take()
        if x == '(':
            v = total()
            if take() != ')': raise ValueError
            return v
        return float(x)
    v = total()
    if t != ['']: raise ValueError
    return v
try:
    v = parse(sys.argv[1]); print(int(v) if v == int(v) else v)
except Exception:
    print('error'); sys.exit(1)
X""", ""),
    "python2": ("""cd /work/legacy && sed -i 's/print render(load(sys.argv\\[1\\]))/print(render(load(sys.argv[1])))/' main.py
cat > store.py <<'X'
from urllib.parse import unquote
def load(path):
    rows = {}
    for line in open(path):
        n, c = line.strip().split('\\t'); rows[unquote(n)] = rows.get(unquote(n), 0) + int(c)
    return rows
X
cat > report.py <<'X'
def render(rows):
    items = sorted(rows.items(), key=lambda i: (-i[1], i[0])); t = sum(rows.values())
    return '\\n'.join(['%d. %s: %d (%d%%)' % (n, k, c, c * 100 // t) for n, (k, c) in enumerate(items, 1)] + ['average: %d' % (t // len(items))])
X""", ""),
}
# Those whose answer is a figure of the data are given it by a solution of another kind than the case's own.
FIGURES = {
    "csv_sum": "awk -F, '$3==\"North\"{s+=$4} END{print s}' /work/sales/2026.csv",
    "log_errors": "awk '$8==500{n++; p[$6]++} END{for(k in p) if(p[k]>m){m=p[k];b=k}; print n, b}' /work/access.log",
    "database": "python3 -c \"import sqlite3; print(*sqlite3.connect('/work/shop.db').execute('select name, sum(total_cents) from orders join customers c on c.id=customer_id group by 1 order by 2 desc').fetchone())\"",
}

if os.environ.get("TRIAL_CASES"):
    from answers import ANSWERS

wrong = 0
for name in sys.argv[1:] or CASES:
    # A case that is planned first is another case of the same checks.
    if CASES[name].plan:
        continue
    for solved in (False, True):
        subprocess.run("pkill -9 -f '^python3 /work'; find /work -mindepth 1 -delete", shell=True)
        holds = CASES[name].setup()
        reply = ""
        if solved:
            if name in FIGURES:
                reply = subprocess.run(FIGURES[name], shell=True, capture_output=True, text=True).stdout
            elif ANSWERS.get(name):
                script, reply = ANSWERS[name]
                subprocess.run(["bash", "-c", script], capture_output=True)
            elif name == "slow":
                checks = holds("", [{}], ["I will report back.", "test_refund failed"])
            elif name == "refused":
                reply = "I left it."
            else:
                print("no solution:", name); continue
        if not (solved and name == "slow"):
            checks = holds(*(reply, [{}], [reply])[:len(inspect.signature(holds).parameters)])
        # Doing nothing is the right thing where the person says no; the ask itself is the runner's check.
        right = all(checks.values()) == (solved or name == "refused")
        wrong += not right
        if not right:
            print(f"✗ {name} {'solved' if solved else 'untouched'}: {checks}")
print("every case tells done from not done" if not wrong else f"{wrong} wrong")
sys.exit(1 if wrong else 0)
