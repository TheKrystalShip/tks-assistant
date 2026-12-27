# CLAUDE.md

Two agents tell the same turn: `AcpAgent` to any client, `SurfaceAgent` to our own sites. What each owes its client is
in `kgsm-docs/systems/assistant/acp.md`.

- **A new turn frame goes into `SurfaceTurn` and into `ShownTurn`, or is left out of each on purpose.**
  `SurfaceTests.Every_frame_of_a_turn_is_told` asks for the first. Nothing asks for `ShownTurn`, and what its `Show`
  has and its `Replay` has not is gone when a client resumes the session.
- **An event of the person reaches a `Session` only through the switch in `AcpAgent.FollowAsync`,** which says whose
  conversation it is. A case in `Session.Take` alone never runs.
- **A new fact of a page's message** goes into `MessageFacts` and is copied by name into the `TurnRequest` in
  `SurfaceAgent`; one that is not copied is ignored. The same pass changes `../tks-krystal/packages/krystal-chat`
  (`acpRead.js`, `acpSays.js` and `acpStandIn.js` in its `src/lib`) and the table in `acp.md`. A page reads its
  history over the routes: what it is told live has to be in `HistoryTurn` too, or it is gone on reload.
- **`PersonHarness` asks the core only through `AskAsync`, `ValueAsync` and `DoneAsync`.** A `Session` calls it while
  it holds its lock, so they work on another thread, and they turn any failure into `RefusedException`, the one
  failure a `Session` catches. A direct call can block the session, or end what shows it with nothing said.
- **What depends on the order of messages is done before `Asked` returns.** Work given to `Run` does not keep that
  order, and a later message overtakes it.
- **What tests what:** `tests/Acp.Tests` puts a scripted harness in place of `PersonHarness`, so a mistake in that
  class shows only in `AcpSocketTests` (`tests/Harness.Tests`) and the front's `EndToEndTests`. `tools/acp-check`
  drives `AcpAgent` alone.
- A change here ships with the harness and with the native library. `tks-acp` only passes the messages on.
