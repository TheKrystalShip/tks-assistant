# CLAUDE.md

The generator is packed inside `TheKrystalShip.Agent.Mcp.Core` and has no version of its own: a change here bumps that
package. It reads attributes by name and enums by position, so it does not notice a property or a member it was not
told of. The steps for one, and which packages move with it: `src/Agent.Mcp.Core/CLAUDE.md`. `ReservedToolNames.cs` is
compiled in from `src/Agent.Contracts`.
