# CLAUDE.md

- **Settings given to `HarnessFixture` arrive after `HarnessHost.Build` has chosen its services.** `Llm:Provider`,
  `Llm:Embedding:*`, `Llm:Lending:*` and `Harness:Listen` passed that way change nothing and nothing says so. Register
  the service in `configure`, as `MemoryEmbeddingTests` does, or call `HarnessHost.Build` with arguments.
- **The fixture switches the background sweeps off by their intervals,** and a test calls the pass it wants itself. A
  new sweep gets its line there.
- **`FixedClock.Advance` moves the time and fires no timer:** `Task.Delay` and `PeriodicTimer` on it wait in real
  time. For code that waits on the clock use `FakeTimeProvider`, as `SubagentWaitTests` does.
- **`FakeScheduler` answers "ok" once its script has run out,** so a turn that asks the model more often than you
  meant still ends well. Assert the number of requests where it matters.
- **A test that reads commands gives them a disk of its own** (`SaidDisk`): what a command means depends on the
  folders that are there.

## Goldens

A change you mean to a base prompt, its composition, a profile's hash or the memory block is recorded again in the
same commit, one test at a time:

```bash
HARNESS_WRITE_GOLDENS=1 dotnet test tests/Harness.Tests --filter "FullyQualifiedName~Each_base_prompt_composes_as_it_did"
```

With the variable set, every golden test that runs writes its file and passes, so an unfiltered run hides a change you
did not mean. Read the diff. A change in `profile-hashes.txt` moves every agent to a new prompt family, and every
conversation is read again.
