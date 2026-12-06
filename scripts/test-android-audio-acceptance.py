#!/usr/bin/env python3
"""Collect and summarize Android RelaxDesk audio acceptance logs over USB ADB."""
import argparse
import csv
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

TAGS = ("RelaxDesk", "RelaxDeskContinuity", "RelaxDeskAudioSample", "RelaxDeskAcceptance")
MARKERS = ("run-start", "steady-start", "steady-end", "switch-start", "switch-end", "run-end")
LINE = re.compile(r"^\s*(\d+(?:\.\d+)?)\s+\d+\s+\d+\s+\w\s+(\w+)\s*:\s*(.*)$")
PAIR = re.compile(r"(\w+)=([^\s]+)")


def device(args):
    return [args.adb, "-s", args.serial]


def check_device(args):
    command = device(args)
    state = subprocess.check_output([*command, "get-state"], text=True).strip()
    if state != "device":
        raise ValueError(f"ADB device is not ready: {state}")
    if args.serial.startswith("emulator-") and not args.allow_emulator:
        raise ValueError("Use a physical USB device, or pass --allow-emulator for fixture checks")


def marker(args, event):
    subprocess.run([*device(args), "shell", "log", "-t", "RelaxDeskAcceptance",
                    f"run={args.run}", f"event={event}"], check=True)


def record(args):
    check_device(args)
    if args.stop_file is not None and args.stop_file.exists():
        raise ValueError("Use a new stop-file path that does not already exist")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8") as log:
        command = [*device(args), "logcat", "-v", "epoch", "-T", "1", "-s", *TAGS]
        with subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT) as collector:
            try:
                marker(args, "run-start")
                print(f"Recording {args.run}. Use mark commands from a second terminal.", flush=True)
                until = time.monotonic() + args.seconds
                try:
                    while args.stop_file is None or not args.stop_file.exists():
                        remaining = until - time.monotonic()
                        if remaining <= 0:
                            break
                        try:
                            collector.wait(timeout=min(1, remaining))
                            raise RuntimeError("logcat exited before the requested interval")
                        except subprocess.TimeoutExpired:
                            continue
                except KeyboardInterrupt:
                    pass
                marker(args, "run-end")
                with args.output.open(encoding="utf-8", errors="replace") as capture:
                    end = time.monotonic() + 3
                    while time.monotonic() < end:
                        if any(f"run={args.run} event=run-end" in line for line in capture):
                            break
                        time.sleep(.05)
                    else:
                        raise RuntimeError("The final run marker was not captured")
            finally:
                if collector.poll() is None:
                    collector.terminate()
                    try:
                        collector.wait(5)
                    except subprocess.TimeoutExpired:
                        collector.kill()
                        collector.wait()


def read_events(lines):
    events = []
    for line in lines:
        match = LINE.match(line)
        if not match:
            continue
        stamp, tag, body = match.groups()
        time = float(stamp)
        if tag in ("RelaxDeskContinuity", "RelaxDeskAudioSample"):
            try:
                values = json.loads(body)
            except json.JSONDecodeError:
                continue
            if isinstance(values, dict):
                events.append((time, tag, values))
        elif tag == "RelaxDeskAcceptance":
            events.append((time, tag, dict(PAIR.findall(body))))
        elif tag == "RelaxDesk" and body.startswith(("audio_first_write ", "first_frame_presented ")):
            events.append((time, body.split()[0], dict(PAIR.findall(body))))
    return events


def counts(rows, key):
    # Counters restart on an authenticated session change.
    groups = {}
    for _, values in rows:
        group = groups.setdefault(values.get("correlation_id"), [])
        if key in values:
            group.append(values[key])
    return sum(g[-1] - g[0] for g in groups.values() if len(g) > 1)


