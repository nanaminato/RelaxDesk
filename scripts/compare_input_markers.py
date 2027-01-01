"""Validate each software input-to-submission clock pair before comparing viewers."""
import csv
import json
import math
import sys
from pathlib import Path

from compare_viewer_samples import compare


def validate(lines, client, pid):
    result, = [json.loads(line.removeprefix("input_result ")) for line in lines if line.startswith("input_result ")]
    samples = [line.split()[1:] for line in lines if line.startswith("input_sample ")]
    if (result["client"] != client or result["pid"] != pid or result["renderer"] != "d3d11"
            or result["count"] != 100 or result["warmup"] != 10 or len(samples) != 110
            or any(result[key] != 0 for key in ("timeouts", "missing", "duplicates", "full_frame_readback_bytes"))
            or result["submitted"] < 111 or result["roi_bytes"] != result["submitted"] * 768
            or type(result["frequency"]) is not int or result["frequency"] <= 0):
        raise ValueError("Invalid input, process or readback evidence")
    previous, frame = 0, 0
    values = []
    for expected, sample in enumerate(samples, 1):
        marker, t0, t1, sequence = map(int, sample)
        if marker != expected or sequence <= frame or not previous < t0 < t1:
            raise ValueError("Lost, duplicated or misordered marker")
        if expected > 10:
            values.append((t1 - t0) * 1000 / result["frequency"])
        previous, frame = t1, sequence
    p95 = sorted(values)[94]
    if not math.isclose(p95, result["p95_ms"], abs_tol=.00011):
        raise ValueError("Clock samples disagree with reported P95")
    return p95


def evaluate(folder, count):
    if count not in (3, 6):
        raise ValueError("Expected three or six paired rounds")
    with (folder / "processes.csv").open(encoding="utf-8-sig") as f:
        rows = list(csv.DictReader(f))
    expected = [(i, client) for i in range(1, count + 1)
                for client in (("wpf", "avalonia") if i % 2 else ("avalonia", "wpf"))]
    if [(int(row["Round"]), row["Client"]) for row in rows] != expected:
        raise ValueError("Unpaired or reordered runs")
    samples = {}
    for row, (i, client) in zip(rows, expected):
        if int(row["ExitCode"]) != 0:
            raise ValueError("Viewer exited unsuccessfully")
        lines = (folder / f"{i}-{client}.log").read_text(encoding="utf-8-sig").splitlines()
        samples[i, client] = validate(lines, client, int(row["Pid"]))
    pairs = [(samples[i, "wpf"], samples[i, "avalonia"]) for i in range(1, count + 1)]
    metric = "software_input_to_submission_p95_ms"
    return dict(metric=metric, pairs=pairs, **compare(metric, pairs))


if __name__ == "__main__":
    root = Path(sys.argv[1])
    result = evaluate(root, int(sys.argv[2]))
    (root / "input-comparison.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(result)
