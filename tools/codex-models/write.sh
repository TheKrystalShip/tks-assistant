#!/usr/bin/env bash
# Writes src/Harness.Outside/Vendors/codex-models.json, the catalogue of models Codex runs with here: write.sh <codex>
# It is the one that release of Codex carries, with every tool a model would be given of its own taken out. Run it for another release, then record what that one
# sends its model (src/Harness.Outside/CLAUDE.md) before it is offered to anybody.
set -euo pipefail
codex="$(realpath "${1:?the codex program}")"; to="$(cd "$(dirname "$0")/../.." && pwd)/src/Harness.Outside/Vendors/codex-models.json"
home="$(mktemp -d)"; trap 'rm -rf "$home"' EXIT
CODEX_HOME="$home" "$codex" debug models 2>/dev/null | python3 -c '
import json, sys
models = [m for m in json.load(sys.stdin)["models"] if m["visibility"] == "list"]
for m in models:
    m.update(tool_mode=None, apply_patch_tool_type=None, shell_type="disabled", experimental_supported_tools=[], supports_search_tool=False, multi_agent_version=None,
             base_instructions="Do what the developer instructions say.", model_messages=None, availability_nux=None, upgrade=None,
             include_skills_usage_instructions=False, include_apps_usage_instructions=False, include_plugin_usage_instructions=False)
json.dump({"models": models}, sys.stdout, separators=(",", ":"))
print()' >"$to.new"
mv "$to.new" "$to"
"$codex" --version 2>/dev/null; wc -c <"$to"
