"""Run the loopback Relay workload against the candidate container and gate publication."""

import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
import time

SECONDS = 60
MIB = 1024 * 1024
LIMITS = {
    "min_waves": 30,
    "min_overall_mib_s": 0.5,
    "min_transfer_mib_s": 2,
    "max_wave_p95_ms": 1000,
    "max_control_p95_ms": 200,
}


def percentile(values, p):
    return sorted(values)[math.ceil(len(values) * p / 100) - 1]


def positive(value):
    return type(value) in (float, int) and math.isfinite(value) and value > 0


def summarize(lines, arch, resources):
    rows = [json.loads(s.removeprefix("RELAY_WAVE ")) for s in lines if s.startswith("RELAY_WAVE ")]
    totals = [json.loads(s.removeprefix("RELAY_TOTAL ")) for s in lines if s.startswith("RELAY_TOTAL ")]
    if not rows or len(totals) != 1:
        raise ValueError("Incomplete Relay measurements")
    total = totals[0]
    if total["architecture"] != {"amd64": "X64", "arm64": "Arm64"}[arch]:
        raise ValueError("Unexpected load generator architecture")
    if not positive(total["seconds"]) or total["seconds"] < SECONDS:
        raise ValueError("Short measurement window")
    for i, row in enumerate(rows, 1):
        if (row["waves"] != i or row["bytes"] != MIB or len(row["controlMs"]) != 2
                or not all(positive(x) for x in [row["waveMs"], row["transferMs"], *row["controlMs"]])
                or row["transferMs"] > row["waveMs"] or max(row["controlMs"]) > row["waveMs"]):
            raise ValueError(f"Invalid Relay measurements in wave {i}")
    if total["waves"] != len(rows) or total["validatedPayloadBytes"] != len(rows) * MIB:
        raise ValueError("Relay totals do not match completed waves")
    if len(resources) < 3:
        raise ValueError("Insufficient container resource samples")
    waves = [r["waveMs"] for r in rows]
    echoes = [ms for r in rows for ms in r["controlMs"]]
    if sum(waves) > total["seconds"] * 1000:
        raise ValueError("Wave timings exceed the measurement window")
    return {
        "waves": len(rows),
        "seconds": total["seconds"],
        "validated_mib": total["validatedPayloadBytes"] / MIB,
        "overall_mib_s": len(rows) / total["seconds"],
        "transfer_mib_s": len(rows) * 1000 / sum(r["transferMs"] for r in rows),
        "wave_p50_ms": percentile(waves, 50),
        "wave_p95_ms": percentile(waves, 95),
        "control_samples": len(echoes),
        "control_p50_ms": percentile(echoes, 50),
        "control_p95_ms": percentile(echoes, 95),
        "container_samples": len(resources),
        "container_cpu_mean_pct": sum(r["cpu_pct"] for r in resources) / len(resources),
        "container_memory_max_mib": max(r["memory_mib"] for r in resources),
    }


def failures(metrics):
    failed = []
    for key, limit in LIMITS.items():
        direction, field = key.split("_", 1)
        value = metrics[field]
        if not positive(value) or (value < limit if direction == "min" else value > limit):
            failed.append(f"{key}={limit}, measured {value}")
    return failed


def sample(name):
    raw = subprocess.check_output(
        ["docker", "stats", "--no-stream", "--format", "{{json .}}", name], text=True, timeout=15)
    stats = json.loads(raw)
    memory = stats["MemUsage"].split("/")[0].strip()
    match = re.fullmatch(r"([0-9.]+)(B|KiB|MiB|GiB)", memory)
    if not match:
        raise ValueError(f"Unexpected memory reading: {memory}")
    mib = float(match[1]) * {"B": 1 / MIB, "KiB": 1 / 1024, "MiB": 1, "GiB": 1024}[match[2]]
    cpu = float(stats["CPUPerc"].removesuffix("%"))
    if not positive(mib) or not math.isfinite(cpu) or cpu < 0:
        raise ValueError("Invalid Docker resource sample")
    return {"cpu_pct": cpu, "memory_mib": mib}


def run(arch, container, url, certificate, dll):
    out = Path("build/relay-results")
    out.mkdir(parents=True, exist_ok=True)
    log = out / "workload.log"
    resources = []
    command = ["dotnet", dll, "--relay-container-soak", url, certificate, str(SECONDS)]
    with log.open("w") as output, subprocess.Popen(command, stdout=output, stderr=subprocess.STDOUT) as worker:
        start = time.monotonic()
        try:
            while worker.poll() is None:
                if time.monotonic() - start > SECONDS + 90:
                    raise TimeoutError("Relay workload timed out")
                resources.append({"elapsed_s": time.monotonic() - start, **sample(container)})
                try:
                    worker.wait(timeout=4)
                except subprocess.TimeoutExpired:
                    pass
        finally:
            if worker.poll() is None:
                worker.kill()
                worker.wait()
    lines = log.read_text().splitlines()
    if worker.returncode:
        raise RuntimeError(f"Relay workload exited with {worker.returncode}\n" + "\n".join(lines[-10:]))
    metrics = summarize(lines, arch, resources)
    failed = failures(metrics)
    status = "FAIL" if failed else "PASS"
    report = {"architecture": arch, "commit": os.getenv("GITHUB_SHA"), "status": status,
              "limits": LIMITS, "metrics": metrics, "failures": failed, "container": resources}
    (out / "report.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n")
    print("RELAY_METRICS", json.dumps(metrics))
    summary = [f"### Relay linux/{arch} · {status}", "", "| Metric | Result |", "|---|---:|"]
    summary.extend(f"| {key} | {value:.3f} |" for key, value in metrics.items())
    summary.extend(["", *failed, ""])
    if os.getenv("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as page:
            page.write("\n".join(summary))
    if failed:
        raise SystemExit("Performance gate failed: " + ", ".join(failed))


if __name__ == "__main__":
    run(*sys.argv[1:])
