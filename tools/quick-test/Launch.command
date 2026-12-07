#!/bin/bash
set -euo pipefail

bundle_dir="$(cd -- "$(dirname -- "$0")" && pwd)"
messages_dir="$bundle_dir/i18n"
source "$messages_dir/messages.sh"
game_dir="${AUTOSTAIRCASE_GAME_PATH:-$HOME/Library/Application Support/Steam/steamapps/common/Stardew Valley/Contents/MacOS}"
launcher="$game_dir/StardewModdingAPI"
mods_dir="$bundle_dir/Mods"

if [[ ! -x "$launcher" || ! -d "$mods_dir/AutoStaircase.QuickTest" ]]; then
    print_message missing-game >&2
    exit 1
fi

export AUTOSTAIRCASE_QUICKTEST_PROFILE="$bundle_dir/TestProfile"
export XDG_CONFIG_HOME="$AUTOSTAIRCASE_QUICKTEST_PROFILE/config"
export XDG_DATA_HOME="$AUTOSTAIRCASE_QUICKTEST_PROFILE/data"
mkdir -p "$XDG_CONFIG_HOME" "$XDG_DATA_HOME"

find_mod() (
    local directory="$1" name="$2" expected_id="$3" manifest mod_id
    shopt -s nocasematch
    for manifest in "$directory/$name/manifest.json" "$directory"/*/manifest.json; do
        [[ -f "$manifest" ]] || continue
        if mod_id="$(/usr/bin/plutil -extract UniqueID raw -o - -- "$manifest" 2>/dev/null)" \
            && [[ "$mod_id" == "$expected_id" ]]; then
            printf '%s\n' "${manifest%/manifest.json}"
            return 0
        fi
    done
    return 1
)

download_mod() {
    local staging="$1" name="$2" id="$3" url="$4" checksum="$5" archive="$1/$2.zip"
    print_message download-mod "$name"
    /usr/bin/curl --fail --location --silent --show-error --proto '=https' --proto-redir '=https' \
        --connect-timeout 5 --max-time 20 --output "$archive" "$url" \
        && printf '%s  %s\n' "$checksum" "$archive" | /usr/bin/shasum -a 256 -c - >/dev/null \
        && /usr/bin/unzip -q "$archive" -d "$staging" \
        && [[ "$(find_mod "$staging" "$name" "$id")" == "$staging/$name" ]]
}

import_mod() {
    local name="$1" id="$2" label="$3" source staging
    local url="${4-}" checksum="${5-}"
    if find_mod "$mods_dir" "$name" "$id" >/dev/null; then
        return
    fi

    if ! source="$(find_mod "$game_dir/Mods" "$name" "$id")" && [[ -z "$url" ]]; then
        print_message optional-mod-missing "$label" >&2
        return
    fi

    if [[ -e "$mods_dir/$name" || -L "$mods_dir/$name" ]]; then
        print_message optional-directory-exists "$name" >&2
        return
    fi

    # Stage the first import outside Mods so an interrupted copy cannot be loaded by SMAPI.
    if ! staging="$(mktemp -d "$AUTOSTAIRCASE_QUICKTEST_PROFILE/addon.XXXXXX")"; then
        print_message optional-directory-unavailable "$label" >&2
        return
    fi

    if {
        if [[ -n "$source" ]]; then
            rsync -r --exclude='config.json' --exclude='.DS_Store' -- "$source/" "$staging/$name/"
        else
            download_mod "$staging" "$name" "$id" "$url" "$checksum"
        fi
    } && mv -n -- "$staging/$name" "$mods_dir/"; then
        print_message optional-mod-ready "$label"
    else
        print_message optional-mod-unavailable "$label" >&2
    fi
    rm -rf -- "$staging"
}

import_mod GenericModConfigMenu spacechase0.GenericModConfigMenu 'Generic Mod Config Menu'
import_mod SkipIntro Pathoschild.SkipIntro 'Skip Intro'
import_mod Turbo Primm.Turbo 'Turbo' \
    'https://tinkery.primmr.dev/PrimmR/Turbo/releases/download/v1.1.0/Turbo.1.1.0.zip' \
    'd7011cd468787ba554f5386c0ce278a7c8b5660eaa12cdb839d9592d83f664d4'

cd -- "$game_dir"
exec ./StardewModdingAPI --mods-path "$mods_dir"
