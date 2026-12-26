#!/usr/bin/env bash
# Builds the measurement and runs one of its commands (README.md): tools/long-past/run.sh <command> [arguments]
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
dotnet build "$here/LongPast.csproj" -c Release --nologo -v quiet -clp:NoSummary >&2
LONG_PAST_DIR="$here" DOTNET_GCHeapHardLimit=0x200000000 exec dotnet "$here/bin/Release/net10.0/linux-x64/long-past.dll" "$@"
