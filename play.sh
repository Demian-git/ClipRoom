#!/usr/bin/env bash
# Builds the bundle for Google Play into dist/ClipRoom-Play-<version>.aab, signed with the same key as ClipRoom.apk,
# and puts it into the store's internal test. Usage: raise <Version>, commit, then ./play.sh   (./play.sh build: only the file)
# The upload is done by ~/.config/cliproom/play-upload <app id> <file>, as the key for the store belongs to its owner.
set -euo pipefail
cd "$(dirname "$0")"
[ -f ~/.cliproom-sdk/env.sh ] && . ~/.cliproom-sdk/env.sh
: "${ANDROID_HOME:?set ANDROID_HOME to the Android SDK}" "${JAVA_HOME:?set JAVA_HOME to a JDK 21}"
keys=~/.config/cliproom
[ -f "$keys/release.keystore" ] || { echo "The signing key is missing." >&2; exit 1; }
export CLIPROOM_KEY_PASSWORD="$(cat "$keys/password")"
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
mkdir -p dist
out="dist/ClipRoom-Play-$version.aab"

# From scratch: a Release build made for GitHub must not leak into this one, nor the other way round.
rm -rf src/ClipRoom.Android/{bin,obj}/Release
dotnet publish src/ClipRoom.Android -c Release -o "$PWD/dist/.aab" -p:Play=true -p:AndroidPackageFormat=aab \
  -p:AndroidSdkDirectory="$ANDROID_HOME" -p:JavaSdkDirectory="$JAVA_HOME" \
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore="$keys/release.keystore" -p:AndroidSigningKeyAlias=cliproom \
  -p:AndroidSigningStorePass=env:CLIPROOM_KEY_PASSWORD -p:AndroidSigningKeyPass=env:CLIPROOM_KEY_PASSWORD
mv dist/.aab/app.cliproom-Signed.aab "$out" && rm -r dist/.aab
rm -rf src/ClipRoom.Android/{bin,obj}/Release
"$JAVA_HOME/bin/jarsigner" -verify "$out" | grep -q "jar verified" || { echo "$out is not signed properly" >&2; rm "$out"; exit 1; }
ls -lh "$out"
[ "${1:-}" = build ] && exit 0
[ -x "$keys/play-upload" ] || { echo "No $keys/play-upload: upload $out in Play Console." >&2; exit 1; }
"$keys/play-upload" app.cliproom "$PWD/$out"
