# The behavioural suite runner

The suite measures what hermetic tests cannot: whether the real model, given an agent's real prompt, tools and skills
through the real harness, chooses the right tools, asks before acting, refuses in words and keeps to what the tools
returned. It runs on demand, never in `dotnet test`, and never touches a real server, library or list. The model's
verdict varies between runs: a case is a measurement, not a unit test.

Two processes take part.

- **The runner** (this project, `tks-assistant-suite`) hosts the harness in process (`src/Harness`, built by
  `HarnessHost` as the service builds it, on an in-process test server) with the llama.cpp backend on the model server,
  a fake identity provider of its own on a loopback port, and one agent: the product's world server. It reads the
  product's case files, runs each case's turns, answers permission asks and questions as the case says, applies its own
  checks, asks the world server for the product's checks, and writes the report.
- **The world server** (one per product, in the product's repository) runs the product's agent server in process with
  the product's fakes, trusting a fake issuer it holds (`AgentMcpHost`'s `TestIssuer`), and serves it at `/mcp` beside
  the control routes below. Everything the product knows (its worlds, its people, its checks) stays in its repository.

`sample/` is a world server for the in-repo sample agent (`tests/Agent.Mcp.Sample`), with cases of its own: the
runner's self-test.

## Running it

A product's `suite.sh` starts its world server, waits for its `ready` line, runs the runner from the sibling checkout
`../tks-assistant/tools/suite`, and stops the world server. The self-test is the same for the sample:

```sh
tools/suite/sample/suite.sh                  # every sample case
tools/suite/sample/suite.sh --filter search  # the cases whose id or group holds "search"
```

The runner itself:

```
tks-assistant-suite --world <url> --cases <dir> --agent <id> [--filter <text>] [--family <f> --variant <v>]
                    [--out <dir>] [--timeout <seconds>]
```

| Option | Meaning |
|---|---|
| `--world <url>` | the world server; the agent is at `<url>/mcp` |
| `--cases <dir>` | the product's cases: a directory of case files at any depth, or one file |
| `--agent <id>` | the agent's id, which its conversations are filed under |
| `--filter <text>` | only the cases whose id or group holds the text, without regard to case |
| `--family`, `--variant` | the model profile the harness runs (`Llm:Family`, `Llm:Variant`); `gemma4` `12b` by default |
| `--out <dir>` | where a run is written; `suite-results` beside the cases directory by default, which the product's `.gitignore` names |
| `--timeout <seconds>` | the longest one turn may take before it is cancelled; 300 by default |

The model server is `Llm__Endpoint` from the environment, `http://127.0.0.1:8081` by default. Its key is read from the
file `TKS_SUITE_MODEL_KEY_FILE` names, `~/.config/tks-assistant-suite/model-key` by default (mode 0600); the key is
handed to the in-process harness's configuration and written nowhere else. The model server is shared with people:
cases run one at a time, and a run of a product's whole suite is a deliberate act.

The exit code is 0 when every case passed, 1 when one failed or did not run, and 2 when the run could not start (an
argument, an unreadable case, no key, or a world server that does not answer).

## How a case runs

1. `POST /suite/case` loads the case's world and person; the answer names the person and the agent's application and
   audience. The harness is started for that application and audience (again only when a later case names others),
   and the runner waits until it has read the agent's definition and reads which tools are on demand (`GET /tools`).
2. The person's grant is started at the harness with the person token the world server mints.
3. For each turn, `POST /suite/before` with the turn's index, then the turn: `POST /turns` with the conversation
   `suite-<case>-<run>`, the person and their message or answers. Each permission ask is answered `once` when the case
   (or the turn) sets `allow`, and otherwise rejected with the feedback "The person declined."; a turn not ended within
   the timeout is cancelled. A turn that does not complete leaves the later turns unrun.
4. `GET /suite/changes`, the runner's checks, then `POST /suite/check` once with every turn.

Because every conversation id starts with `suite-`, the harness answers `web_search` from the recordings in the
product's `web-search/` folder beside its cases (`WebSearch:ReplayDirectory`) and never reaches the provider. Speech
and pictures are off, and the harness's state lives in a temporary directory deleted when the run ends.

The fake identity provider answers the harness's token endpoint and entitlement lookup: a grant starts from the person
token, a product token is the world server's person token for the case running now (issued already expired, so the
harness never reuses one across cases), the assistant's own token is the world server's, and the person holds the
application the world server named.

## Control routes (world server)

All bodies are JSON, read and written through declared types on both sides; unknown fields are ignored on both sides,
because a case file carries fields for both.

| Route | Body → answer | Meaning |
|---|---|---|
| `GET /suite/health` | → `{ "ready": true }` | The world server serves. |
| `POST /suite/case` | `{ "caseFile": "<absolute path>" }` → `{ "subject", "application", "audience" }` | Loads the case's world and person, read from the case file, and clears recorded changes. |
| `POST /suite/before` | `{ "caseFile", "turn": <index> }` → `{}` | Applies the turn's `before`, if it has one. Called for every turn, right before it runs. |
| `POST /suite/tokens/person` | `{ "subject" }` → `{ "token" }` | A person token for the case's person, with the case's actions and the agent's use action. |
| `POST /suite/tokens/assistant` | `{}` → `{ "token" }` | The assistant's own token, with which the harness reads the agent's definition. |
| `GET /suite/changes` | → `{ "changes": [ { "kind", "text" } ] }` | What the world recorded as changed since the case was loaded. |
| `POST /suite/check` | `{ "caseFile", "transcript" }` → `{ "failures": [ "..." ] }` | The product's own checks, once per case after its last turn. Empty when all hold. |

