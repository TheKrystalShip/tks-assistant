#!/usr/bin/env bash
# Builds the measurement and runs one of its commands (README.md): tools/summary-check/run.sh <command> [arguments]
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
dotnet build "$here/SummaryCheck.csproj" -c Release --nologo -v quiet -clp:NoSummary >&2
exec dotnet "$here/bin/Release/net10.0/summary-check.dll" "$@"
