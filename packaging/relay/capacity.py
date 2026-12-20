"""Measure native Relay capacity with pinned, loopback-only test sessions."""

import json
import math
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time

from measure import MIB, percentile, positive, sample

TIERS = (1, 8, 32, 64, 96, 128)
SOAK_SESSIONS = 32
WINDOW = 15
BLOCK = 16384
BLOCK_HZ = 16
ECHO_HZ = 4
LIMITS = {"min_delivery": .90, "min_session_delivery": .80, "min_session_echo": .90,
          "max_control_p95_ms": 100}
OUT = Path("build/relay-results")


def analyze(lines, arch, count, duration, samples):
    ready = [line for line in lines if line.startswith("CAPACITY_READY ")]
    windows = [json.loads(line.removeprefix("CAPACITY_WINDOW ")) for line in lines if line.startswith("CAPACITY_WINDOW ")]
    totals = [json.loads(line.removeprefix("CAPACITY_DONE ")) for line in lines if line.startswith("CAPACITY_DONE ")]
    if ready != ["CAPACITY_READY " + {"amd64": "X64", "arm64": "Arm64"}[arch]]:
        raise ValueError("Missing or incorrect native architecture")
    if len(totals) != 1 or totals[0]["count"] != count or len(windows) * WINDOW != duration:
        raise ValueError("Incomplete capacity run")
    seconds = totals[0]["seconds"]
    if not positive(seconds) or not duration <= seconds <= duration * 1.1:
        raise ValueError("Invalid elapsed duration")
    if len(samples) < duration // 10 or any(
            not positive(s["memory_mib"]) or not math.isfinite(s["cpu_pct"]) or s["cpu_pct"] < 0 for s in samples):
        raise ValueError("Missing or invalid container samples")

    failures, summaries, latencies = [], [], []
    blocks = renewals = 0
    for number, row in enumerate(windows, 1):
        elapsed = row["seconds"]
        workers = row["results"]
        if (row["window"] != number or not positive(elapsed) or elapsed < WINDOW
                or [w["session"] for w in workers] != list(range(count))
                or type(row["renewals"]) is not int or row["renewals"] < renewals):
            raise ValueError(f"Incomplete window {number}")
        renewals = row["renewals"]
        for w in workers:
            if (type(w["blocks"]) is not int or not 0 < w["blocks"] <= WINDOW * BLOCK_HZ
                    or not 0 < len(w["controlMs"]) <= WINDOW * ECHO_HZ
                    or not all(positive(ms) for ms in w["controlMs"])):
                raise ValueError(f"Invalid session data in window {number}")
        delivered = sum(w["blocks"] for w in workers)
        echoes = [ms for w in workers for ms in w["controlMs"]]
        blocks += delivered
        latencies.extend(echoes)
        metrics = {
            "window": number, "seconds": elapsed, "renewals": renewals,
            "delivery": delivered / (count * BLOCK_HZ * elapsed),
            "session_delivery": min(w["blocks"] for w in workers) / (BLOCK_HZ * elapsed),
            "session_echo": min(len(w["controlMs"]) for w in workers) / (ECHO_HZ * elapsed),
            "control_p95_ms": percentile(echoes, 95),
        }
        for key, limit in LIMITS.items():
            direction, field = key.split("_", 1)
            value = metrics[field]
            if (direction == "min" and value < limit) or (direction == "max" and value > limit):
                failures.append(f"window {number} {key}={limit}, measured {value:.4f}")
        summaries.append(metrics)
    if not 0 <= seconds - sum(w["seconds"] for w in summaries) <= duration * .01:
        raise ValueError("Window times disagree with run duration")
    if renewals < max(0, duration // 30 - 1) * math.ceil(count / 4):
        raise ValueError("Insufficient Host lease renewals")
    memory = [s["memory_mib"] for s in samples]
    span = max(1, len(memory) // 5)
    return {
        "sessions": count, "seconds": seconds, "renewals": renewals,
        "status": "FAIL" if failures else "PASS", "failures": failures,
        "validated_mib": blocks * BLOCK / MIB, "mib_s": blocks * BLOCK / MIB / seconds,
        "control_samples": len(latencies), "control_p95_ms": percentile(latencies, 95),
        "control_p99_ms": percentile(latencies, 99),
        "cpu_mean_pct": statistics.mean(s["cpu_pct"] for s in samples),
        "memory_max_mib": max(memory),
        "memory_delta_mib": statistics.median(memory[-span:]) - statistics.median(memory[:span]),
        "windows": summaries, "container": samples,
    }


def measure(arch, container, url, certificate, dll, name, count, seconds):
    print(f"Starting {name} with {count} sessions for {seconds}s", flush=True)
    log = OUT / f"{name}.log"
    samples = []
    command = ["dotnet", dll, "--relay-container-capacity", url, certificate, str(count), str(seconds)]
    with log.open("w") as output, subprocess.Popen(command, stdout=output, stderr=subprocess.STDOUT) as worker:
        deadline = time.monotonic() + seconds + 90
        start = None
        try:
            while worker.poll() is None:
                if time.monotonic() > deadline:
                    raise TimeoutError(f"{name} exceeded deadline")
                if start is None:
                    with log.open() as source:
                        if source.readline().startswith("CAPACITY_READY "):
                            start = time.monotonic()
                if start is not None:
                    reading = sample(container)
                    if worker.poll() is None:
                        samples.append({"elapsed_s": time.monotonic() - start, **reading})
                try:
                    worker.wait(timeout=3 if start is not None else .25)
                except subprocess.TimeoutExpired:
                    pass
        finally:
            if worker.poll() is None:
                worker.kill()
                worker.wait()
    lines = log.read_text().splitlines()
    if worker.returncode:
        print("\n".join(line for line in lines[-20:] if not line.startswith("CAPACITY_WINDOW ")))
        raise RuntimeError(f"{name} exited with {worker.returncode}")
    result = analyze(lines, arch, count, seconds, samples)
    print(name, json.dumps({k: v for k, v in result.items() if k not in ("windows", "container")}), flush=True)
    return result


def capacity_floor(tiers):
    floor = 0
    for expected, tier in zip(TIERS, tiers):
        if tier["sessions"] != expected or tier["status"] != "PASS":
            break
        floor = expected
    return floor


def save(report):
    report["capacity_floor"] = capacity_floor(report["tiers"])
    (OUT / "capacity.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n")


def run(arch, container, url, certificate, dll):
    minutes = int(os.getenv("RELAY_SOAK_MINUTES", "10"))
    if minutes not in (10, 60, 120):
        raise ValueError("Expected a 10, 60 or 120 minute soak")
    OUT.mkdir(parents=True, exist_ok=True)
    report = {"architecture": arch, "commit": os.getenv("GITHUB_SHA"), "status": "FAIL",
              "limits": LIMITS, "target_mib_s_per_session": BLOCK * BLOCK_HZ / MIB,
              "window_s": WINDOW, "soak_minutes": minutes, "tiers": [], "soak": None}
    args = (arch, container, url, certificate, dll)
    try:
        for count in TIERS:
            report["tiers"].append(measure(*args, f"tier-{count}", count, WINDOW))
            save(report)
        report["soak"] = measure(*args, "soak", SOAK_SESSIONS, minutes * 60)
        if report["capacity_floor"] != TIERS[-1] or report["soak"]["status"] != "PASS":
            raise RuntimeError("Relay capacity or stability gate failed")
        report["status"] = "PASS"
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        save(report)
        if os.getenv("GITHUB_STEP_SUMMARY"):
            with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as page:
                print(f"\n### Relay {arch} · {report['status']}\n", file=page)
                print(f"Contiguous passing tiers through {report['capacity_floor']} sessions at 0.25 MiB/s each.\n", file=page)
                print("| Stage | Sessions | s | MiB/s | Control p95 / p99 ms | CPU % | Peak / Δ MiB | Result |", file=page)
                print("|---|---:|---:|---:|---:|---:|---:|---|", file=page)
                for row in report["tiers"] + ([report["soak"]] if report["soak"] else []):
                    label = "Soak" if row is report["soak"] else "Stress"
                    print(f"| {label} | {row['sessions']} | {row['seconds']:.1f} | {row['mib_s']:.2f} | "
                          f"{row['control_p95_ms']:.2f} / {row['control_p99_ms']:.2f} | {row['cpu_mean_pct']:.1f} | "
                          f"{row['memory_max_mib']:.1f} / {row['memory_delta_mib']:+.1f} | {row['status']} |", file=page)


if __name__ == "__main__":
    run(*sys.argv[1:])
