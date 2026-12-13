"""Run the prepared Extreme scenarios sequentially and retain each game's trace."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile


def record_inputs(bundle, output, name, env):
    """Save a fingerprint before launch, even when the game fails to write a report."""
    mods = bundle / "Mods"
    files = {}
    for mod in ("AutoStaircase", "AutoStaircase.QuickTest", "Turbo"):
        directory = mods / mod
        for path in sorted(directory.rglob("*")):
            if path.suffix.lower() in (".json", ".dll") and path.is_file():
                files[str(path.relative_to(mods))] = hashlib.sha256(path.read_bytes()).hexdigest()
    inputs = {
        "scenario": name,
        "sha256": files,
        "benchmark": {key: env[key] for key in (
            "AUTOSTAIRCASE_BENCHMARK_SEED", "AUTOSTAIRCASE_BENCHMARK_SECONDS",
            "AUTOSTAIRCASE_BENCHMARK_GAME_MINUTES", "AUTOSTAIRCASE_BENCHMARK_TURBO",
            "AUTOSTAIRCASE_TRACE_INTENT") if key in env},
    }
    (output / f"{name}-inputs.json").write_text(json.dumps(inputs, indent=2) + "\n")


def check_report(report):
    issues = []
    if report["stopReason"] != "wall-time-limit":
        issues.append(report["stopReason"])
    for field in ("idleTicks", "autoStops", "gcGen2"):
        if report[field]:
            issues.append(f"{field}={report[field]}")
    intervals = report["readyIntervals"]
    longest = report["longestReadyStall"]
    if max((i["Updates"] for i in intervals), default=0) != (longest if longest >= 60 else 0):
        issues.append("inconsistent longestReadyStall")
    ready = report["freeStallsByState"].get("ready", 0)
    if sum(report["readyStallsByIntent"].values()) != ready or sum(i["Updates"] for i in intervals) > ready:
        issues.append("inconsistent ready count")
    if sum(i["UnfocusedTicks"] for i in intervals) > report["unfocusedTicks"]:
        issues.append("inconsistent focus count")
    previous = 0
    for interval in intervals:
        start = interval["StartTick"]
        end = start + interval["Updates"] - 1
        if (start <= previous or interval["Updates"] < 60 or end > report["totalTicks"]
                or not 0 <= interval["UnfocusedTicks"] <= interval["Updates"]
                or (interval["End"] == "sample-end") != (end == report["totalTicks"])):
            issues.append(f"invalid interval at {start}")
        previous = end
    return issues


def main():
    bundle = Path(__file__).resolve().parents[2] / "dist/Extreme"
    output = Path(tempfile.mkdtemp(prefix="autostaircase-bench-")).resolve()
    print(output, flush=True)
    env = dict(os.environ, AUTOSTAIRCASE_TRACE_INTENT="1")
    env.setdefault("AUTOSTAIRCASE_BENCHMARK_SEED", "314159")
    trace = bundle / "TestProfile/config/StardewValley/ErrorLogs/SMAPI-latest.txt"
    failed = False
    for name in ("mines", "skull_extreme", "volcano"):
        path = output / f"{name}.json"
        env.update(AUTOSTAIRCASE_BENCHMARK=name, AUTOSTAIRCASE_BENCHMARK_OUT=str(path))
        record_inputs(bundle, output, name, env)
        before = trace.stat().st_mtime_ns if trace.exists() else None
        with (output / f"{name}.log").open("w") as log:
            result = subprocess.run(["bash", bundle / "Launch.command"], env=env,
                                    stdout=log, stderr=subprocess.STDOUT)
        if trace.exists() and trace.stat().st_mtime_ns != before:
            shutil.copyfile(trace, output / f"{name}-detail.log")
            if "ERROR AutoStaircase" in trace.read_text(errors="replace"):
                print(f"{name} mod error in trace", flush=True)
                failed = True
        else:
            print(f"{name} missing game trace", flush=True)
            failed = True
        if result.returncode or not path.exists():
            print(f"{name} missing report or exit={result.returncode}", flush=True)
            failed = True
            continue
        report = json.loads(path.read_text())
        if report["unfocusedTicks"]:
            print(name, f"unfocusedTicks={report['unfocusedTicks']} (timing advisory)", flush=True)
        issues = check_report(report)
        failed |= bool(issues)
        print(name, f"+{report['floorsDescended']} floors", f"longest={report['longestReadyStall']}",
              *issues, flush=True)
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
