# CLAUDE.md

The other side of this library is `../tks-pocket`. Nothing built here sees a mistake between the two.

- **The structs of functions are a binary interface with no version** (`EngineFunctions`, `EmbedderFunctions`,
  `ReaderFunctions`, `FilesFunctions`, `DirectoryFunctions`). The app declares each again by hand in
  `../tks-pocket/core/harness/src/main/cpp/harness_bridge.c`. A member added, moved or removed on one side calls the
  wrong function in the app's process. Change both, and the typedefs in `docs/native-interface.md`, in one pass with
  Pocket's pin. A function that an older app may lack comes as an export of its own (`tks_harness_set_*`).
- **A new method** is a case in `NativeCalls.Dispatch`, its records and their `[JsonSerializable]` lines in
  `NativeWire.cs`, a row in `docs/native-interface.md`, and Pocket's Kotlin.
- **A service that `Dispatch` reaches through a static** (`ToolSwitches`, `Hooks`, `Voice`) is assigned in
  `NativeApi.Open`. The tests assign theirs themselves, so forgetting it there passes them all and fails on the phone
  alone. `Open` runs again with new settings and builds everything anew: keep nothing of the harness before.
- **The settings a phone has otherwise are in `NativeCalls.Build`.** A new option of the harness whose default suits a
  server with several slots needs its line there, or it runs on the phone's one engine and its battery.
- **No hosted service runs here.** What `src/Harness` does on a timer, the app asks for by a method when it is idle.
