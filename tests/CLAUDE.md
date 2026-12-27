# CLAUDE.md

- **The sample agents are fixtures of more than their own tests.** `Agent.Mcp.Sample` is the agent of `Harness.Tests`
  and of `tools/suite/sample`. `Agent.Mcp.Core.Sample` is the program that `Harness.Tests`, `tools/standalone-check`,
  `tools/acp-check` and `tools/shell-trial` start. A tool renamed or a result reworded there breaks scripts that
  `dotnet test` does not run.
- **A test project that runs the harness's or the front's code sets `InvariantGlobalization`,** as the published
  programs do. Without it, code that depends on culture data passes here and fails there.
