#!/usr/bin/env bash
# Builds the harness for an Android app's own process (docs/native-interface.md): libtksharness.so
# (src/Harness.Native, ahead of time for linux-bionic-arm64), the SQLite library its conversation store
# opens and the OpenSSL its TLS uses, into artifacts/android/arm64-v8a/, and the base prompts into
# artifacts/android/prompts/. An app takes the libraries as its own native libraries and gives the harness the
# prompts' directory.
#
#   scripts/build-android.sh [--out DIR] [--prompts DIR]
#
# Needs the .NET SDK and an Android NDK: ANDROID_NDK_ROOT, or the newest NDK under ANDROID_HOME
# (default ~/Android/Sdk). SQLite is SQLitePCLRaw's own Android build, at the version the harness's
# managed binding takes; OpenSSL is built from its release with the NDK. Both are checked against their hashes.
set -euo pipefail

cd "$(dirname "$0")/.."
out=artifacts/android/arm64-v8a
prompts=artifacts/android/prompts
while [[ $# -gt 0 ]]; do
  case "$1" in
    --out) out=$2; shift 2 ;;
    --prompts) prompts=$2; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

SQLITE_VERSION=2.1.13
SQLITE_SHA512=f798c1922298a4639526a0e016012023b0ee4a573b0144ab1841fd9b9142cd477c4811bb6e7bf2e5c9dd080f755a522b75a566eaa5b81109ced8aef4278fc701
OPENSSL_VERSION=3.5.4
OPENSSL_SHA256=967311f84955316969bdb1d8d4b983718ef42338639c621ec4c34fddef355e99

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

# OpenSSL as Android takes a native library: unversioned names, stripped.
curl -sfL -o "$work/openssl.tar.gz" "https://github.com/openssl/openssl/releases/download/openssl-$OPENSSL_VERSION/openssl-$OPENSSL_VERSION.tar.gz"
echo "$OPENSSL_SHA256  $work/openssl.tar.gz" | sha256sum --check --quiet
tar -xzf "$work/openssl.tar.gz" -C "$work"
(
  cd "$work/openssl-$OPENSSL_VERSION"
  export ANDROID_NDK_ROOT=$ndk PATH="$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin:$PATH"
  ./Configure android-arm64 shared no-tests no-docs no-apps >/dev/null
  make -j"$(nproc)" build_libs >/dev/null
  llvm-strip libcrypto.so libssl.so
)

mkdir -p "$out" "$prompts"
install -m 0644 "$work/publish/libtksharness.so" "$out/libtksharness.so"
install -m 0644 "$work/sqlite/jni/arm64-v8a/libe_sqlite3.so" "$out/libe_sqlite3.so"
install -m 0644 "$work/openssl-$OPENSSL_VERSION/libcrypto.so" "$work/openssl-$OPENSSL_VERSION/libssl.so" "$out/"
install -m 0644 src/Harness/prompts/*.md "$prompts/"
ls -l "$out" "$prompts"
