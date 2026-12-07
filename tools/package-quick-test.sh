#!/bin/bash
set -euo pipefail

repo_dir="$(cd -- "$(dirname -- "$0")/.." && pwd)"
cd -- "$repo_dir"

version="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' src/AutoStaircase/AutoStaircase.csproj)"
main=src/AutoStaircase/bin/Release/net6.0
companion=tools/AutoStaircase.QuickTest/bin/Release/net6.0

dotnet build src/AutoStaircase/AutoStaircase.csproj -c Release -p:EnableModDeploy=false
dotnet build tools/AutoStaircase.QuickTest/AutoStaircase.QuickTest.csproj -c Release -p:EnableModDeploy=false

stage="$(mktemp -d)"
trap 'rm -rf -- "$stage"' EXIT
bundle="$stage/AutoStaircase-$version-quick-test"
extreme="$stage/AutoStaircase-$version-extreme-test"
source_archive="AutoStaircase-$version-source.zip"

mkdir -p "$bundle/Mods"
unzip -q "$main/AutoStaircase $version.zip" -d "$bundle/Mods"
unzip -q "$companion/AutoStaircase.QuickTest $version.zip" -d "$bundle/Mods"
cp tools/quick-test/main.json "$bundle/Mods/AutoStaircase/config.json"
cp tools/quick-test/README.md "$bundle/README.md"
install -m 755 tools/quick-test/Launch.command "$bundle/Launch.command"
cp -R tools/quick-test/i18n "$bundle/i18n"

cp -R "$bundle" "$extreme"
cp tools/quick-test/extreme/main.json "$extreme/Mods/AutoStaircase/config.json"
cp tools/quick-test/extreme/companion.json "$extreme/Mods/AutoStaircase.QuickTest/config.json"
cp tools/quick-test/extreme/README.md "$extreme/README.md"

(
    cd -- "$stage"
    zip -qr "$stage/quick-test.zip" "${bundle##*/}"
    zip -qr "$stage/extreme-test.zip" "${extreme##*/}"
)
zip -qr "$stage/$source_archive" LICENSE LICENSE-EXCEPTION.md THIRD-PARTY-NOTICES.md \
    Directory.Build.targets README.md GLOSSARY.md docs specs src tests tools \
    -x '*/bin/*' '*/obj/*' '*/TestResults/*' '*/.*' '*.user' '*.suo'

mkdir -p dist
cp "$main/AutoStaircase $version.zip" "dist/AutoStaircase-$version.zip"
mv -f "$stage/quick-test.zip" "dist/AutoStaircase-$version-quick-test.zip"
mv -f "$stage/extreme-test.zip" "dist/AutoStaircase-$version-extreme-test.zip"
mv -f "$stage/$source_archive" "dist/$source_archive"
