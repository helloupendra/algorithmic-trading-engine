#!/usr/bin/env bash
# Builds "OpenFNO Ticker.app" with the Swift compiler alone: no Xcode project,
# only the Command Line Tools.
#
#   widgets/macos/build.sh             build into widgets/macos/build/
#   widgets/macos/build.sh --install   also copy the app into ~/Applications
#
# The app is signed ad hoc, which is enough to run it on the Mac that built it.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
name="OpenFNO Ticker"
app="$here/build/$name.app"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$here/build/AppIcon.iconset"

swiftc -O -swift-version 5 -target "$(uname -m)-apple-macos13.0" \
  "$here"/Sources/*.swift -o "$app/Contents/MacOS/$name"

cp "$here/Info.plist" "$app/Contents/Info.plist"

# The icon, from the console's own mark, in the sizes macOS asks for.
mark="$repo/web/public/brand/openfno-mark-maskable-512.png"
for size in 16 32 128 256; do
  sips -z "$size" "$size" "$mark" --out "$here/build/AppIcon.iconset/icon_${size}x${size}.png" >/dev/null
  sips -z "$((size * 2))" "$((size * 2))" "$mark" --out "$here/build/AppIcon.iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil --convert icns "$here/build/AppIcon.iconset" --output "$app/Contents/Resources/AppIcon.icns"

codesign --force --sign - "$app"

"$app/Contents/MacOS/$name" --selftest "$here/../mock"
echo "Built $app"

if [ "${1:-}" = "--install" ]; then
  mkdir -p "$HOME/Applications"
  ditto "$app" "$HOME/Applications/$name.app"
  echo "Installed $HOME/Applications/$name.app"
fi
