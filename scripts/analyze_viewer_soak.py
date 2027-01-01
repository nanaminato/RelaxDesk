"""Screen continuous Viewer samples for sustained growth. This cannot prove a leak."""
import hashlib
import json
import statistics
import sys
from pathlib import Path

METRICS = ("PrivateMemorySize64", "WorkingSet64", "hostPrivate", "HandleCount",
           "threads", "gdi", "user", "Windows", "Renderers", "Decoders", "Frames", "Callbacks")


def analyze(rows):
    previous = None
    for row in rows:
        for name in METRICS + ("pid", "hostPid", "Received", "Submitted", "ReadbackBytes", "BitmapFrames"):
            if type(row[name]) is not int or row[name] < 0:
                raise ValueError(f"Invalid {name}")
        if not all(row[k] for k in ("pid", "hostPid", "Submitted", *METRICS[:-2])):
            raise ValueError("Missing active process or resource")
        if row["ReadbackBytes"] or row["BitmapFrames"] or row["Received"] < row["Submitted"]:
            raise ValueError("Invalid hardware evidence")
        if previous is None:
            if not 0 <= row["elapsed"] <= 1:
                raise ValueError("Missing session start")
        elif (not 0 < row["elapsed"] - previous["elapsed"] <= 15
              or row["Submitted"] <= previous["Submitted"]
              or row["Received"] < previous["Received"]
              or any(row[k] != previous[k] for k in ("pid", "hostPid"))):
            raise ValueError("Discontinuous session")
        previous = row
    if not rows:
        raise ValueError("No samples")

    # Skip ten minutes of warmup. Compare complete ten-minute windows only.
    windows = [[] for _ in range(max(0, int(rows[-1]["elapsed"] // 600) - 1))]
    for row in rows:
        index = int(row["elapsed"] // 600) - 1
        if 0 <= index < len(windows):
            windows[index].append(row)
    review = []
    metrics = {}
    for key in METRICS:
        values = [statistics.median(row[key] for row in window) for window in windows]
        changes = [b - a for a, b in zip(values, values[1:])]
        if changes and values[-1] > values[0] and sum(x > 0 for x in changes) >= .75 * len(changes):
            review.append(key)
        metrics[key] = dict(medians=values, peak=max(row[key] for row in rows))
    return dict(elapsed=rows[-1]["elapsed"], windows=len(windows), metrics=metrics,
                growthReview=review, sufficientDuration=rows[-1]["elapsed"] >= 7200)


if __name__ == "__main__":
    source = Path(sys.argv[1]).read_bytes()
    result = analyze([json.loads(line[12:]) for line in source.decode("utf-8-sig").splitlines()
                      if line.startswith("soak_result ")])
    result["sha256"] = hashlib.sha256(source).hexdigest()
    print(json.dumps(result, allow_nan=False))
