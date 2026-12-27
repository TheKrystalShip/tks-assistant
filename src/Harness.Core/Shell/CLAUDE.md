# CLAUDE.md

What fails here fails open: a command goes unasked, or a key is shown, with no error.

## The commands that always ask

- **A new rule stands in five places:** `AlwaysAskRules` (`src/Agent.Contracts`), `AlwaysAskBook.Titles`, which is the
  list in the person's settings, `ShellBook.Gravest` (missing there it sorts first, before a disk overwritten, and
  names the ask), `docs/harness-protocol.md` §6.2, and `AlwaysAskTests`, which names the rules by hand.
- **Every name in the tables of `CommandRules` has a command in `CommandRuleEntryTests`.** A name that is removed or
  misspelt lets its command go without asking, and no other test fails. Add both together.
- **Its tests give it a disk of their own** (`SaidDisk`, or `CommandDisk.None`), never the machine's: what a command
  means depends on the folders and scripts that are there.
- **What cannot be known asks only in the command itself.** In a script on the disk it passes by, on purpose: nearly
  every script of a project would ask.
- **The characters of `BashMarks` are stored,** in the lists of downloads of each conversation (`DownloadList`). With
  other characters an earlier download is unknown, and running it asks nobody.

## Hidden values

- **Every way that text of the project reaches the model, a surface or a file goes through a `SecretSet`** taken from
  `ShellSecrets.Refresh()` just before, since the command may have written the value a moment ago. Text is cut with
  `SecretSet.Beside`, so that no mark is halved.
- **`SecretMount` gives a file's own text to a write on purpose:** a change is made against what the file holds.
- **A word added to `PlainValues` shows values that were hidden.**

## Processes

- **The operators' hooks run on `ShellProcess` too** (`src/Harness.Core/Hooks/HookScripts.cs`). A change to how it
  starts or ends a process changes them.
- **The files beside a command's output are known by their extensions.** `ShellBook.Recover` sorts them out after a
  crash, so a new one is removed there and where the others are, or it stays for good.
