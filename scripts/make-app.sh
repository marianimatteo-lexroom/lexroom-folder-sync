#!/usr/bin/env bash
# Wraps the SwiftPM build into dist/LexroomFolderSync.app (menu bar only, LSUIElement).
# Not signed or notarised for distribution; an ad-hoc signature is applied so macOS will run it locally.
set -euo pipefail
cd "$(dirname "$0")/.."
swift build -c release --product LexroomFolderSync
APP="dist/LexroomFolderSync.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
cp "$(swift build -c release --show-bin-path)/LexroomFolderSync" "$APP/Contents/MacOS/"
cp Resources/Info.plist "$APP/Contents/Info.plist"
codesign --force --sign - "$APP" >/dev/null 2>&1 || echo "codesign skipped"
echo "Built $APP  (open it with: open $APP)"
