"""Summarize camera-frame annotations for a matched RelaxDesk and MSTSC run."""

import argparse
import csv
import json
import math
import statistics
from pathlib import Path


def summarize(path, fps, timeout_ms):
    frame_ms = 1000 / fps
    trials = {"relaxdesk": [], "mstsc": []}
    with path.open(encoding="utf-8-sig", newline="") as source:
        rows = csv.DictReader(source, strict=True)
        if rows.fieldnames != ["mode", "trial", "trigger_frame", "response_frame"]:
            raise ValueError("Expected columns: mode,trial,trigger_frame,response_frame")
        for row in rows:
            try:
                if None in row or None in row.values():
                    raise ValueError("Incorrect column count")
                if row["mode"] not in trials:
                    raise ValueError("Expected mode relaxdesk or mstsc")
                samples = trials[row["mode"]]
                if int(row["trial"]) != len(samples) + 1:
                    raise ValueError("Trials must be consecutive within each mode, starting at 1")
                trigger = int(row["trigger_frame"])
                if trigger < 0:
                    raise ValueError("Trigger frame index must be nonnegative")
                response = row["response_frame"].strip()
                latency = None if not response else (int(response) - trigger) * 1000 / fps
                if latency is not None and not 0 <= latency <= timeout_ms:
                    raise ValueError("Response must follow the trigger and fall within the timeout")
                samples.append(latency)
            except (ValueError, OverflowError) as error:
                raise ValueError(f"Line {rows.line_num}: {error}") from error

    if len(trials["relaxdesk"]) != len(trials["mstsc"]) or len(trials["mstsc"]) < 30:
        raise ValueError("Each mode needs the same number of trials and at least 30 attempts")

    result = {"capture_fps": fps, "frame_interval_ms": frame_ms, "timeout_ms": timeout_ms, "modes": {}}
    for mode, samples in trials.items():
        measured = sorted(value for value in samples if value is not None)
        result["modes"][mode] = {
            "attempts": len(samples),
            "responses": len(measured),
            "timeouts": len(samples) - len(measured),
            "response_p50_ms": statistics.median(measured) if measured else None,
            "response_p95_ms": measured[math.ceil(0.95 * len(measured)) - 1] if measured else None,
        }
    return result


def positive_number(value):
    number = float(value)
    if not math.isfinite(number) or number <= 0:
        raise argparse.ArgumentTypeError("Expected a positive finite number")
    return number


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("annotations", type=Path)
    parser.add_argument("--fps", required=True, type=positive_number, help="Original capture frames per second")
    parser.add_argument("--timeout-ms", type=positive_number, default=1000)
    args = parser.parse_args()
    try:
        print(json.dumps(summarize(args.annotations, args.fps, args.timeout_ms), indent=2, allow_nan=False))
    except (OSError, ValueError, csv.Error) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
