import argparse
from collections import Counter
import json
from pathlib import Path
import re


EVENT = re.compile(r"(?:^|\s)(operation=first-frame|first_frame_presented)(?=\s|$)")
FIELD = re.compile(r"(?:^|\s)([a-z_]+)=([^\s]+)")
PATHS = {"DirectTcp", "DirectQuic", "PeerTcp", "PeerQuic", "Relay"}


def parse(line, event):
    fields = dict(FIELD.findall(line))
    token = fields["correlation_id"].lower()
    elapsed = int(fields["after_connect_ms"])
    attempt = int(fields["attempt_ms"])
    reconnect = fields["reconnect"].lower()
    video, control = fields["video_path"], fields["control_path"]
    if (not re.fullmatch(r"[0-9a-f]{32}", token) or not 0 <= elapsed <= attempt
            or reconnect not in ("true", "false") or video not in PATHS or control not in PATHS):
        raise ValueError("invalid first-frame fields")
    platform = "Windows" if event == "operation=first-frame" else "Android"
    return (platform, token), (reconnect == "true", elapsed, attempt, video, control)


def percentiles(values):
    ordered = sorted(values)
    return {f"p{percentile}": ordered[(len(ordered) * percentile + 99) // 100 - 1]
            for percentile in (50, 95)}


def main():
    parser = argparse.ArgumentParser(description="Summarize one scenario's observed Viewer first frames as JSON.")
    parser.add_argument("logs", nargs="+", type=Path, help="UTF-8 Viewer diagnostics or Android logcat exports")
    args = parser.parse_args()
    frames = {}
    duplicates = 0
    for log in args.logs:
        with log.open(encoding="utf-8-sig") as lines:
            for number, line in enumerate(lines, 1):
                event = EVENT.search(line)
                if event is None:
                    continue
                try:
                    key, value = parse(line, event.group(1))
                except (KeyError, ValueError):
                    parser.error(f"{log}:{number}: invalid first-frame record")
                if key in frames:
                    if frames[key] != value:
                        parser.error(f"{log}:{number}: conflicting records for one connection attempt")
                    duplicates += 1
                frames[key] = value
    if not frames:
        parser.error("no first-frame records found")
    groups = []
    for platform in ("Windows", "Android"):
        for reconnect in (False, True):
            rows = [row for (source, _), row in frames.items() if source == platform and row[0] == reconnect]
            if not rows:
                continue
            paths = Counter((row[3], row[4]) for row in rows)
            groups.append({"platform": platform, "reconnect": reconnect, "observed_first_frames": len(rows),
                           "after_connect_ms": percentiles(row[1] for row in rows),
                           "attempt_ms": percentiles(row[2] for row in rows),
                           "first_frame_paths": [{"video": video, "control": control, "count": count}
                                                 for (video, control), count in sorted(paths.items())]})
    print(json.dumps({"scope": "Observed first frames only", "duplicate_records": duplicates, "groups": groups}, indent=2))


if __name__ == "__main__":
    main()