def stats(values):
    values = sorted(value for value in values if value is not None and math.isfinite(value))
    if not values:
        return None
    return {"n": len(values), "min": round(values[0], 3),
            "median": round(values[(len(values) - 1) // 2], 3),
            "p95": round(values[math.ceil(.95 * len(values)) - 1], 3),
            "max": round(values[-1], 3)}


def window(events, start, end):
    rows = [(t, value) for t, tag, value in events if start <= t <= end and tag == "RelaxDeskContinuity"]
    audio = [(t, value) for t, tag, value in events if start <= t <= end and tag == "RelaxDeskAudioSample"]
    changes = [(t, value) for t, tag, value in events if start <= t <= end and tag == "audio_first_write"]
    prior_audio = [(t, value) for t, tag, value in events if t < start and tag == "audio_first_write"]
    before = max(prior_audio, default=(0, {}), key=lambda row: row[0])[1].get("transport")
    first_frames = [(t, value) for t, tag, value in events if start <= t <= end and tag == "first_frame_presented"]
    sessions = {r["correlation_id"] for _, r in rows + audio + changes + first_frames if r.get("correlation_id")}
    routes = list(dict.fromkeys((r.get("video_path"), r.get("control_path"), r.get("video_revision")) for _, r in rows))
    offsets = [r["estimated_submit_skew_ms"] for _, r in audio if r.get("estimated_submit_skew_ms") is not None]
    return {"seconds": round(end - start, 2), "session_ids": sorted(sessions), "first_frames": len(first_frames),
            "video_routes": routes, "continuity_samples": len(rows), "video_submissions_delta": counts(rows, "video_submissions"),
            "matched_pongs_delta": counts(rows, "matched_pongs"),
            "video_gap_ms": stats(r.get("max_video_gap_ms") for _, r in rows),
            "video_age_ms": stats(r.get("video_age_ms") for _, r in rows),
            "pong_age_ms": stats(r.get("pong_age_ms") for _, r in rows),
            "telemetry_gap_ms": stats((b[0] - a[0]) * 1000 for a, b in zip(rows, rows[1:])),
            "audio_transport_before": before,
            "audio_sample_gap_ms": stats((b[0] - a[0]) * 1000 for a, b in zip(audio, audio[1:])),
            "audio_transitions": [{"after_marker_s": round(t - start, 3), **r} for t, r in changes],
            "audio_sample_transports": list(dict.fromkeys(r.get("transport") for _, r in audio)),
            "audio_samples": len(audio),
            "correction_ppm": stats(r.get("correction_ppm") for _, r in audio),
            "device_timestamp_samples_max": max((r.get("device_timestamp_samples", 0) for _, r in audio), default=0),
            "estimated_submit_skew_ms": stats(offsets),
            "estimated_submit_skew_last_minus_first_ms": round(offsets[-1] - offsets[0], 3)
            if len(offsets) > 1 and len(sessions) == 1 and len({r.get("recovery_attempt") for _, r in audio}) == 1 else None}


def summarize(events, run):
    markers = {}
    for t, tag, values in events:
        if tag == "RelaxDeskAcceptance" and values.get("run") == run:
            event = values["event"]
            if event in markers:
                raise ValueError(f"Repeated marker {event}; use a new run ID for each case")
            markers[event] = t
    if not all(name in markers for name in ("run-start", "run-end")) or markers["run-start"] >= markers["run-end"]:
        raise ValueError("A complete run-start/run-end pair is required")
    report = {"run": run, "whole": window(events, markers["run-start"], markers["run-end"])}
    for phase in ("steady", "switch"):
        start, end = markers.get(phase + "-start"), markers.get(phase + "-end")
        if start is None and end is None:
            continue
        if start is None or end is None or not markers["run-start"] <= start < end <= markers["run-end"]:
            raise ValueError(f"Incomplete or out-of-order {phase} markers")
        measured = window(events, start, end)
        report[phase] = measured
        measured["checks"] = check_phase(phase, measured)
    return report


def check_phase(phase, measured):
    def below(field, limit):
        value = measured[field]
        return None if value is None else value["max"] <= limit

    sessions = measured["session_ids"]
    result = {
        "same_session": len(sessions) == 1 if sessions else None,
        "video_advanced": measured["video_submissions_delta"] > 0 if measured["continuity_samples"] > 1 else None,
        "control_advanced": measured["matched_pongs_delta"] > 0 if measured["continuity_samples"] > 1 else None,
        "video_gap_within_1s": below("video_gap_ms", 1000),
        "video_age_within_1s": below("video_age_ms", 1000),
        "control_age_within_8s": below("pong_age_ms", 8000),
        "control_heartbeat_coverage": measured["matched_pongs_delta"] >= max(1, int(measured["seconds"] / 5) - 2)
        if measured["continuity_samples"] > 2 and measured["seconds"] >= 15 else None,
        "telemetry_gap_within_8s": below("telemetry_gap_ms", 8000)
    }
    if phase == "steady":
        result["recorded_at_least_one_hour"] = measured["seconds"] >= 3600
        result["device_timestamps_observed"] = measured["device_timestamp_samples_max"] > 0 if measured["audio_samples"] else None
        result["audio_datagram_samples_only"] = measured["audio_sample_transports"] == ["QUIC-Datagram"] if measured["audio_samples"] else None
    else:
        audio_paths = [measured["audio_transport_before"]] + [row.get("transport") for row in measured["audio_transitions"]]
        result["one_datagram_fallback_and_return"] = audio_paths in (
            ["QUIC-Datagram", "TCP-TLS", "QUIC-Datagram"],
            ["QUIC-Datagram", "QUIC-Stream", "QUIC-Datagram"]
        ) if audio_paths[0] is not None else None
    return result


def physical_av(path):
    with path.open(newline="", encoding="utf-8-sig") as source:
        rows = [(float(row["video_ms"]), float(row["audio_ms"])) for row in csv.DictReader(source)]
    if not rows or any(not all(math.isfinite(v) and v >= 0 for v in row) for row in rows):
        raise ValueError("Use finite, nonnegative video_ms and audio_ms from a single synchronized recording")
    if any(b[0] <= a[0] or b[1] <= a[1] for a, b in zip(rows, rows[1:])):
        raise ValueError("Pulse rows must be time-ordered and paired one-for-one")
    skew = [audio - video for video, audio in rows]
    return {"audio_minus_video_ms": stats(skew), "absolute_ms": stats(abs(x) for x in skew),
            "last_minus_first_ms": round(skew[-1] - skew[0], 3),
            "duration_s": round((rows[-1][0] - rows[0][0]) / 1000, 3)}


def drop_cycle(args):
    check_device(args)
    if not args.drop_file.is_absolute() or args.drop_file.exists():
        raise ValueError("Use the acceptance Host's unused absolute drop-file path")

    def first_writes_after(event):
        with args.log.open(encoding="utf-8", errors="replace") as capture:
            events = read_events(capture)
        boundary = next((t for t, tag, row in events if tag == "RelaxDeskAcceptance" and
                         row.get("run") == args.run and row.get("event") == event), None)
        return [(t, row) for t, tag, row in events if boundary is not None and t > boundary
                and tag == "audio_first_write"]

    def wait_for_datagram_session():
        deadline = time.monotonic() + args.connect_timeout
        while time.monotonic() < deadline:
            writes = first_writes_after("run-start")
            if writes and writes[-1][1].get("transport") == "QUIC-Datagram":
                return writes[-1][1]["correlation_id"]
            time.sleep(1)
        raise RuntimeError("No QUIC Datagram audio first write after run-start")

    session = wait_for_datagram_session()
    time.sleep(10)
    marker(args, "switch-start")
    try:
        with args.drop_file.open("x", encoding="ascii"):
            pass
        try:
            time.sleep(20)
        finally:
            args.drop_file.unlink()

        deadline = time.monotonic() + 90
        while time.monotonic() < deadline:
            writes = first_writes_after("switch-start")
            if any(row.get("correlation_id") != session for _, row in writes):
                raise RuntimeError("Audio first write moved to a different session")
            if len(writes) >= 2:
                routes = [row.get("transport") for _, row in writes]
                if routes not in (["TCP-TLS", "QUIC-Datagram"], ["QUIC-Stream", "QUIC-Datagram"]):
                    raise RuntimeError(f"Unexpected audio transitions: {routes}")
                time.sleep(10)
                break
            time.sleep(1)
        else:
            raise RuntimeError("Timed out waiting for reliable audio and Datagram return")
    finally:
        marker(args, "switch-end")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    sub = cli.add_subparsers(dest="action", required=True)
    for action in ("record", "mark", "report", "drop-cycle"):
        parser = sub.add_parser(action)
        parser.add_argument("--run", required=True)
        if action != "report":
            parser.add_argument("--adb", default=shutil.which("adb") or "adb")
            parser.add_argument("--serial", required=True)
            parser.add_argument("--allow-emulator", action="store_true")
        if action == "record":
            parser.add_argument("--output", type=Path, required=True)
            parser.add_argument("--seconds", type=int, default=3900)
            parser.add_argument("--stop-file", type=Path, help="Finish after this new file is created by the operator")
        elif action == "mark":
            parser.add_argument("event", choices=MARKERS[1:-1])
        elif action == "drop-cycle":
            parser.add_argument("log", type=Path)
            parser.add_argument("--drop-file", type=Path, required=True)
            parser.add_argument("--connect-timeout", type=int, default=300)
        else:
            parser.add_argument("log", type=Path)
    sub.add_parser("physical-av").add_argument("csv", type=Path)
    args = cli.parse_args()
    if args.action != "physical-av" and not re.fullmatch(r"[A-Za-z0-9_-]{1,48}", args.run):
        cli.error("Use an ASCII run ID of 1–48 letters, digits, hyphens or underscores")
    if args.action == "record":
        if args.seconds <= 0:
            cli.error("--seconds must be positive")
        record(args)
    elif args.action == "mark":
        check_device(args)
        marker(args, args.event)
    elif args.action == "report":
        with args.log.open(encoding="utf-8", errors="replace") as source:
            print(json.dumps(summarize(read_events(source), args.run), indent=2))
    elif args.action == "drop-cycle":
        if args.connect_timeout <= 0:
            cli.error("--connect-timeout must be positive")
        drop_cycle(args)
    else:
        print(json.dumps(physical_av(args.csv), indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        sys.exit(str(error))
