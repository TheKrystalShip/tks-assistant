#!/usr/bin/env bash
# The runner's self-test: starts the sample agent's world server, runs the sample's cases against it with the live model,
# and stops the world server. Arguments after the script's name go to the runner (--filter <text>, --out <dir>, ...).
#
#   tools/suite/sample/suite.sh [--filter <text>]
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
runner="$here/.."

dotnet build "$here/Agent.Mcp.Sample.Suite.csproj" -c Release --nologo -v quiet >/dev/null
dotnet build "$runner/TheKrystalShip.Assistant.Suite.csproj" -c Release --nologo -v quiet >/dev/null

coproc WORLD { exec dotnet "$here/bin/Release/net10.0/agent-mcp-sample-suite.dll" --port 0 --cases "$here/cases" 2>&1; }
world_pid=$WORLD_PID
trap 'kill "$world_pid" 2>/dev/null || true; wait "$world_pid" 2>/dev/null || true' EXIT

url=""
while IFS= read -r -t 60 line <&"${WORLD[0]}"; do
    if [[ "$line" == ready\ * ]]; then
        url="${line#ready }"
        break
    fi
    echo "$line" >&2
done
if [[ -z "$url" ]]; then
    echo "The sample's world server did not say it was ready." >&2
    exit 2
fi

# The world server's later output is drained, so it never waits on a full pipe.
exec {world_out}<&"${WORLD[0]}"
cat <&"$world_out" >/dev/null &

dotnet "$runner/bin/Release/net10.0/tks-assistant-suite.dll" --world "$url" --cases "$here/cases" --agent sample "$@"
