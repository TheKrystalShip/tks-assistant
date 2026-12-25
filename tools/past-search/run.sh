#!/usr/bin/env bash
# Builds the measurement and runs one of its commands (README.md): tools/past-search/run.sh <command> [arguments]
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
dotnet build "$here/PastSearch.csproj" -c Release --nologo -v quiet -clp:NoSummary >&2
PAST_SEARCH_DIR="$here" exec dotnet "$here/bin/Release/net10.0/linux-x64/past-search.dll" "$@"
