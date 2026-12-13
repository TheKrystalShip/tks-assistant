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
| `--knowledge <file>` | the agent's knowledge, a `KnowledgeList` document, written into the harness as confirmed sections before the first case |
| `--embedding <model>` | the embedding model the harness finds memory and knowledge by meaning with, on the router `TKS_SUITE_EMBEDDING_ENDPOINT` names (`http://127.0.0.1:8084` by default), reached with the runner's key of the router's own, read from the file `TKS_SUITE_EMBEDDING_KEY_FILE` names (`~/.config/tks-assistant-suite/embedding-key` by default, mode 0600); without it, by words alone |

The model server is `Llm__Endpoint` from the environment, `http://127.0.0.1:8081` by default. Its key is read from the
file `TKS_SUITE_MODEL_KEY_FILE` names, `~/.config/tks-assistant-suite/model-key` by default (mode 0600); the key is
handed to the in-process harness's configuration and written nowhere else. The model server is shared with people:
cases run one at a time, and a run of a product's whole suite is a deliberate act.

The exit code is 0 when every case passed, 1 when one failed or did not run, and 2 when the run could not start (an
argument, an unreadable case, no key, or a world server that does not answer).

## How a case runs

1. `POST /suite/case` loads the case's world and person; the answer names the person and the agent's application and
   audience. The harness is started for that application and audience (again only when a later case names others),
   and the runner waits until it has read the agent's definition.
2. The person's grant is started at the harness with the person token the world server mints.
3. For each turn, `POST /suite/before` with the turn's index, then the turn: `POST /turns` with the conversation
   `suite-<case>-<run>`, the person and their message or answers. Each permission ask is answered `once` when the case
   (or the turn) sets `allow`, and otherwise rejected with the feedback "The person declined."; a turn not ended within
   the timeout is cancelled. A turn that does not complete leaves the later turns unrun.
4. `GET /suite/changes`, the runner's checks, then `POST /suite/check` once with every turn.

A turn with `wake` lets time pass instead of carrying a message: the turn's `before` is applied, the harness's monitors
run once (`MonitorDriver.PassAsync`) as of the harness's clock plus every length the case's steps have let pass, and
each wake they held is followed as a turn: by its inbox input while it waits there, or by its message id once the
harness's own driver has started it. A run measures the monitor with it switched on and the tools it stands in for
switched off, as host defaults in the environment: `Harness__Tools__Defaults__monitor=true`, and `=false` for each of
`cron_create`, `cron_list`, `cron_delete`, `event_subscribe`, `event_list` and `event_remove`.

Because every conversation id starts with `suite-`, the harness answers `web_search` from the recordings in the
product's `web-search/` folder beside its cases (`WebSearch:ReplayDirectory`) and never reaches the provider. Speech
and pictures are off, and the harness's state lives in a temporary directory deleted when the run ends.

The fake identity provider answers the harness's token endpoint and entitlement lookup: a grant starts from the person
token, a product token is the world server's person token for the case running now (issued already expired, so the
harness never reuses one across cases), the assistant's own token is the world server's, and the person holds the
application the world server named.

## The contract

The world server's control routes, the case files, the checks every case gets and the report are the contract between
this runner and every product's world server: kgsm-docs `reference/assistant-behaviour-suite.md`.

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
