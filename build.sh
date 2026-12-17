#!/usr/bin/env bash
# Builds both apps into dist/. Tools in ~/.cliproom-sdk are used when they are there.
set -euo pipefail
cd "$(dirname "$0")"
[ -f ~/.cliproom-sdk/env.sh ] && . ~/.cliproom-sdk/env.sh
: "${ANDROID_HOME:?set ANDROID_HOME to the Android SDK}" "${JAVA_HOME:?set JAVA_HOME to a JDK 21}"

# The same key must sign every version, or phones refuse the update.
keys=~/.config/cliproom
if [ ! -f "$keys/release.keystore" ]; then
  mkdir -p "$keys" && chmod 700 "$keys"
  (umask 077; head -c 24 /dev/urandom | base64 | tr -d '/+=\n' > "$keys/password")
  "$JAVA_HOME/bin/keytool" -genkeypair -keystore "$keys/release.keystore" -alias cliproom -keyalg RSA -keysize 3072 \
    -validity 20000 -dname "CN=ClipRoom" -storepass:file "$keys/password" -keypass:file "$keys/password"
  chmod 600 "$keys/release.keystore"
  echo "New signing key in $keys: keep a backup."
fi

export CLIPROOM_KEY_PASSWORD="$(cat "$keys/password")"

rm -rf dist && mkdir dist
dotnet publish src/ClipRoom.Desktop -c Release -r win-x64 -o "$PWD/dist/.win"
mv dist/.win/ClipRoom.exe dist/ && rm -r dist/.win

# From scratch: after a failed signing the incremental build would hand out the unsigned file.
rm -rf src/ClipRoom.Android/{bin,obj}/Release
dotnet publish src/ClipRoom.Android -c Release -o "$PWD/dist/.apk" \
  -p:AndroidSdkDirectory="$ANDROID_HOME" -p:JavaSdkDirectory="$JAVA_HOME" \
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore="$keys/release.keystore" -p:AndroidSigningKeyAlias=cliproom \
  -p:AndroidSigningStorePass=env:CLIPROOM_KEY_PASSWORD -p:AndroidSigningKeyPass=env:CLIPROOM_KEY_PASSWORD
mv dist/.apk/app.cliproom-Signed.apk dist/ClipRoom.apk && rm -r dist/.apk
signer=$(ls -d "$ANDROID_HOME"/build-tools/*/ | sort -V | tail -1)apksigner
"$signer" verify dist/ClipRoom.apk 2>/dev/null || { echo "ClipRoom.apk is not signed properly" >&2; rm dist/ClipRoom.apk; exit 1; }

# What the apps check before updating: version and hashes, signed with a key that never goes to GitHub.
if [ ! -f "$keys/update-key.pem" ]; then
  echo "No $keys/update-key.pem: this build cannot be released as an update (its public half is in Updater.cs)." >&2
else
  version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
  (cd dist && { echo "$version"; sha256sum ClipRoom.exe ClipRoom.apk; } > update.txt)
  openssl dgst -sha256 -sign "$keys/update-key.pem" -out dist/update.txt.sig dist/update.txt
fi
cp THIRD-PARTY-NOTICES.txt dist/
ls -lh dist
