#!/bin/bash
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "$0")" && pwd)"
messages_dir="$script_dir/i18n"
source "$messages_dir/messages.sh"

case "$#:${1-}" in
    0:|1:--prepare) ;;
    *)
        print_message extreme-usage >&2
        exit 2
        ;;
esac

export PATH="${PATH:+$PATH:}/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$HOME/.dotnet"
if ! command -v dotnet >/dev/null; then
    print_message missing-dotnet >&2
    exit 1
fi

repo_dir="$(cd -- "$script_dir/../.." && pwd)"
main_project="$repo_dir/src/AutoStaircase"
bundle="$repo_dir/dist/Extreme"
game_dir="${AUTOSTAIRCASE_GAME_PATH:-$HOME/Library/Application Support/Steam/steamapps/common/Stardew Valley/Contents/MacOS}"

mkdir -p "$repo_dir/dist"
stage="$(mktemp -d "$repo_dir/dist/.extreme-runtime.XXXXXX")"
trap 'rm -rf -- "$stage"' EXIT

build_mod() {
    local name="$1" project="$2" preset="$3"
    local output="$stage/$name"
    dotnet build "$project/$name.csproj" -c Release --output "$output" \
        "-p:GamePath=$game_dir" -p:EnableModDeploy=false -p:EnableModZip=false
    cp "$project/manifest.json" "$output/manifest.json"
    cp "$preset" "$output/config.json"
    if [[ -d "$project/i18n" ]]; then
        mkdir -p "$output/i18n"
        cp "$project/i18n/"*.json "$output/i18n/"
    fi
    test -f "$output/$name.dll"
}

install_mod() {
    local name="$1"
    local output="$stage/$name" target="$bundle/Mods/$name"
    mkdir -p "$target"
    mv -f "$output/$name.dll" "$output/manifest.json" "$target/"
    if [[ -d "$output/i18n" ]]; then
        mkdir -p "$target/i18n"
        mv -f "$output/i18n/"*.json "$target/i18n/"
    fi
    if [[ ! -e "$target/config.json" && ! -L "$target/config.json" ]]; then
        mv -n "$output/config.json" "$target/"
    fi
}

# Finish both builds before updating the stable bundle. Mutable profile files stay in place.
build_mod AutoStaircase "$main_project" "$script_dir/extreme/main.json"
build_mod AutoStaircase.QuickTest "$repo_dir/tools/AutoStaircase.QuickTest" "$script_dir/extreme/companion.json"
install -m 755 "$script_dir/Launch.command" "$stage/Launch.command"
install_mod AutoStaircase
install_mod AutoStaircase.QuickTest
mkdir -p "$bundle/i18n"
cp "$messages_dir/"* "$bundle/i18n/"
mv -f "$stage/Launch.command" "$bundle/"

rm -rf -- "$stage"
trap - EXIT
if [[ ${1-} == --prepare ]]; then
    print_message extreme-ready "$bundle"
    exit 0
fi
exec "$bundle/Launch.command"
