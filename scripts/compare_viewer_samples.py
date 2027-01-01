"""Compare ordered, paired synthetic GPU runs. No release eligibility decisions."""
import csv
import json
import math
import statistics
import sys
from pathlib import Path

COMMON = ("fps", "decode_p95_ms", "cpu_ms_per_second", "private_bytes_median")
EXTRA = ("video_submit_latency_p95_ms", "frame_interval_p95_ms")


def tolerance(metric, base):
    if metric == "software_input_to_submission_p95_ms":
        return 5
    if metric == "drop_percentage_points":
        return .2
    if metric == "fps":
        return base * .01
    if metric == "cpu_ms_per_second":
        return max(5, base * .1)
    if metric == "private_bytes_median":
        return 30 * 1024**2
    return 1


def compare(metric, pairs, *, limit=tolerance):
    if not pairs or any(type(x) not in (float, int) or not math.isfinite(x) or x < 0 or
                        (metric == "fps" and x == 0) for pair in pairs for x in pair):
        return {"status": "INCONCLUSIVE", "reason": "missing or invalid samples"}
    bases = [base for base, _ in pairs]
    limits = [limit(metric, b) for b in bases]
    deltas = [(b - c if metric == "fps" else c - b) for b, c in pairs]
    margins = [d - t for d, t in zip(deltas, limits)]
    passed = sum(m <= 0 for m in margins)
    stable = max(bases) - min(bases) <= limit(metric, statistics.median(bases))
    status = "INCONCLUSIVE"
    if stable and len(pairs) == 3 and passed == 3:
        status = "PASS"
    elif stable and len(pairs) == 6:
        if statistics.median(margins) <= 0 and passed >= 5:
            status = "PASS"
        elif statistics.median(margins) > 0 and passed <= 2:
            status = "FAIL"
    return dict(status=status, baselineStable=stable, passed=passed, deltas=deltas, limits=limits)


def load(folder, role):
    def read(name):
        return json.loads((folder / name).read_text(encoding="utf-8-sig"))

    data = read("summary.json")["gpu"]
    if data["terminal_result"] != "PASS_EXIT_0":
        raise ValueError("missing terminal success")
    values = data["viewer"]
    lines = (folder / "gpu/video.txt").read_text(encoding="utf-8-sig", errors="replace").splitlines()
    records = [json.loads(line.removeprefix("viewer_result ")) for line in lines if line.startswith("viewer_result ")]
    if role == "A":
        if records:
            raise ValueError("baseline A unexpectedly reports candidate instrumentation")
    else:
        result, = records
        viewer, = [p for p in read("gpu/processes.json") if p["Role"] == "viewer"]
        if (result["pid"] != viewer["ProcessId"] or result["client"] != ("avalonia" if role == "C" else "wpf")
                or result["scenario"] != "gpu" or result["renderer"] != "d3d11"
                or result["submitted"] != values["gpu_frames"] or result["received"] != values["received_frames"]):
            raise ValueError("mismatched process or presentation evidence")
    if not (0 < values["gpu_frames"] <= values["received_frames"] and
            values["cpu_frames"] == values["full_frame_readback_bytes"] == 0):
        raise ValueError("invalid hardware submission evidence")
    return {**values, **data["resources"]["viewer"]}


def compare_replay(rows, scene, count):
    """Validate pair identities and compare one fixed-rate clip in isolation."""
    expected = {"static": 1800, "scroll": 3600, "motion": 3600}[scene]
    samples = {}
    hashes = set()
    for row in rows:
        if row["Scene"] != scene:
            continue
        key = (int(row["Round"]), row["Client"])
        digest = row["Hash"]
        if len(digest) != 64 or any(c not in "0123456789ABCDEF" for c in digest):
            raise ValueError("invalid replay hash")
        hashes.add(digest)
        submitted = int(row["Submitted"])
        if key in samples or int(row["Expected"]) != expected or not 0 < submitted <= expected:
            raise ValueError("duplicate or invalid replay sample")
        values = {metric: float(row[metric]) for metric in
                  ("decode", "video_submit_latency", "frame_interval", "schedule_late")}
        if not all(math.isfinite(v) and v >= 0 for v in values.values()):
            raise ValueError("invalid timing evidence")
        values["drop_percentage_points"] = 100 * (expected - submitted) / expected
        if scene != "static":
            values["fps"] = submitted / 60
        samples[key] = values

    rounds = range(1, count + 1)
    if len(hashes) != 1 or set(samples) != {(i, role) for i in rounds for role in ("wpf", "avalonia")}:
        raise ValueError("mismatched clip or incomplete replay pair")
    metrics = {}
    for metric in samples[1, "wpf"]:
        if metric != "schedule_late":
            metrics[metric] = compare(metric, [(samples[i, "wpf"][metric], samples[i, "avalonia"][metric])
                                               for i in rounds])
    statuses = {result["status"] for result in metrics.values()}
    status = "FAIL" if "FAIL" in statuses else "PASS" if statuses == {"PASS"} else "INCONCLUSIVE"
    return dict(scene=scene, hash=hashes.pop(), status=status, rounds=count,
                retest=count == 3 and status == "INCONCLUSIVE", metrics=metrics)


def replay(root, scene, count):
    with (root / "replay.csv").open(encoding="utf-8-sig", newline="") as stream:
        result = compare_replay(csv.DictReader(stream), scene, count)
    (root / f"{scene}-comparison.json").write_text(json.dumps(result, indent=2), encoding="utf-8")


def run(root, count):
    samples = [{r: load(root / f"{i}-{r}", r) for r in "ABC"} for i in range(1, count + 1)]
    results = {}
    with (root / "rounds.csv").open("w", newline="", encoding="utf-8") as stream:
        writer = csv.writer(stream)
        writer.writerow(["round", "role", "received_frames", "gpu_frames", *COMMON, *EXTRA])
        for i, sample in enumerate(samples, 1):
            for role, values in sample.items():
                writer.writerow([i, role, values["received_frames"], values["gpu_frames"],
                                 *(values.get(m) for m in COMMON + EXTRA)])
    markdown = ["# Windows GPU fixed-budget samples", "", "These samples cannot qualify WPF for deprecation.", "",
                "| Pair | Metric | Median degradation | Result |", "|---|---|---:|---|"]
    for base, candidate in ("AB", "BC", "AC"):
        for metric in COMMON + (EXTRA if base == "B" else ()):
            result = compare(metric, [(s[base].get(metric), s[candidate].get(metric)) for s in samples])
            key = f"{candidate}-{base}"
            results[f"{key}/{metric}"] = result
            delta = f'{statistics.median(result["deltas"]):.4g}' if "deltas" in result else "missing"
            markdown.append(f'| {key} | {metric} | {delta} | {result["status"]} |')
    statuses = {r["status"] for r in results.values()}
    status = "FAIL" if "FAIL" in statuses else "PASS" if statuses == {"PASS"} else "INCONCLUSIVE"
    report = dict(status=status, rounds=count, retest=count == 3 and status == "INCONCLUSIVE", metrics=results)
    (root / "comparison.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    (root / "summary.md").write_text("\n".join(markdown) + "\n", encoding="utf-8")


if __name__ == "__main__":
    if sys.argv[1] == "--replay":
        replay(Path(sys.argv[2]), sys.argv[3], int(sys.argv[4]))
    else:
        run(Path(sys.argv[1]), int(sys.argv[2]))
