import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import re


KINDS = {"operation=first-frame": "frame", "first_frame_presented": "frame",
         "operation=connect-start": "start", "connect_start": "start",
         "operation=first-frame-failure": "failure", "first_frame_failure": "failure",
         "operation=adaptive_path": "path", "adaptive_path": "path"}
EVENT = re.compile(r"(?:^|\s)(" + "|".join(KINDS) + r")(?=\s|$)")
ICE_EVENT = re.compile(r"(?:^|\s)(operation=)?ice_recovery_(agent|gather|description|nomination|quic)(?=\s|$)")
ICE_RESULTS = {"agent": {"unavailable", "failed", "timeout"},
               "gather": {"ready", "timeout", "no-usable-description", "failed"},
               "description": {"failed", "timeout"},
               "nomination": {"nominated", "failed", "timeout"}, "quic": {"staged", "failed", "timeout"}}
FIELD = re.compile(r"(?:^|\s)([a-z_]+)=([^\s]+)")
PATHS = {"DirectTcp", "DirectQuic", "PeerTcp", "PeerQuic", "Relay"}
DIRECT_PATHS = PATHS - {"Relay"}


def parse(line, event):
    fields = dict(FIELD.findall(line))
    token = fields["correlation_id"].lower()
    if not re.fullmatch(r"[0-9a-f]{32}", token):
        raise ValueError("invalid attempt identity")
    platform = "Windows" if event.startswith("operation=") else "Android"
    key = platform, token
    if KINDS[event] == "path":
        elapsed = int(fields["after_connect_ms"])
        video, control = fields["video_path"], fields["control_path"]
        if elapsed < 0 or video not in PATHS or control not in PATHS:
            raise ValueError("invalid path fields")
        return key, (elapsed, video, control)
    reconnect = fields["reconnect"].lower()
    if reconnect not in ("true", "false"):
        raise ValueError("invalid reconnect marker")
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


def summarize_path_changes(histories):
    changes = defaultdict(list)
    for history in histories:
        ordered = sorted(history, key=lambda row: row[0])
        for previous, current in zip(ordered, ordered[1:]):
            for index, channel in ((1, "video"), (2, "control")):
                if previous[index] != current[index]:
                    changes[channel, previous[index], current[index]].append(current[0])
    return [{"channel": channel, "from": source, "to": destination, "count": len(times),
             "observed_after_connect_ms": percentiles(times)}
            for (channel, source, destination), times in sorted(changes.items())]


def summarize_attempt_paths(keys, frames, path_history):
    channels = {"video": Counter(any_direct=0), "control": Counter(any_direct=0)}
    for key in keys:
        observed = [(video, control) for _, video, control in path_history.get(key, ())]
        if key in frames:
            observed.append(frames[key][3:5])
        for index, counts in enumerate(channels.values()):
            paths = {row[index] for row in observed}
            counts.update(paths)
            if paths & DIRECT_PATHS:
                counts["any_direct"] += 1
    return {"logged_starts": len(keys), **channels}


def summarize_first_direct_after_relay(group_frames, path_history):
    result = {}
    for index, channel in enumerate(("video", "control"), 1):
        times = []
        relay_at_first_frame = 0
        for key, frame in group_frames.items():
            if frame[index + 2] != "Relay":
                continue
            relay_at_first_frame += 1
            first_frame_ms = frame[1]
            observed = min((row[0] for row in path_history.get(key, ())
                            if row[0] >= first_frame_ms and row[index] in DIRECT_PATHS), default=None)
            if observed is not None:
                times.append(observed - first_frame_ms)
        result[channel] = {"relay_at_first_frame": relay_at_first_frame, "observed_upgrades": len(times),
                           "observed_after_first_frame_ms": percentiles(times)}
    return result


