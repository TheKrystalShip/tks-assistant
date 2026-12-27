# CLAUDE.md

The harness without a transport. Two hosts run it: `src/Harness` over HTTP, and `src/Harness.Native` inside an app.
What works in one and was never wired in the other fails with no error.

`Shell/` and `Acp/` have a CLAUDE.md of their own.

## Words that are read back

Text the model read is parsed again out of stored conversations. A rewording builds and passes the tests, which use
the same constants on both sides, and makes every turn recorded before stop counting. The new form keeps the old one
recognised, as `TurnFacts.AlreadySaved` does.

- **Forgetting and privacy** find old turns by the marks of `TurnFacts` and `RecallTool`, by
  `MemoryMatches.EntriesLead`, by the quotations of `PastQuotes`, and by words `src/Agent/Memory` writes.
  `PastTurnRecord` is searched as `"recordId":<n>,` with the comma, so a member has to follow `RecordId`. Missed, a
  forgotten entry can be read and found again.
- **The asks before the web** (`WebAsks`) read `RecallTool.ReadWhole`, `PastQuotes.TurnsIn` and the outcomes of
  `FileTools` for pictures and documents. Missed, the search goes out with nobody asked.
- **What a conversation may call** is read by `DeferredTools.DescribedIn` from `OfferedLead` and `RefusalMark`; that
  Plan only has ended, from `PlanOn` in `ConversationMode`.
- **The papers of a page** are read back from its body by the leads `PageBook` and `Doubt` write.

**A new way to show the model a saved entry or a past turn has to be known to forgetting,** or the entry is forgotten
and read again next turn: `TurnFacts.Held` and `MarksOf` take the turn out of the search, `ForgottenEntry.LeftOut` or
`MemoryMatches.Without` takes the text out of the record, and for a past turn `TurnFacts.ShownIn` and
`PastIndex.CutShown` do both.

## Text from outside

**Text enters the reminder through `TurnReminder.With` alone.** It escapes the block's closing tag in what it adds,
with `Enclosed.In`. Text put in by hand that holds the tag ends the block, and what follows reads as the harness
speaking. Every other element that quotes takes its text through `Enclosed.In` with its own name, as `DecisionsSince`
does.

**Text from outside that comes as a message of its own** (a wake, a report, an output) is followed as the person's unless a sentence after the
quote says that it is data (`SubagentTools.AsData`). `tools/outside-text` measures it: run it after changing how such text is written.

## A new base tool

A test asks for its name in `ReservedToolNames` (`src/Agent.Contracts/CLAUDE.md`). Nothing asks for the rest:

- `BaseToolCatalog.For` offers it. `BaseToolHost.Handles` and the switch in `ExecuteAsync` run it: missing from the
  first, the call goes to the agent's server; missing from the second, it is taken for a skill. `monitor` and `shell`,
  which ask the person, are run by `AgentToolDispatcher.RunCallAsync`. A tool only a skill brings in stands in
  `DeferredBaseTools.For` and `ReservedToolNames.BroughtBySkills`.
- **Its `Kind` is behaviour.** `write` and `reversible` hold the call of a voice turn the person is still speaking,
  and make the unmade-change check count it: with another kind, a true "I've saved it" is taken back. `read`, `search`
  and `fetch` make the loop guard expect the same answer twice.
- `WebAsks` takes the results of every reserved name but the web's and `shell` for the harness's own words. A tool
  that brings in text from outside is excepted there, and counted in `Quoted`, or an address a stranger's text named is
  opened, and a line of it remembered, with nobody asked.
- `AgentToolDispatcher.Reads`, for a tool that changes nothing: with another, an answer that never came says that the
  change may have been made.
- `SubagentBook.RefusalInSubagent`, when a sub-agent may not use it.
- The tables of base tools in `docs/harness-protocol.md` and `kgsm-docs/systems/assistant/harness.md`.

**A tool that may not run in some turn is refused, never left out of the list,** since another list reads the whole
conversation again. The refusal sets `ToolOutput.Refused`, or the loop guard counts it as the tool failing.

## What is kept of a person

- **`HoldingsList` says of every table what becomes of it.** The test behind it sees only the tables a harness with
  default options creates. Create a table whatever its option says, as `OutdatedLines` does, or the test does not see
  it and it has to be entered by hand.
- **What lies outside the database is erased by `LocalHarness.StopAsync`,** as the shell's files are. No test asks.
- **What can start a turn or put an input in an inbox is ended in `LocalHarness.StopTurnsAsync`.** Deleting only marks
  a conversation: a wake that comes after it is a turn there and brings it back into the person's list.
- **`@knowledge` is an owner in the memory store and no person.** A method of `LocalHarness` that takes a subject asks
  `IsPerson` first, and a sweep over the owners passes it by, or drafts are read and changed as somebody's memory.

## Wiring

- **No timer runs in the core by itself.** A job that repeats is a method here. `src/Harness` runs it in a
  `BackgroundService` and an app through a method of `src/Harness.Native`; a job wired in one never runs in the other.
- **An optional constructor parameter is not filled for a service registered by a lambda** in `HarnessCoreServices`
  (`MonitorBook`, `HookBook`, `SubagentBook`, `LocalHarness` and others). It compiles, is null in every host, and the
  feature is off. `TurnManager` is registered by its type and is filled.
- **`TurnManager.Monitors`, `.Shell` and `.Subagents` are set by those books' constructors.** Until something resolves
  the book they are null, and every use passes over a null. `MonitorBook` is resolved by the host, not by the core.
- **A conversation's key and its id are both strings.** The key (`ConversationKeys.Of`) is what the conversation
  store, the inbox's `conversation_key`, the memory review and `AgentTurn.ConversationId` take, and what
  `ListUnfinishedAsync` answers. The plain id is what events, notices, monitors, the shell and the wire take. The
  wrong one compiles and finds nothing.
- **Every "now" is the injected `TimeProvider`'s.** Suites move the clock by days and `Harness:FixedTime` stops it.
  How long something took is the system's.
- **Words of a person are compared with `Accents.Fold`,** never `string.Normalize()`: the harness carries no culture
  data, where that removes no accent and says nothing.
- **A setting that holds a key** ends in `Key`, `Token`, `Secret` or `Password` and is added in the constructor of
  `ShellSecrets`, or in an `IHarnessKeys` for a host's own. A test finds one named so; one named otherwise is printed
  by any command that shows it.

## Twice on purpose

- `Voice/SpokenIntent.cs` and `src/Discord.Voice/SpokenIntent.cs` are the same reader of a spoken yes or no, in two
  packages that do not reference each other. A word added to one goes into the other.
- The questions in `Past/ForgetWish.cs` and `Person/OutdatedLines.cs` are read out of the source by
  `tools/forget-wish` and `tools/memory-change`. Keep the signature of `Question` and `const int Tokens` as they are,
  and run the tool after changing the words. Other tools hold copies: `tools/CLAUDE.md`.
