#!/usr/bin/env python3
"""Run the full-day endgame Skull Cavern benchmark in the background (or foreground)."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


def sync_config(bundle: Path, source_config: Path | None) -> None:
    target = bundle / "Mods" / "AutoStaircase" / "config.json"
    if source_config is not None and source_config.is_file():
        data = json.loads(source_config.read_text(encoding="utf-8"))
    elif target.is_file():
        data = json.loads(target.read_text(encoding="utf-8"))
    else:
        data = {}

    data["NightProtectionTime"] = 2550
    target.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Run the full-day Skull Cavern benchmark.")
    parser.add_argument("--seed", default="314159", help="World seed (default: 314159)")
    parser.add_argument("--turbo", type=float, default=10.0, help="Turbo speed multiplier (default: 10)")
    parser.add_argument("--seconds", type=float, default=None, help="Optional wall-clock limit in seconds (omit for full day to 1:50 AM)")
    parser.add_argument("--config", type=Path, default=None, help="Optional AutoStaircase config.json to copy into the test bundle")
    parser.add_argument("--foreground", action="store_true", help="Disable background focus/input isolation")
    parser.add_argument("--label", default="fullday", help="Report label")
    args = parser.parse_args()

    bundle = Path(__file__).resolve().parents[2] / "dist" / "Extreme"
    if not (bundle / "Launch.command").is_file():
        print("dist/Extreme not found; run 'bash tools/quick-test/RunExtreme.command --prepare' first.", file=sys.stderr)
        return 1

    sync_config(bundle, args.config)

    output = Path(tempfile.mkdtemp(prefix="autostaircase-fullday-")).resolve()
    report_path = output / "skull_fullday.json"
    log_path = output / "skull_fullday.log"
    trace = bundle / "TestProfile/config/StardewValley/ErrorLogs/SMAPI-latest.txt"

    env = dict(os.environ)
    env["AUTOSTAIRCASE_BENCHMARK"] = "skull_fullday"
    env["AUTOSTAIRCASE_BENCHMARK_OUT"] = str(report_path)
    env["AUTOSTAIRCASE_BENCHMARK_SEED"] = str(args.seed)
    env["AUTOSTAIRCASE_BENCHMARK_TURBO"] = str(args.turbo)
    env["AUTOSTAIRCASE_BENCHMARK_LABEL"] = args.label
    env["AUTOSTAIRCASE_TRACE_INTENT"] = "1"
    if not args.foreground:
        env["AUTOSTAIRCASE_BENCHMARK_BACKGROUND"] = "1"
    else:
        env.pop("AUTOSTAIRCASE_BENCHMARK_BACKGROUND", None)
    if args.seconds is not None:
        env["AUTOSTAIRCASE_BENCHMARK_SECONDS"] = str(args.seconds)
    else:
        env.pop("AUTOSTAIRCASE_BENCHMARK_SECONDS", None)

    cmd = ["bash", str(bundle / "Launch.command")]
    if sys.platform == "darwin" and shutil.which("caffeinate"):
        cmd = ["caffeinate", "-i", *cmd]

    print(output, flush=True)
    before = trace.stat().st_mtime_ns if trace.exists() else None
    with log_path.open("w", encoding="utf-8") as log:
        result = subprocess.run(cmd, env=env, stdout=log, stderr=subprocess.STDOUT)

    if trace.exists() and trace.stat().st_mtime_ns != before:
        shutil.copyfile(trace, output / "skull_fullday-detail.log")

    if result.returncode or not report_path.exists():
        print(f"Benchmark failed (exit={result.returncode}, report_exists={report_path.exists()}).", file=sys.stderr)
        return 1

    report = json.loads(report_path.read_text(encoding="utf-8"))
    print(
        f"stop={report['stopReason']} time={report['startTimeOfDay']}->{report['endTimeOfDay']} "
        f"wall={report['wallSeconds']}s floors=+{report['floorsDescended']} "
        f"configured={report['configuredBackpackGold']}g trash={report['trashReclaimedGold']}g "
        f"total={report['totalConfiguredGold']}g leftBehind={report['leftBehindLootValue']}g "
        f"({report['leftBehindLootPiles']} piles/{report['floorsWithLeftBehindLoot']} floors) "
        f"p99={report['p99ModTickMs']}ms autoStops={report['autoStops']}",
        flush=True,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
