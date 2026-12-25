# The behavioural suite runner

The suite measures what hermetic tests cannot: whether the real model, given an agent's real prompt, tools and skills
through the real harness, chooses the right tools, asks before acting, refuses in words and keeps to what the tools
returned. It runs on demand, never in `dotnet test`, and never touches a real server, library or list. The model's
verdict varies between runs: a case is a measurement, not a unit test.

Two processes take part.

- **The runner** (this project, `tks-assistant-suite`) hosts the harness in process (`src/Harness`, built by
  `HarnessHost` as the service builds it, on an in-process test server) with the llama.cpp backend on the model server,
  a fake header source of its own on a loopback port, and one agent: the product's world server. It reads the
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

Around a run, for any product:

```sh
tools/suite/alone.sh <command>                          # with the live assistant stopped, and started again after
TKS_SUITE_REMOTE=<ssh host> tools/suite/elsewhere.sh <command>   # on another computer's graphics card, with nothing stopped here
tools/suite/rate.sh <suite folder> <times> <text>...    # how often of so many each case whose id or group holds a text passes
```

The live assistant lends the graphics card while nobody uses it and may stop the model server under a run, so a whole run goes through
`alone.sh`. A second run waits for the first.

`elsewhere.sh` starts a model server on a Windows computer that answers ssh and holds the files `deploy/windows` puts there, reaches it through ssh alone,
and ends it with the run. It has the live server's model, flags and slots, and starts nothing while somebody else fills that card. An embedding model
named with `--embedding` is still the router's of this computer. Figures are compared between runs on the same card.

The runner itself:

```
tks-assistant-suite --world <url> --cases <dir> --agent <id> [--filter <text>] [--family <f> --variant <v>]
                    [--out <dir>] [--timeout <seconds>] [--directory <name>=<path>]...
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
| `--knowledge <file>` | the agent's knowledge, a `KnowledgeList` document, written into the harness as confirmed sections before the first case |
| `--directory <name>=<path>` | a directory added to the agent's knowledge under that name, as an operator adds one: read where it is, at `/knowledge/<name>/`; repeated for each directory |
| `--embedding <model>` | the embedding model the harness finds memory and knowledge by meaning with, on the router `TKS_SUITE_EMBEDDING_ENDPOINT` names (`http://127.0.0.1:8084` by default), reached with the runner's key of the router's own, read from the file `TKS_SUITE_EMBEDDING_KEY_FILE` names (`~/.config/tks-assistant-suite/embedding-key` by default, mode 0600); without it, by words alone |

The model server is `Llm__Endpoint` from the environment, `http://127.0.0.1:8081` by default. Its key is read from the
file `TKS_SUITE_MODEL_KEY_FILE` names, `~/.config/tks-assistant-suite/model-key` by default (mode 0600); the key is
handed to the in-process harness's configuration and written nowhere else. The model server is shared with people:
cases run one at a time, and a run of a product's whole suite is a deliberate act.

The exit code is 0 when every case passed, 1 when one failed or did not run, and 2 when the run could not start (an
argument, an unreadable case, no key, or a world server that does not answer).

## How a case runs

1. `POST /suite/case` loads the case's world and person; the answer names the person and the agent's application and
   audience. The harness is started for that product (again only when a later case names another), and the runner
   waits until it has read the agent's definition.
2. For each turn, `POST /suite/before` with the turn's index, then the turn: `POST /turns` with the conversation
   `suite-<case>-<run>`, the person and their message or answers. Each permission ask is answered `once` when the case
   (or the turn) sets `allow`, and otherwise rejected with the feedback "The person declined."; a turn not ended within
   the timeout is cancelled. A turn that does not complete leaves the later turns unrun.
3. `GET /suite/changes`, the runner's checks, then `POST /suite/check` once with every turn.

A turn with `later` opens another conversation, after what the person's memory holds has been read and embedded as the harness does when it is idle: only what was
kept reaches it.

A turn with `wake` lets time pass instead of carrying a message: the turn's `before` is applied, the harness's monitors
run once (`MonitorDriver.PassAsync`) as of the harness's clock plus every length the case's steps have let pass, and
each wake they held is followed as a turn: by its inbox input while it waits there, or by its message id once the
harness's own driver has started it. The step begins once the turn before it is over. A wake for work a tool began is one
input for the conversation, and one with nothing left to tell is counted as silent.

A turn with `reports` lets the conversation's sub-agents work to their end instead of carrying a message: each turn the
harness's own driver starts on their reports is followed as part of this turn, its asks answered as the case says, until no
sub-agent works and nothing waits in the inbox. `turns` in its `expect` is how many turns told the reports. The step fails
when no sub-agent reported, or when they work longer than a turn may take without one reporting; a sub-agent that asks the
person is not answered, so it ends there too, and the agent is halted before the next case.

`noGate` in a turn's `expect` holds when nothing sent its reply back: no stop gate (`todo`) and no reply check. A reply that
was sent back can read well and still be worse than the one before it, and only the frames tell.

The tools a run offers are the harness's, under the host's defaults of the operators' switches: `--tool <name>=on|off`
sets one (`Harness:Tools:Defaults:<name>`), and a product's `suite.sh` passes the switches its agent has live, so a run
measures what people are offered. A tool the run does not name is on, unless the environment
sets its default. A case expecting a tool the harness does not offer,
to call or to ask for, is not run: its verdict is "not offered", which the report lists apart and counts in no figure.

Because every conversation id starts with `suite-`, the harness answers `web_search` from the recordings in the
product's `web-search/` folder beside its cases (`WebSearch:ReplayDirectory`) and never reaches the provider. A recorded
result may hold the HTML served at its address (`page`), which `webfetch` of that address reads as it reads any page; any
other address is fetched from the web. Speech
and pictures are off, and the harness's state lives in a temporary directory deleted when the run ends.

The fake header source answers the harness's questions for the headers of a call: a call as the person carries the world
server's person token for the case running now, and a call that acts for nobody the world server's assistant token.
Its headers name no time they hold until, so the harness asks for every call and never reuses a token across cases.

## The contract

The world server's control routes, the case files, the checks every case gets and the report are the contract between
this runner and every product's world server: kgsm-docs `reference/assistant-behaviour-suite.md`.

## The parts

| Path | What it does |
|---|---|
| `SuiteCommand.cs` | the command line, the run, the exit code |
| `SuiteRun.cs` | one case: the world's routes, the turns, the checks |
| `Hosting/SuiteHarness.cs` | the harness in process, configured for the model server and the world server |
| `Hosting/FakeHeaderSource.cs` | the header source the harness asks for the headers of the world server's calls |
| `Turns/TurnClient.cs` | one turn: its stream folded into calls, asks, questions and the reply, its asks answered |
| `Checks/SuiteChecks.cs` | the checks over a case's turns and its world's changes |
| `Report/SuiteReport.cs` | `report.md` and the case records |
| `Cases/SuiteCase.cs` | the case file and its loading |
| `World/WorldClient.cs` | the world server's control routes |
| `Json/` | a JSON value carried as its text, and its scalars compared by path, without a document tree |
| `sample/` | the sample agent's world server, its cases and its `suite.sh` |

The runner's own tests are `tests/Suite.Tests`.
