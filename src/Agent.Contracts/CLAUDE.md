# CLAUDE.md

The types here are read by the harness, the front, products' servers, Pocket's Kotlin and rows written long ago. An
edit that compiles can still be lost in any of them.

## A new frame or event

The build does not tell which of these is missing, and a test only where one is named:

1. The record, named `*Frame` for a turn's and `*Event` for a person's, its name in `FrameTypes` (`HarnessWire.cs`),
   and its `[JsonSerializable]` line in `AgentContractsJsonContext`: without that line publishing it throws inside the
   turn.
2. For something the loop reports: a case in `TurnManager.FrameOf` (`src/Harness.Core/Turns`), which drops an event
   kind it does not know without a word.
3. For a person's event: a case in `HarnessFrameStream.Decode` (`src/Front/Harness`). Its default is null, so without
   one no site hears the event and nothing is logged; `HarnessFrameStreamTests` asks for it. `SurfaceStream.Project`
   takes out what a page may not see.
4. For a turn's frame: `SurfaceTurn` and `ShownTurn` (`src/Harness.Core/Acp/CLAUDE.md`).
5. `docs/harness-protocol.md`, `docs/wire-contract.md`, and `docs/harness-openapi.json` written again.

## A new refusal code

A code of `HarnessErrors` has two tables besides the documents: `HarnessEndpoints.StatusOf` (`src/Harness`), whose
default is 400, and `PersonRefusals.Of` (`src/Shared`), whose default is a 502 that throws the harness's sentence
away. The second is what a person reads, on the front's routes and over ACP. `HarnessFrameStreamTests` holds the
second to the list, and nothing holds the first.

## A setting of an agent: in the profile's hash or out of it

`PluginProfile.ContentHash` names the prompt family. What the model reads before the conversation belongs in it.
Anything else stays out, which takes two edits:

- set it to null in `ContentHash`;
- keep it in a dictionary of its own in `ProfileRegistry.Register` (`src/Harness.Core/Profiles`) with a reader, as
  `Modes` and `Beside` have. A definition whose hash is known keeps the profile object registered first, so a turn
  that reads the setting off `RegisteredProfile.Profile` gets the old value until the harness restarts.

A setting that is in the hash is nullable, and null means "as before". A plain `bool` or a list is written out for
every agent and moves each of them to a new prompt family, which reads every conversation again;
`GoldenTests.A_profile_hashes_as_it_did` catches that. The copy from the MCP wire is a further step:
`src/Agent.Mcp.Core/CLAUDE.md`.

## Rules

- **`set`, not `init`, for a member with a default of its own.** The JSON source generator gives an `init` member that
  the JSON leaves out the type's default and not the declared one, so an older peer's `true` arrives as `false`.
- **Records here are stored too.** The inbox and the turns keep `TurnRequest` and `InputSource`, notices `Notice`,
  pictures `ImageJobInfo`, a change its undo call, which never expires. A renamed member reads as absent in every row
  written before, and a renamed undo tool or argument leaves old changes that cannot be undone. `SourceShapes`
  (`src/Harness.Core/Conversations`) is how an earlier shape is still read.
- **A name added to `ReservedToolNames` ships in `TheKrystalShip.Agent.Mcp.Core` as well.** The generator inside that
  package compiles this file in. With this package alone bumped, a product with a tool of that name builds clean, and
  the harness then refuses its whole definition. Search the products for `[AgentTool("<name>"` before reserving one.
- **A doc comment on a wire type is part of `docs/harness-openapi.json`,** so rewording one fails
  `OpenApiDocumentTests` until the document is regenerated (`README.md`, "The harness").
  `../tks-pocket/scripts/harness-contract.py` writes Pocket's Kotlin types from that document, and its `--check` fails
  there until they are written again.
