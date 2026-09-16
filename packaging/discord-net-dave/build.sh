#!/usr/bin/env bash
#
# build.sh — pack Discord.Net.Dave from Discord.Net's source with the patches in this directory, and
# optionally push it to the org's GitHub Packages feed.
#
#   ./packaging/discord-net-dave/build.sh           # pack into ./out, push nothing
#   ./packaging/discord-net-dave/build.sh --push    # pack and push (a pushed version is permanent)
#
# Discord.Net.Dave is Discord.Net's binding to libdave. Released 3.20.1 hands user ids to libdave as C
# strings without a terminating NUL, so libdave reads each id on into uninitialised memory. When the
# allocation last held a longer id, a shorter one arrives with that id's trailing digits appended:
# libdave looks up keys for a user who does not exist, and every frame that person sends fails to
# decrypt while everybody else is heard. nul-terminate-user-ids.patch writes the terminator.
#
# The package keeps the id Discord.Net.Dave, because Discord.Net.WebSocket references it by name, and
# takes a version above the release it patches so it wins over the transitive 3.20.1. A consumer pins
# it explicitly beside Discord.Net. The assembly version stays the release's, which is the version
# Discord.Net.WebSocket was compiled against. When a Discord.Net release carries the fix, consumers
# pin that release and this directory goes.
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FEED="https://nuget.pkg.github.com/TheKrystalShip/index.json"

UPSTREAM_TAG="3.20.1"
UPSTREAM_COMMIT="f63bed073b08f25a856bed4a003849f7e600a405"
ASSEMBLY_VERSION="3.20.1.0"
VERSION="3.20.2-tks.1"

PUSH=0
for a in "$@"; do
    case "$a" in
        --push) PUSH=1 ;;
        *)      echo "unknown argument: $a" >&2; exit 1 ;;
    esac
done

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$UPSTREAM_TAG" https://github.com/discord-net/Discord.Net.git "$WORK/src"
actual="$(git -C "$WORK/src" rev-parse HEAD)"
[[ "$actual" == "$UPSTREAM_COMMIT" ]] || { echo "tag $UPSTREAM_TAG is $actual, expected $UPSTREAM_COMMIT" >&2; exit 1; }

for patch in "$HERE"/*.patch; do
    git -C "$WORK/src" apply --whitespace=nowarn "$patch"
done

mkdir -p "$HERE/out"
dotnet pack "$WORK/src/tools/Discord.Net.Dave/Discord.Net.Dave.csproj" -c Release --nologo -v quiet \
    -o "$HERE/out" \
    -p:Version="$VERSION" \
    -p:AssemblyVersion="$ASSEMBLY_VERSION" \
    -p:FileVersion="${VERSION%%-*}.0" \
    -p:IncludeSymbols=false

pkg="$HERE/out/Discord.Net.Dave.$VERSION.nupkg"
[[ -f "$pkg" ]] || { echo "pack produced no $pkg" >&2; exit 1; }
echo "packed $pkg"

[[ "$PUSH" -eq 1 ]] || exit 0

TOKEN="${GITHUB_TOKEN:-$(gh auth token 2>/dev/null || true)}"
[[ -n "$TOKEN" ]] || { echo "no GITHUB_TOKEN and no gh token" >&2; exit 1; }
dotnet nuget push "$pkg" --source "$FEED" --api-key "$TOKEN" --skip-duplicate
