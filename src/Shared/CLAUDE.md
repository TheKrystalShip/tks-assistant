# CLAUDE.md

These files are no project. Each project that needs one compiles it in with a `Compile Include` link in its csproj.

- **A change here is a change of every project that links the file**, packages among them, whose own folders show no
  diff. Find them with `grep -rn 'Shared' src tests --include=*.csproj` and bump each one's version.
- **A project that sees another's internals does not link the same file**, or the type exists twice. The harness uses
  `PersonRefusals` out of Harness.Core and does not link it.
- **`AcpClient` and `AcpSurface` are our own programs' end of the protocol:** the front, the suites' runner and the tests. The chat's end is `krystal-chat`'s
  `assistantClient`, and Pocket's its `AcpConnection`: a change to what a surface sends or reads is made in all three.
