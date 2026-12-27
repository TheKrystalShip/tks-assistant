# CLAUDE.md

This package carries the source generator (`src/Agent.Mcp.Generator`) and the skills targets (`build/`), and
`src/Agent.Mcp` is the web host over it. One change to a tool crosses the three and the harness.

## A new setting of a tool

It is copied by hand at every step. Most misses compile, and leave the default in force:

1. the property of `AgentToolAttribute` (`Tools/Declarations.cs`);
2. `ToolReader.Read` and `ToolInfo` in the generator. The attribute is read by property name, as text, with no default
   case;
3. `Emitter.Tool` in the generator;
4. `AgentToolDeclaration` and its `ToSettings()`, and `ToolSettings` (`Wire/Records.cs`);
5. `AgentDefinitions.ReadAsync` (`src/Harness/Assistant`), into `ProfileTool` (`src/Agent.Contracts`);
6. the table in `kgsm-docs/reference/assistant-mcp.md`.

A setting of the agent goes `AgentSettings` → `AgentDefinitions.ReadAsync` → `PluginProfile`, and then in or out of
the profile's hash (`src/Agent.Contracts/CLAUDE.md`).

## Rules

- **`ToolClass` and `ToolPermission` are turned into names by position**, in the arrays `Classes` and `Permissions` of
  the generator's `Emitter`, and a value past the end becomes the first one. A member added or moved without them
  makes a tool that writes one that reads, with no error. `AgentToolDeclaration.ClassName` and `Annotations` fall back
  to a read in the same way.
- **A field of a result** goes `ToolOutcome` → `ToMeta()` → `ResultMeta` → `McpAgentTools.Read`
  (`src/Harness/Assistant`) → `AgentCallResult`. `ToMeta()` first asks whether every field is absent: one left out of
  that question is lost whenever it is the only one set.
- **`Permission` and `RuleTitle` of a tool do nothing over stdio.** The web host makes rules of them
  (`AgentMcpExtensions.SettingsOf`). A stdio server writes the rules into its `AgentSettings` itself, and its `Mount`
  too: `AgentToolSet.AddAgentFiles` adds the storage tools and no mount.
- **What a version bump covers.** The generator and the targets have no version of their own: a change there bumps
  this package. A web product gets this package through `Agent.Mcp`, which names the version it was packed with, so
  bump that too unless only stdio servers need the change. `PrivateAssets="none"` on its reference is what lets the
  generator through to the product.
- **A server in this repository wires by hand what the package does for a product:** a reference to the generator as
  an analyzer and, when it has skills, an `Import` of `build/TheKrystalShip.Agent.Mcp.Core.targets`. Without the
  import the skills are neither copied nor checked, and nothing fails.

```bash
dotnet publish tests/Agent.Mcp.Core.Sample/Agent.Mcp.Core.Sample.csproj -c Release -r linux-x64   # this package ahead of time; CI does not
```
