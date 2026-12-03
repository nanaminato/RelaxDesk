import argparse
from collections import Counter
import json
from pathlib import Path
import re


KINDS = {"operation=first-frame": "frame", "first_frame_presented": "frame",
         "operation=connect-start": "start", "connect_start": "start",
         "operation=first-frame-failure": "failure", "first_frame_failure": "failure"}
EVENT = re.compile(r"(?:^|\s)(" + "|".join(KINDS) + r")(?=\s|$)")
FIELD = re.compile(r"(?:^|\s)([a-z_]+)=([^\s]+)")
PATHS = {"DirectTcp", "DirectQuic", "PeerTcp", "PeerQuic", "Relay"}


def parse(line, event):
    fields = dict(FIELD.findall(line))
    token = fields["correlation_id"].lower()
    reconnect = fields["reconnect"].lower()
    if not re.fullmatch(r"[0-9a-f]{32}", token) or reconnect not in ("true", "false"):
        raise ValueError("invalid attempt identity")
    platform = "Windows" if event.startswith("operation=") else "Android"
    key = platform, token
    if KINDS[event] == "start":
        return key, (reconnect == "true",)
    if KINDS[event] == "failure":
        stage, error = fields["stage"], fields["error_type"]
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", stage) or not re.fullmatch(r"[A-Za-z0-9_`]{1,96}", error):
            raise ValueError("invalid failure fields")
        return key, (reconnect == "true", stage, error)
    elapsed = int(fields["after_connect_ms"])
    attempt = int(fields["attempt_ms"])
    video, control = fields["video_path"], fields["control_path"]
    if not 0 <= elapsed <= attempt or video not in PATHS or control not in PATHS:
        raise ValueError("invalid first-frame fields")
    return key, (reconnect == "true", elapsed, attempt, video, control)


def percentiles(values):
    ordered = sorted(values)
    if not ordered:
        return None
    return {f"p{percentile}": ordered[(len(ordered) * percentile + 99) // 100 - 1]
            for percentile in (50, 95)}


def main():
    parser = argparse.ArgumentParser(description="Summarize one scenario's observed Viewer first frames as JSON.")
    parser.add_argument("logs", nargs="+", type=Path, help="UTF-8 Viewer diagnostics or Android logcat exports")
    args = parser.parse_args()
    frames = {}
    starts = {}
    failures = {}
    attempt_modes = {}
    by_kind = {"frame": frames, "start": starts, "failure": failures}
    duplicates = 0
    for log in args.logs:
        with log.open(encoding="utf-8-sig") as lines:
            for number, line in enumerate(lines, 1):
                event = EVENT.search(line)
                if event is None:
                    continue
                if event.group(1) == "operation=connect-start" and " reconnect=" not in line:
                    continue
                try:
                    key, value = parse(line, event.group(1))
                except (KeyError, ValueError):
                    parser.error(f"{log}:{number}: invalid connection record")
                records = by_kind[KINDS[event.group(1)]]
                if attempt_modes.setdefault(key, value[0]) != value[0]:
                    parser.error(f"{log}:{number}: conflicting reconnect markers for one connection attempt")
                if key in records:
                    if records[key] != value:
                        parser.error(f"{log}:{number}: conflicting records for one connection attempt")
                    duplicates += 1
                records[key] = value
    if not attempt_modes:
        parser.error("no connection records found")
    groups = []
    for platform in ("Windows", "Android"):
        for reconnect in (False, True):
            rows = [row for (source, _), row in frames.items() if source == platform and row[0] == reconnect]
            group_starts = [key for key, row in starts.items() if key[0] == platform and row[0] == reconnect]
            reasons = Counter((row[1], row[2]) for key, row in failures.items()
                              if key[0] == platform and row[0] == reconnect and key not in frames)
            if not rows and not group_starts and not reasons:
                continue
            paths = Counter((row[3], row[4]) for row in rows)
            groups.append({"platform": platform, "reconnect": reconnect, "observed_first_frames": len(rows),
                           "logged_starts": len(group_starts),
                           "starts_without_first_frame": sum(key not in frames for key in group_starts),
                           "starts_without_outcome": sum(key not in frames and key not in failures for key in group_starts),
                           "failures_without_first_frame": [{"stage": stage, "error_type": error, "count": count}
                                                            for (stage, error), count in sorted(reasons.items())],
                           "after_connect_ms": percentiles(row[1] for row in rows),
                           "attempt_ms": percentiles(row[2] for row in rows),
                           "first_frame_paths": [{"video": video, "control": control, "count": count}
                                                 for (video, control), count in sorted(paths.items())]})
    print(json.dumps({"scope": "Observed connection records only", "duplicate_records": duplicates, "groups": groups}, indent=2))


if __name__ == "__main__":
    main()
