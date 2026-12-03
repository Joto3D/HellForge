#!/usr/bin/env bash
# Publishes HellForge's macOS (Apple silicon) programs into an output folder: the launcher (app/launcher-macos), the
# command-line tool (app/cli-macos) and the capture proxy (app/capture-macos, when it builds), the wrapper scripts from
# macos/ (app/macos), and HellForge.app, a bundle around the launcher. The Windows parts (session runner, local backend,
# mod loader) are not built here: like Linux, they come from the Windows build's engine package, which
# scripts/Publish-HellForge.ps1 unpacks into the same app folder.
# Usage: scripts/publish-macos.sh <output folder>
set -euo pipefail
project="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="${1:?usage: publish-macos.sh <output folder>}"
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
[ "$(uname -s)" = Darwin ] || { echo "publish-macos.sh runs on macOS." >&2; exit 1; }
mkdir -p "$out"
out="$(cd "$out" && pwd)"
app="$out/app"
rm -rf "$app" "$out/HellForge.app"
mkdir -p "$app"

publish() { # <project> <folder> [extra dotnet arguments]
  local csproj="$1" folder="$2"
  shift 2
  echo "Publishing $folder"
  dotnet publish "$project/$csproj" -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=false \
    -p:DebugType=none -p:DebugSymbols=false --nologo -v q -o "$app/$folder" "$@"
}
publish src/HellForge.Launcher/HellForge.Launcher.csproj launcher-macos
publish src/HellForge.Cli/HellForge.Cli.csproj cli-macos
# The local backend's profile commands (account import preview, import, restore) for the native launcher, as Linux's
# backend-linux: sessions use the Windows backend under the engine.
publish src/HellForge.LocalBackend/HellForge.LocalBackend.csproj backend-macos -p:PublishAot=false
# The capture proxy is optional: Sync Inventory is not supported on macOS yet.
publish src/HellForge.CaptureProxy/HellForge.CaptureProxy.csproj capture-macos -f net10.0 ||
  { echo "capture-macos did not build; continuing without it." >&2; rm -rf "$app/capture-macos"; }

# The wrapper scripts are written by the engine recipe (macos/); a missing folder is reported, not an error.
mkdir -p "$app/macos"
if compgen -G "$project/macos/*.sh" >/dev/null; then
  cp "$project"/macos/*.sh "$app/macos/"
  chmod +x "$app/macos/"*.sh
else
  echo "macos/*.sh not found: the bundle has no wrapper yet." >&2
fi

# HellForge.app: the launcher and its runtime in Contents/MacOS. Signed ad hoc only; there is no Developer ID.
bundle="$out/HellForge.app"
version="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$project/Directory.Build.props" | head -1)"
version="${version%%-*}"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources"
cp -R "$app/launcher-macos/." "$bundle/Contents/MacOS/"
cat > "$bundle/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>HellForge</string>
  <key>CFBundleDisplayName</key><string>HellForge</string>
  <key>CFBundleIdentifier</key><string>dev.hellforge.launcher</string>
  <key>CFBundleExecutable</key><string>HellForge.Launcher</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>${version:-0}</string>
  <key>CFBundleShortVersionString</key><string>${version:-0}</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.games</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
[ -x "$bundle/Contents/MacOS/HellForge.Launcher" ] || { echo "The launcher is missing from the bundle." >&2; exit 1; }
codesign -s - --deep --force "$bundle"
echo "Published to $out"
