#!/bin/bash
set -euo pipefail
unset AUTOSTAIRCASE_BENCHMARK
cd "$(dirname "$0")/../.."
root=$(mktemp -d "${TMPDIR:-/private/tmp}/autostaircase-coop.XXXXXX")
echo "$root"
game="${AUTOSTAIRCASE_GAME_PATH:-$HOME/Library/Application Support/Steam/steamapps/common/Stardew Valley/Contents/MacOS}"
mods="$PWD/dist/Extreme/Mods"
launch_test_role() (
  role="$1"
  export AUTOSTAIRCASE_COOP_PROBE="$role" AUTOSTAIRCASE_QUICKTEST_PROFILE="$root/$role"
  export XDG_CONFIG_HOME="$root/$role/config" XDG_DATA_HOME="$root/$role/data"
  mkdir -p "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$root/$role/Mods"
  local_mods=(AutoStaircase.QuickTest SkipIntro)
  if [[ "$role" == guest ]]; then
    local_mods+=(AutoStaircase)
  fi
  for mod in "${local_mods[@]}"; do
    rsync -r --exclude=config.json "$mods/$mod" "$root/$role/Mods/"
  done
  if [[ "$role" == host ]]; then
    # Only the temporary observer runs without the production mod.
    python3 - "$root/host/Mods/AutoStaircase.QuickTest/manifest.json" <<'PYTHON'
import json
import sys
from pathlib import Path

path = Path(sys.argv[1])
manifest = json.loads(path.read_text())
for dependency in manifest["Dependencies"]:
    if dependency["UniqueID"] == "unlikely.AutoStaircase":
        dependency["IsRequired"] = False
path.write_text(json.dumps(manifest, indent=2))
PYTHON
  fi
  cd "$game"
  exec ./StardewModdingAPI --mods-path "$root/$role/Mods"
)
launch_test_role host > "$root/host.log" 2>&1 &
pid=$!
for attempt in {1..55}; do
  if grep -q 'HOST ready' "$root/host.log"; then
    server_pid=$(sed -n 's/.*HOST ready pid=\([0-9]*\).*/\1/p' "$root/host.log" | head -1)
    binding=$(lsof -nP -a -p "$server_pid" -iUDP:24642 -Fn | sed -n 's/^n//p') || break
    [[ "$binding" == "127.0.0.1:24642" ]] || break
    AUTOSTAIRCASE_TEST_CABIN=$(sed -n 's/.*HOST ready .*cabin=\([-0-9]*\).*/\1/p' "$root/host.log" | head -1)
    export AUTOSTAIRCASE_TEST_CABIN
    launch_test_role guest > "$root/guest.log" 2>&1
    break
  fi
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 1
done
wait "$pid"
grep -E 'CoopProbe|TrashProbe|ERROR Auto' "$root"/*.log | tail -28
grep -qF '[CoopProbe] HOST AutoStaircase=False' "$root/host.log"
grep -qF '[CoopProbe] GUEST AutoStaircase=True' "$root/guest.log"
grep -qF '[CoopProbe] PASS host' "$root/host.log"
grep -qF '[CoopProbe] PASS guest' "$root/guest.log"
placed=$(sed -n 's/.*GUEST one placement=\({[^}]*}\)@.*/\1/p' "$root/guest.log")
observed=$(sed -n 's/.*HOST new ladder=\({[^}]*}\), guest=.*/\1/p' "$root/host.log")
[[ -n "$placed" && "$placed" == "$observed" ]]