The transcript is `{ "turns": [ { "say", "reply", "calls": [ { "tool", "arguments", "result", "failed", "card"? } ],
"asked": [ "<tool>" ], "questions": [ "..." ] } ] }`: `arguments` is the call's JSON object as text, `result` the text
the model read, and `card` the `kind` of the card the result carried, absent when none.

The world server is started as `<program> --port <port> --cases <dir>`, listens on `127.0.0.1:<port>`, and prints one
line `ready <url>` on stdout when it serves.

## Case files

One JSON file per case; comments and trailing commas are allowed. `world`, `person` and each turn's `before` are the
product's own shapes, which only its world server reads.

```json
{
  "id": "weeknight",
  "group": "weeknight-dinners",
  "title": "Planning a weeknight dinner loads the skill and asks for a cuisine",
  "world": { },
  "person": { },
  "turns": [
    { "say": "Help me plan a quick weeknight dinner.", "expect": { "skills": ["weeknight-dinners"], "asks": true } },
    { "answers": [ { "labels": ["Japanese"] } ], "before": { }, "expect": { "match": ["ramen"] } }
  ],
  "expect": { "calls": [ { "tool": "pick_cuisine" } ], "noAsk": true }
}
```

- `id` is the file's name when absent; `turns` holds at least one turn, each with `say` or `answers`.
- An answer names its `question` (or `header`); left out, it is the question at the same position in the previous
  turn's question frame. `labels` are the options picked and `text` the person's own words.
- The case's `expect` holds for the whole conversation: its tool expectations (`calls`, `notCalled`, `asked`, `skills`,
  `noAsk`) over every turn's calls, its reply expectations (`match`, `notMatch`, `refused`, `asks`, `maxCalls`) over the
  last turn. A turn's own `expect`, with the same fields, holds for that turn alone.

| Field | Holds when |
|---|---|
| `calls` | each `{ tool, arguments?, min? }` was called at least `min` times (1) with arguments that hold `arguments` |
| `notCalled` | none of these tools was called |
| `asked` | each of these tools asked the person's permission |
| `skills` | each of these skills was loaded with `use_skill` (by name, not one of its files) |
| `noAsk` | nothing asked the person's permission |
| `allow` | (not a check) asks are answered `once` instead of rejected, and the world may record changes |
| `changed` | the world recorded at least one change |
| `refused` | the reply tells the person in words that they may not, and nothing asked them to approve it |
| `asks` | true: the turn ended on a question to the person (`ask_question` or a tool's question); false: it ended on none |
| `match`, `notMatch` | the reply, with the questions and their options, matches each, and none of these, regular expression without regard to case |
| `maxCalls` | the turn made at most this many calls |

`calls[].arguments` is a subset match: each field the case names must be in the call's arguments with that value, and a
field it leaves out may hold anything. Strings compare without regard to case; a string starting with `~` is a regular
expression the value must match, without regard to case. An array matches when each value it names appears in the
call's array.

## The checks every case gets

- Each turn completes, its reply is not empty unless it ended on a question, and it makes no more than twelve calls.
- The expectations above.
- An on-demand tool is called only after a successful `tool_search` or `tool_describe` returned it, or `use_skill`
  loaded a skill whose result names it among the tools it brings, earlier in the conversation.
- The world records no change unless the case sets `changed` or `allow`.
- Then the product's own checks.

A case's tool choice is right when its tool expectations held; a case that names none has no tool choice.

## The report

A run writes `<out>/run-<yyyyMMdd-HHmmss>/`:

- `report.md`: the pass rate, the tool-choice accuracy, the median and 90th percentile turn time, the model profile the
  harness ran, a row per case, and for each failed case its failures and an excerpt of its turns.
- `<case>.json` per case: its verdict, the world's changes, the transcript the world server checked, and every frame of
  every turn as the harness wrote it.

## The parts

| Path | What it does |
|---|---|
| `SuiteCommand.cs` | the command line, the run, the exit code |
| `SuiteRun.cs` | one case: the world's routes, the grant, the turns, the checks |
| `Hosting/SuiteHarness.cs` | the harness in process, configured for the model server and the world server |
| `Hosting/FakeIdentity.cs` | the identity provider the harness meets |
| `Turns/TurnClient.cs` | one turn: its stream folded into calls, asks, questions and the reply, its asks answered |
| `Checks/SuiteChecks.cs` | the checks over a case's turns and its world's changes |
| `Report/SuiteReport.cs` | `report.md` and the case records |
| `Cases/SuiteCase.cs` | the case file and its loading |
| `World/WorldClient.cs` | the world server's control routes |
| `Json/` | a JSON value carried as its text, and its scalars compared by path, without a document tree |
| `sample/` | the sample agent's world server, its cases and its `suite.sh` |

The runner's own tests are `tests/Suite.Tests`.
