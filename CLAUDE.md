# CLAUDE.md

`tks-assistant` is the assistant harness (`src/Harness`, its core `src/Harness.Core`, `src/Harness.Outside` for another
company's agent in place of the model, and `src/Harness.Native` for an app's own process), its model library (`src/Llm`), the agent packages a product serves its agent with
(`src/Agent.Mcp.Core`, `src/Agent.Mcp`, `src/Agent.Contracts`), the front (`src/Front`), the program an ACP client starts (`src/Acp`), the behavioural suite's runner (`tools/suite`) and
the model server's deploy (`deploy/model-server`). Canon: `../kgsm-docs/systems/assistant/` and the contracts it names.
This repo's own docs: `README.md`, `docs/harness-protocol.md`, `docs/wire-contract.md`. The workspace rules in
`../CLAUDE.md` bind this repo.

## Before changing what the model reads

Read `../kgsm-docs/systems/assistant/working-with-the-model.md` first. Every change to the base prompt, the tools, a
tool's result, the skills, the reply checks or the loop's mechanisms follows it:

- The model's publisher is the authority on how it is run: for Gemma, load the skill `gemma-dev` (`gemma-trainer` for
  fine-tuning) and read `https://gemma.ai/get-started/best-practices.md` before changing sampling, prompts or pictures.
- Judge the outcome, not the route: suite cases assert what the person gets, never which tools or skills led there.
- Guards stay; a guide that steers the route is kept only while outcomes are measurably worse without it.
- Facts go in the tool results and descriptions the model reads at the step that needs them.
- Tools take the shape of standard tools the model already knows.
- A request extends the one before it: nothing above the newest message changes mid-conversation
  (`../kgsm-docs/decisions/0152-a-conversations-requests-extend-each-other.md`).
- Measure on the behavioural suites, one run per configuration; read the raw prompt and response of a failure.

## Commands

```bash
dotnet build tks-assistant.slnx                       # 0 warnings expected
dotnet test  tks-assistant.slnx                       # hermetic
dotnet publish src/Harness/TheKrystalShip.Harness.csproj -c Release -r linux-x64   # zero IL/ILC warnings
./deploy/harness/deploy.sh                            # the harness on this host; deploy/front and deploy/model-server alike
(cd page && npm run build && npm run lint && npm run lint:css)   # the chat page a local front serves
tools/standalone-check/check.sh                       # the assistant standalone, end to end, on this machine
tools/suite/alone.sh tools/acp-check/check.sh         # the Agent Client Protocol's test kit against tks-acp
tools/box-check/check.sh                              # the box: its wall, and blueprints that work or fail as they should
tools/shell-trial/run.sh                              # the shell tried by the live model, in a container
```

The behavioural suites run from each product's repository (`kgsm-assistant/tests/KgsmAssistant.Suite/suite.sh`,
`moviebot/tests/MovieBot.Assistant.Suite/suite.sh`, `tks-galley/api/tests/Galley.Api.Suite/suite.sh`) against this
checkout, or another one named by `TKS_ASSISTANT_DIR`; `--filter <text>` runs the cases whose id or group holds it.

## Versions and tags

Each package carries its own `<Version>` and its own tag prefix (`harness-v`, `harness-native-v`, `front-v`, `llm-v`,
`agent-v`, `agent-contracts-v`, `agent-mcp-core-v`, `agent-mcp-v`, `agent-mcp-testing-v`, `model-server-v`, `acp-v`). A pushed `v*`, `harness-v*` or `model-server-v*` tag starts the
release workflow, and a `harness-native-v*` tag the one that publishes the library Pocket downloads, so tags stay local until a push is asked for. The release of the harness and of the model server
also needs `pkgver` in `packaging/harness/PKGBUILD` or `packaging/model-server/PKGBUILD` moved to the tag's version; it refuses any other. The `CHANGELOG.md` entry names every package bumped.

## Rules by folder

A folder with rules of its own has a CLAUDE.md: read it before editing there, and when another file points to it.

- `src/Agent.Contracts`: a new frame, refusal code or agent setting, and what each reaches. `src/Agent.Mcp.Core`,
  `src/Agent.Mcp.Generator`: a new tool setting, and which packages move together. `src/Shared`: files compiled into
  several projects.
- `src/Harness.Core`: what the core's folders share (words read back, a new base tool, erasing, wiring), with `Shell/`
  and `Acp/`. `src/Harness`: routes, MCP connections, sweeps and the base prompts. `src/Harness.Native`: the interface
  to Pocket. `src/Harness.Outside`: a vendor's agent, and what holds for all of them. `src/Front`: what fails only in a browser or behind nginx.
- `src/Llm`: stored records and replay, with `Conversation/`, `Backends/` and `Profiles/`. `src/Agent`: memory words,
  reply checks. `src/Discord.Voice`: what its hosts owe it.
- `deploy`, `tools`, `tests`, `tests/Harness.Tests`, `tests/Llm.Tests`.
