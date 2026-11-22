#!/usr/bin/env bash
# Builds the harness for an Android app's own process: libtksharness.so (src/Harness.Native, ahead of time
# for linux-bionic-arm64) and the SQLite library its conversation store opens, into
# artifacts/android/arm64-v8a/. An app takes both as its own native libraries (docs/native-interface.md).
#
#   scripts/build-android.sh [--out DIR]
#
# Needs the .NET SDK and an Android NDK: ANDROID_NDK_ROOT, or the newest NDK under ANDROID_HOME
# (default ~/Android/Sdk). SQLite is SQLitePCLRaw's own Android build, at the version the harness's
# managed binding takes, checked against its hash.
set -euo pipefail

cd "$(dirname "$0")/.."
out=artifacts/android/arm64-v8a
while [[ $# -gt 0 ]]; do
  case "$1" in
    --out) out=$2; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

SQLITE_VERSION=2.1.13
SQLITE_SHA512=f798c1922298a4639526a0e016012023b0ee4a573b0144ab1841fd9b9142cd477c4811bb6e7bf2e5c9dd080f755a522b75a566eaa5b81109ced8aef4278fc701

ndk=${ANDROID_NDK_ROOT:-}
if [[ -z $ndk ]]; then
  ndk=$(ls -d "${ANDROID_HOME:-$HOME/Android/Sdk}"/ndk/* 2>/dev/null | sort -V | tail -1 || true)
fi
[[ -n $ndk && -d $ndk/toolchains/llvm/prebuilt/linux-x86_64/bin ]] || {
  echo "no Android NDK: set ANDROID_NDK_ROOT, or install one with sdkmanager \"ndk;<version>\"" >&2
  exit 1
}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The NDK's clang links the native library.
PATH="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin:$PATH" dotnet publish src/Harness.Native/TheKrystalShip.Harness.Native.csproj \
  -c Release -r linux-bionic-arm64 -p:DisableUnsupportedError=true -p:PublishAotUsingRuntimePack=true \
  -o "$work/publish" --nologo

package=sqlitepclraw.lib.e_sqlite3.android
curl -sfL -o "$work/sqlite.nupkg" "https://api.nuget.org/v3-flatcontainer/$package/$SQLITE_VERSION/$package.$SQLITE_VERSION.nupkg"
echo "$SQLITE_SHA512  $work/sqlite.nupkg" | sha512sum --check --quiet
unzip -q -o "$work/sqlite.nupkg" 'lib/*' -d "$work/sqlite"
chmod -R u+rwX "$work/sqlite"
unzip -q -o "$work"/sqlite/lib/*/SQLitePCLRaw.lib.e_sqlite3.android.aar 'jni/arm64-v8a/libe_sqlite3.so' -d "$work/sqlite"

mkdir -p "$out"
install -m 0644 "$work/publish/libtksharness.so" "$out/libtksharness.so"
install -m 0644 "$work/sqlite/jni/arm64-v8a/libe_sqlite3.so" "$out/libe_sqlite3.so"
ls -l "$out"
