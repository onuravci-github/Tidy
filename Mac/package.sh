#!/bin/bash
# Builds Tidy.app for Apple Silicon and Intel and packs it (run on a Mac):  Mac/package.sh [output folder]
# Result: Tidy-<version>-Mac-<arm64|x64>.dmg (for people) and .zip + .sha256 (for the in-app update).
set -euo pipefail
cd "$(dirname "$0")"
out="${1:-../Dist/Mac}"; mkdir -p "$out"; out="$(cd "$out" && pwd)"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ../Tidy.csproj | head -1)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT

# icon in all sizes from the 512 px picture
mkdir "$work/Tidy.iconset"
for s in 16 32 128 256; do
  sips -z $s $s ../Assets/Tidy-512.png --out "$work/Tidy.iconset/icon_${s}x${s}.png" >/dev/null
  sips -z $((s*2)) $((s*2)) ../Assets/Tidy-512.png --out "$work/Tidy.iconset/icon_${s}x${s}@2x.png" >/dev/null
done
cp ../Assets/Tidy-512.png "$work/Tidy.iconset/icon_512x512.png"
iconutil -c icns "$work/Tidy.iconset" -o "$work/Tidy.icns"

for arch in arm64 x64; do
  dotnet publish Tidy.Mac.csproj -c Release -r osx-$arch --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o "$work/$arch" -nologo -v quiet
  app="$work/pack-$arch/Tidy.app"; mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  cp -R "$work/$arch/" "$app/Contents/MacOS/"
  cp "$work/Tidy.icns" "$app/Contents/Resources/"; sed "s/@VERSION@/$version/g" Info.plist > "$app/Contents/Info.plist"
  chmod +x "$app/Contents/MacOS/Tidy"
  # ad-hoc signature (Apple Silicon needs one); with an Apple certificate set SIGN_ID to its name
  find "$app/Contents/MacOS" -name '*.dylib' -exec codesign --force -s "${SIGN_ID:--}" {} \;
  codesign --force -s "${SIGN_ID:--}" "$app"
  codesign --verify --strict "$app"
  name="Tidy-$version-Mac-$arch"
  ditto -c -k --keepParent "$app" "$out/$name.zip"
  (cd "$out" && shasum -a 256 "$name.zip" > "$name.zip.sha256")
  ln -s /Applications "$work/pack-$arch/Applications"
  hdiutil create -quiet -ov -volname "Tidy $version" -srcfolder "$work/pack-$arch" -format UDZO "$out/$name.dmg"
done
ls -lh "$out"
