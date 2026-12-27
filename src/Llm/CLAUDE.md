# CLAUDE.md

What a turn writes is read again years later by newer code, and the next request must begin with the bytes of the
last. Most mistakes here show in neither the build nor the turn at hand.

`Conversation/`, `Backends/` and `Profiles/` have a CLAUDE.md of their own.

## What is stored

- **A stored record only gains optional members.** `ConversationTurnRecord`, `RecordedToolCall`, `TurnStep`,
  `TurnResult` and the payloads of `StoreJsonContext` are the JSON of the rows. A new `required` member makes every
  stored turn throw as it is read. A renamed one reads as absent, and SQL names members as text (`'$.outcome'`,
  `'$.turnKey'`, `'$.usage.usedTokens'`), here, in `src/Harness.Core/Holdings/HoldingsStore.cs` and in
  `tools/record-web-search.sh`, so lists, figures and erasing go wrong with no error.
- **A turn's record is built twice in `LlmAgent`:** `TurnLog.Head()` as its first step is written, and
  `PersistTurnAsync` at its end. What is known at the start is set in both. In the end alone, it is missing from every
  turn a crash or a restart cut off, and from its resume.
- **A turn that did not fit is known by its error's exact words.** `ModelContextProjection.Unread` compares the
  recorded error with `ContextExceededException.UserMessage` and `MessageTooLong`, and replays only the start of such
  a message. After a rewording, the turns recorded before replay whole and their conversation never fits again. A new
  wording keeps the old one recognised.
- **`AgentTurn.Ephemeral` promises that nothing is written,** and each place that writes keeps it with a check of its
  own. The memory review runs this way on the person's own conversation: a new write in the loop without the check
  puts the harness's questions into it.

## What replays

- **A sentence the model must read the same way next turn is in the record and in `ModelContextProjection`.** What is
  appended to `working` alone (a hook's note, `MaxStepsNote`, a tool's pictures) is gone from the next turn. What is
  put beside the message only in the live path makes the next request differ from there on, and the server reads the
  conversation again: slower, with no error.
- **A call id is not unique in a conversation.** Numbering goes on from the calls still replayed and starts again once
  a checkpoint has folded them. Look one up as `ResultsMount` does, newest first, or within one turn's key; a
  dictionary over a history gives the wrong result.
- **A tool message is shortened with `LlmMessage.Shortened`** and never by `with { Content = ... }`. It sets
  `WholeLength`, from which the fitter writes down what it took out, LiteRT-LM's client sees that it holds a longer
  text, and the host learns that a skill is gone.
- **`SkillText.In` knows a skill's text by words other projects write:** `\n<tool name=` from `DeferredTools`
  (`src/Harness.Core/Tools`), and `Error:`, `Skill '` and `File '` from `SkillTools` (`src/Agent/Skills`). Other words
  there, and a loaded skill counts as gone or a failure as a skill.

## The loop

- **A field added to `ToolOutput` reaches nothing by itself.** `DispatchRoundAsync` copies it into the private
  `ToolExecution`, and the loop from there into `RecordedToolCall` and the event. A field left out at either copy is
  dropped with no error.
- **A short request of the harness's own sets `Think = false` and `WithoutThinking = true`.** LiteRT-LM reads the
  second alone. With the first alone, the phone reasons away the few tokens the request may write; llama.cpp and the
  tests show nothing of it.
- **`SQLitePCLRaw.bundle_e_sqlite3` moves together with** its pin in `src/Front` and `SQLITE_VERSION`, with its hash,
  in `scripts/build-android.sh`. Otherwise an app ships a native SQLite older than its binding.
- **`TestConversationStore` is a second implementation of the store's rules.** A loop test that passes on it says
  nothing about the SQL.
