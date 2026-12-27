# CLAUDE.md

- **The words of the memory tools' results are a stored format.** Forgetting an entry finds the old turns that showed
  it by their text: `(key <key>)` and `Already saved: ` in `Memory/MemoryTools.cs`, and `"key":"<key>"` in the JSON of
  `MemoryCard`. The readers are `TurnFacts` and `ForgottenEntry` in `src/Harness.Core`. With other words, another
  property name or indentation, a forgotten entry stays readable in every conversation stored before, with no error. A
  new form keeps the old one recognised.
- **A reply check is three edits:** the check here, with its name in `ReplyChecks`; its place in
  `ProfileReplyReview.Checks`, whose order decides which fault answers first; and its row in `HookBook.Own`
  (`src/Harness.Core/Hooks`). Without the row it runs in every turn, and no operator sees it or can switch it off.
- **The words of `SkillTools`** are read back by `SkillText` (`src/Llm/Context`), and whole results by
  `SkillTools.LoadedIn` over earlier turns: after a rewording, a skill loaded before counts as not loaded.
