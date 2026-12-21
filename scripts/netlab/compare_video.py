"""Compare one or more NetLab baseline/candidate log pairs without averaging away outliers."""
import csv
from pathlib import Path
import sys

from video import summarize


def compare(before, after):
    for key in ("device", "Width", "Height", "HardwareEncoded", "sourceFps", "seconds", "warmup", "profile", "event", "delay"):
        if before.get(key) != after.get(key):
            raise ValueError(f"Pair mismatch: {key}")
    if "source" in before or "source" in after:
        raise ValueError("Use motion-specific metrics for refinement runs")
    chart = bool(before.get("chartSamples"))
    if chart != bool(after.get("chartSamples")):
        raise ValueError("Chart mismatch")
    for row in (before, after):
        if row.get("budget") not in (0, 3, 6) or 'relativeAgeP99' not in row or 'decodeP99' not in row:
            raise ValueError("Expected video-soak report with known reservation and timing")
    if abs(before["bps"] / (100 - before["budget"]) - after["bps"] / (100 - after["budget"])) > .02:
        raise ValueError("Different overall bitrate targets")

    def change(field):
        return round(100 * (after[field] / before[field] - 1), 3) if before[field] else None

    def delta(field):
        return round(after[field] - before[field], 3)

    result = dict(baseline=before["run"], candidate=after["run"], seconds=before["seconds"],
                  bytesPct=change("total"), freezePoints=delta("freeze"), freezePct=change("freeze"),
                  fpsDelta=delta("fps"), p95Ms=delta("p95"), p99Ms=delta("p99"),
                  ageP99Ms=delta("relativeAgeP99"), decodeP99Ms=delta("decodeP99"),
                  worstMs=delta("max"), longGapsPerMin=delta("over100PerMinute"),
                  eventLostDelta=after.get("eventLost", 0)-before.get("eventLost", 0),
                  eventDelayedDelta=after.get("eventDelayed", 0)-before.get("eventDelayed", 0))
    result["within3Pct"] = abs(after["total"] - before["total"]) * 100 <= before["total"] * 3
    if "peak100ms" in before and "peak100ms" in after:
        result["peak100msPct"] = change("peak100ms")
    if chart:
        result.update(lumaDelta=delta("chartLuma"), colorDelta=delta("chartColor"),
                      lumaPct=change("chartLuma"), colorPct=change("chartColor"))
    return result


if __name__ == "__main__":
    paths = list(map(Path, sys.argv[1:]))
    if not paths or len(paths) % 2:
        raise SystemExit("compare_video.py baseline.log candidate.log [baseline.log candidate.log ...]")
    rows = [compare(summarize(a), summarize(b)) for a, b in zip(paths[::2], paths[1::2])]
    output = csv.DictWriter(sys.stdout, fieldnames=list(dict.fromkeys(k for row in rows for k in row)), lineterminator="\n")
    output.writeheader()
    output.writerows(rows)
