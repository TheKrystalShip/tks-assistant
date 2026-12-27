# CLAUDE.md

Each tool's README says what it measures and how it is run. Here is what ties them to the rest.

- **A tool that asks this host's model server runs through `suite/alone.sh`,** `shell-trial/run.sh` and
  `standalone-check/check.sh` too, though they do not say so. The live harness lends the card and stops the model
  server under a run, and takes a slot beside it. `suite/elsewhere.sh` uses another computer's card and leaves this
  one alone.
- **`suite/elsewhere.sh` holds a copy of the live model server's configuration:** the model files, the picture's
  tokens, the slots, the context and the flags. Change it with `deploy/model-server`, or a run there measures another
  configuration and says nothing.
- **Some tools hold a copy of the harness's words** and go on measuring the old ones: `outside-text` (the tools, the forms of a result; its base prompt and
  the sentence after a report are read from the source), `photo-check/models.py` and
  `score.py` (`MemoryReading`), `long-past/prepare.py` (`ConversationTitle`, `PastIndex`), `past-search/Starting.cs`
  (the tools' descriptions and the memory block), `summary-check/Program.cs` (the line of a cleared result), and the
  sampling values in the Python tools (`ModelFamilies`). `forget-wish`, `memory-change` and part of `photo-check` read
  the source and fail loudly.
- **`past-search`, `long-past` and `voice-harness` are not in `tks-assistant.slnx`,** so the solution's build does not
  compile them. Build them by hand after changing `src/Discord.Voice`, or the version of `TheKrystalShip.Embedding`,
  which the first two pin themselves.

## The suite's runner (`suite/`)

- **It reads the harness's frames with types of its own** (`SuiteJsonContext.cs`), and a field it does not find is
  null. A field renamed in `src/Agent.Contracts` compiles, and cases then fail as if the model had chosen wrong, or
  pass a check that sees nothing. `tests/Suite.Tests/Recorded.cs` writes frames by hand and stays green. Rename in all
  three.
- **The products build this runner from the checkout beside theirs** (their `suite.sh`, `TKS_ASSISTANT_DIR`), so a
  change here is live for all of them at once, with no version between.
- **A setting for the harness under test goes on its command line,** not into added configuration, which arrives after
  `HarnessHost.Build` has chosen its services.
- **`rate.sh` reads only the case files directly in `cases/`,** as strict JSON. For a suite with its cases in
  subfolders it prints nothing and exits 0.

## The shell's trial (`shell-trial/`)

- **A new case in `cases.py` needs its solution in `selfcheck.py`.** Without one `--check` prints `no solution` and
  still exits 0.
- `../tks-code` runs these scripts with cases of its own, so the form of `Case` and of the solutions is its contract
  too.