def main():
    parser = argparse.ArgumentParser(description="Summarize one scenario's observed Viewer first frames as JSON.")
    parser.add_argument("logs", nargs="+", type=Path, help="UTF-8 Viewer diagnostics or Android logcat exports")
    args = parser.parse_args()
    frames = {}
    starts = {}
    failures = {}
    path_history = defaultdict(dict)
    attempt_modes = {}
    ice_records = {}
    by_kind = {"frame": frames, "start": starts, "failure": failures}
    duplicates = 0
    for log in args.logs:
        with log.open(encoding="utf-8-sig") as lines:
            for number, line in enumerate(lines, 1):
                event = EVENT.search(line)
                if event is None:
                    ice = ICE_EVENT.search(line)
                    if ice is not None:
                        platform = "Windows" if ice.group(1) else "Android"
                        stage = ice.group(2)
                        fields = dict(FIELD.findall(line))
                        token = fields.get("correlation_id", "").lower()
                        attempt = fields.get("attempt", "")
                        result = fields.get("result")
                        if (not re.fullmatch(r"[0-9a-f]{32}", token) or
                                not re.fullmatch(r"[1-9][0-9]{0,18}", attempt) or result not in ICE_RESULTS[stage]):
                            parser.error(f"{log}:{number}: invalid ICE recovery record")
                        key = platform, token, attempt, stage
                        if key in ice_records and ice_records[key] != result:
                            parser.error(f"{log}:{number}: conflicting ICE recovery results")
                        duplicates += key in ice_records
                        ice_records[key] = result
                    continue
                if event.group(1) == "operation=connect-start" and " reconnect=" not in line:
                    continue
                try:
                    key, value = parse(line, event.group(1))
                except (KeyError, ValueError):
                    parser.error(f"{log}:{number}: invalid connection record")
                if KINDS[event.group(1)] == "path":
                    history = path_history[key]
                    duplicates += value in history
                    history[value] = None
                    continue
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
            group_frames = {key: row for key, row in frames.items() if key[0] == platform and row[0] == reconnect}
            rows = group_frames.values()
            group_starts = [key for key, row in starts.items() if key[0] == platform and row[0] == reconnect]
            reasons = Counter((row[1], row[2]) for key, row in failures.items()
                              if key[0] == platform and row[0] == reconnect and key not in frames)
            if not rows and not group_starts and not reasons:
                continue
            paths = Counter((row[3], row[4]) for row in rows)
            histories = {key: list(history) for key, history in path_history.items()
                         if key[0] == platform and attempt_modes.get(key) == reconnect}
            for key, (_, elapsed, _, video, control) in group_frames.items():
                history = histories.get(key)
                if history and all(sample[0] != elapsed for sample in history):
                    history.append((elapsed, video, control))
            groups.append({"platform": platform, "reconnect": reconnect, "observed_first_frames": len(rows),
                           "logged_starts": len(group_starts),
                           "starts_without_first_frame": sum(key not in frames for key in group_starts),
                           "starts_without_outcome": sum(key not in frames and key not in failures for key in group_starts),
                           "failures_without_first_frame": [{"stage": stage, "error_type": error, "count": count}
                                                            for (stage, error), count in sorted(reasons.items())],
                           "after_connect_ms": percentiles(row[1] for row in rows),
                           "attempt_ms": percentiles(row[2] for row in rows),
                           "attempts_with_path_samples": len(histories),
                           "paths_observed_on_logged_starts": summarize_attempt_paths(group_starts, frames, path_history),
                           "first_direct_after_relay_first_frame": summarize_first_direct_after_relay(group_frames, path_history),
                           "observed_path_changes": summarize_path_changes(histories.values()),
                           "first_frame_paths": [{"video": video, "control": control, "count": count}
                                                 for (video, control), count in sorted(paths.items())]})
    ice_counts = Counter((platform, stage, result) for (platform, _, _, stage), result in ice_records.items())
    print(json.dumps({"scope": "Observed connection records only", "duplicate_records": duplicates,
                      "ice_recovery_stages": [{"platform": platform, "stage": stage, "result": result, "count": count}
                                              for (platform, stage, result), count in sorted(ice_counts.items())],
                      "unassociated_path_records": sum(len(history) for key, history in path_history.items() if key not in attempt_modes),
                      "groups": groups}, indent=2))


if __name__ == "__main__":
    main()
