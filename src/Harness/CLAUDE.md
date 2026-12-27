# CLAUDE.md

The transport over `src/Harness.Core`: routes, the agents' MCP connections, the daemons' clients and everything that
runs on a timer.

## A new route

1. A path that acts for no agent is named in `AgentScope.InvokeAsync`, or it answers `400 agent-unknown`.
2. **A route of the operators' stands in a group with an `OperatorsOnlyAsync` filter,** as the tool switches, the
   hooks and the knowledge do. Without it, whatever reaches the socket may do it, and nothing shows that.
3. A refusal is a `HarnessError` answered with `HarnessEndpoints.Refusal`. A new code:
   `src/Agent.Contracts/CLAUDE.md`.
4. `docs/harness-openapi.json` is generated again (`README.md`, "The harness"), and `docs/harness-protocol.md` has it
   in its table.
5. The front serves a page only the routes it lists itself (`src/Front/Relay`), and an app reaches the same thing only
   by a method of `src/Harness.Native`.

## Agents over MCP (`Assistant/`)

- **What a server says is copied field by field:** its settings in `AgentDefinitions.ReadAsync`, a result's `_meta` in
  `McpAgentTools.Read`. A field that is not copied there is lost with no error. The whole way:
  `src/Agent.Mcp.Core/CLAUDE.md`.
- **Everything sent to an agent's server goes through `AgentLink.RunAsync` with a `CallScope`.** One connection serves
  every person, and the headers are found through that scope. The client used directly works over stdio and throws
  over HTTP, so a test with the stdio sample passes and a product's agent fails.
- **Products run older versions of `Agent.Mcp`.** A request added to the read of a definition is made only where the
  server advertises the capability, as for skills and events, and a setting that is absent means "as before".
  Otherwise every product that has not moved its pin loses its definition. `AgentMcpExtensions.Admit` also has to let
  the new method through for the assistant's own token.

## Background work

- **A sweep takes an interval of zero as "off",** and `HarnessFixture` (`tests/Harness.Tests`) sets it so. A new one
  without that line runs beside every test in real time.
- **One that asks the model** looks at `IBackendPresence` and waits for idle slots first, and warms the agent's prompt
  when it is done, since it took its slot (`KnowledgeSweep`, `MemoryReadingSweep`).
- An app runs none of these. What it needs too becomes a method of `src/Harness.Native`.

## The base prompts (`prompts/`)

- **Everything in that folder ships:** the csproj publishes `prompts/**`, and `scripts/build-android.sh` packs its
  `*.md`. Keep notes out of it.
- **Each file is one exact model's.** `base.gemma4-e2b.md` is read on the phone alone: Pocket's suite judges it, and a
  change reaches a phone only with a `harness-native-v*` archive and Pocket's pin. The products' suites see nothing of
  it.
- **Words about the memory stand between `<!-- memory -->` and `<!-- /memory -->`** (`MemoryMarks`). Outside the
  marks, an agent without a memory is told of tools it does not have. A mark that is not closed goes to the model as
  text.
- **A change re-records its golden in the same commit:** `tests/Harness.Tests/CLAUDE.md`. `BasePromptFileTests` holds
  a prompt to phrases and forbids dates and longer numbers.
- **A prompt is composed once for each profile and kept,** so editing the deployed file changes nothing until the
  service restarts, and the next deploy replaces it.
