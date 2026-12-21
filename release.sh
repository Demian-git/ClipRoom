#!/usr/bin/env bash
# Publishes the version in Directory.Build.props as a GitHub release, and to Google Play. Installed apps then offer it.
# Usage: raise <Version>, commit, then ./release.sh "what is new"
set -euo pipefail
cd "$(dirname "$0")"
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
repo=$(sed -n 's|.*Repository = "\(.*\)";.*|\1|p' src/ClipRoom.Core/Updater.cs)
[ -z "$(git status --porcelain)" ] || { echo "Commit first." >&2; exit 1; }
[ -f ~/.config/cliproom/update-key.pem ] || { echo "The update key is missing." >&2; exit 1; }
dotnet test tests/ClipRoom.Tests
./build.sh
git push origin HEAD
gh release create "v$version" dist/ClipRoom.exe dist/ClipRoom.apk dist/update.txt dist/update.txt.sig dist/THIRD-PARTY-NOTICES.txt \
  --repo "$repo" --target "$(git rev-parse HEAD)" --title "ClipRoom $version" --notes "${1:-}"
./play.sh
