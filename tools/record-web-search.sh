#!/usr/bin/env bash
# Writes web search recordings (the files a suite's web_search is answered from) out of the searches a real
# conversation ran.
#
#   record-web-search.sh <plugin> <conversation-like> <out-dir>
#
# <conversation-like> is an SQL LIKE pattern on the stored conversation id (which is "<scope>:<id>"), so
# name the conversations whose searches may be kept and nothing else, e.g. '%:record-author-game-%'. Run the
# cases in a conversation whose id does not start with the replay prefix (suite-), or the harness answers
# from recordings instead of searching. Per distinct query the answer with the most results is kept, one
# <query-slug>.json each, in the shape docs/harness-protocol.md describes. Read the files before committing
# them: a recording holds public search results and nothing else.
set -euo pipefail

if [[ $# -ne 3 ]]; then
    sed -n '2,13p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
    exit 2
fi

plugin="$1"
like="$2"
out="$3"
db="${TKS_ASSISTANT_DB:-/var/lib/tks-assistant/assistant.db}"

mkdir -p "$out"

sqlite3 -cmd '.timeout 5000' "$db" \
    "select payload from conversation_entries where plugin = '${plugin//\'/\'\'}' and conversation_id like '${like//\'/\'\'}' and payload like '%web_search%'" \
    | jq -c '.tools[]? | select(.name.name == "web_search") | { q: .arguments.query, s: .summary }' \
    | jq -s '
        def results: (.s | split("\n") | .[1:-1] | join("\n") | split("\n\n")
            | map(select(length > 0) | split("\n")
                | { title: (.[0] | sub("^[0-9]+\\. "; "")),
                    url: (.[1] | sub("^ +"; "")),
                    content: ((.[2:] | join(" ")) | sub("^ +"; "")) }));
        map(select(.q != null and (.s | startswith("<search_results"))) | { query: (.q | gsub("\""; "")), results: results })
        | group_by(.query) | map(max_by(.results | length)) | .[]' -c \
    | while read -r recording; do
        slug="$(jq -r '.query | ascii_downcase | gsub("[^a-z0-9]+"; "-") | .[0:60]' <<<"$recording")"
        jq '.' <<<"$recording" >"$out/$slug.json"
        echo "recorded $out/$slug.json"
    done
