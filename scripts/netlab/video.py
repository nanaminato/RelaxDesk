"""Summarize one VIDEO report per isolated N90 run, including setup traffic."""
import csv
import json
import math
from itertools import pairwise
from collections import deque
from pathlib import Path
import re
import sys

from analyze import decode


def traffic(records):
    # Include handshake, warmup, media, parity, control and retries in both
    # directions. Bound history to the sliding window even on a long soak.
    amounts = {2: 0, 3: 0}
    window = deque()
    count = rolling = peak = 0
    last = start = None
    for timestamp, src, _, _, _, payload, *_ in records:
        if start is None:
            start = timestamp
        # AF_PACKET delivery may be slightly out of order across CPUs.
        last = max(last or timestamp, timestamp)
        while window and window[0][0] <= last - 100_000_000:
            rolling -= window.popleft()[1]
        window.append((last, payload))
        rolling += payload
        peak = max(peak, rolling)
        amounts[src] += payload
        count += 1
    if not count or last <= start or min(amounts.values()) <= 0:
        raise ValueError("Empty or one-way trace")
    return count, amounts, peak, round((last - start) / 1e9, 3)


def minute_windows(presents, seconds):
    """Complete one-minute slices, clipping gaps to each window."""
    previous = 0
    for minute in range(seconds // 60):
        start = minute * 60000
        end = start + 60000
        times = [t for t in presents if start <= t < end]
        gaps = sorted(b - a for a, b in pairwise([start, *times, end]))
        # A gap crossing a minute boundary gets its 100 ms allowance only
        # once. Attribute just the frozen part overlapping this minute.
        frozen = 0
        for t in times:
            frozen += max(0, t - max(start, previous + 100))
            previous = t
        frozen += max(0, end - max(start, previous + 100))
        yield dict(minute=minute + 1, frames=len(times), p99=round(gaps[math.ceil(.99 * len(gaps)) - 1], 3),
                   freeze=round(frozen / 600, 3), worst=round(max(gaps), 3))


def refinement(lines, result):
    samples = {}
    limit = result['seconds'] // 2 * 24
    for line in lines:
        if not line.startswith("lab_sample "):
            continue
        _, seq, step, kind, size = line.split()
        if kind not in ("motion", "cached", "refresh") or int(seq) in samples:
            raise ValueError("Malformed refinement trace")
        samples[int(seq)] = int(step), kind, int(size)
    if not samples:
        return {}
    if any(seq not in samples for seq in result["stamps"]):
        raise ValueError("Missing source sample")
    motion = [step for step, kind, _ in samples.values() if kind == "motion" and step <= limit]
    if motion != list(range(1, limit + 1)):
        raise ValueError("Incomplete motion cycles")
    repeats = [n for step, kind, n in samples.values() if kind == "cached" and step <= limit]
    seen = {}
    stops = set()
    for seq, ms in zip(result["stamps"], result["presents"], strict=True):
        step, kind, _ = samples[seq]
        if step <= limit and step % 24 == 0:
            stops.add(step)
        if step <= limit and kind == "motion":
            seen[step] = ms
    gaps = sorted(b - a for (i, a), (j, b) in pairwise(seen.items())
                  if (i - 1) // 24 == (j - 1) // 24)
    return dict(moved=len(seen), source=limit, cached=len(repeats), cachedBytes=sum(repeats),
                motionP99=round(gaps[math.ceil(.99 * len(gaps)) - 1], 2) if gaps else None,
                stops=len(stops))


def check_weak_interval(times):
    if len(times) != 2 or not 22000 <= times[0] <= 22500 or not 1999 <= times[1] - times[0] <= 2500:
        raise ValueError("Incomplete weak network interval")


def summarize(log):
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    def one(prefix):
        items = [s for s in lines if s.startswith(prefix)]
        if len(items) != 1:
            raise ValueError(f"{log.name}: missing or ambiguous {prefix}")
        return items[0]
    if any(line.startswith("Traceback (most recent call last)") for line in lines):
        raise ValueError("NetLab process failed")
    result = json.loads(one("VIDEO ")[6:])
    if result['seconds'] > 16 and result.get('warmup') != (15 if result.get('blur') else 10):
        raise ValueError("Missing warmup")
    if (result['frames'] != len(result['presents']) or
            any(b < a for a, b in pairwise(result['presents']))):
        raise ValueError("Inconsistent presentation trace")
    if len(result['presents']) != len(result['stamps']) or ('warmup' in result and any(
            t < 0 or t > result["seconds"] * 1000 for t in result['presents'])):
        raise ValueError("Invalid measurement window")
    counters = json.loads(one('{"hopUpPackets"'))
    if not json.loads(one('{"packetCleanup"'))["packetCleanup"] or not min(
            counters["hopUpPackets"], counters["hopDownPackets"], counters["udp"]):
        raise ValueError(f"{log.name}: path or cleanup failed")
    trace = re.fullmatch(r"trace=([0-9a-f]{32}) packets=(\d+) drops=0 capped=False", one("trace="))
    if not trace:
        raise ValueError(f"{log.name}: incomplete capture")
    records, amounts, peak, span = traffic(decode(log.parent / "trace" / (trace[1] + ".bin")))
    if records != int(trace[2]):
        raise ValueError(f"{log.name}: invalid trace")
    if any(a >= b for a, b in zip(result['stamps'], result['stamps'][1:])):
        raise ValueError(f"{log.name}: repeated/out-of-order display")
    usb = "tabletLink=usb" in lines
    auto = result.get("autoPath", False)
    if auto and (not usb or not result.get("paths")):
        raise ValueError("Automatic path requires a wired tablet with path history")
    if usb and (not result.get("usbAtFirstRead") or
                (result["initialPath"] == "UDP" and any(result["usbAtFirstRead"].get(k, 0) <= 0
                                                        for k in ("Uploaded", "Received")))):
        raise ValueError("Missing USB bridge observations")
    stats = result["path"] or {}
    quic = stats.get("Quic") or {}
    frames = stats.get("Frames") or {}
    if not auto or result["paths"][-1]["path"] == "UDP":
        if not {"RttMicroseconds", "ReceiverQueueDrops"} <= quic.keys() or "MissingFrames" not in frames:
            raise ValueError("Missing QUIC statistics")
    row = dict(run=log.stem, profile=one("netem "), down=amounts[3], up=amounts[2],
               total=sum(amounts.values()), peak100ms=peak, traceSeconds=span,
               downDrops=counters['hopDownDrops'], upDrops=counters['hopUpDrops'],
               rttUs=quic.get("RttMicroseconds"),
               queueDrops=quic.get("ReceiverQueueDrops"),
               missing=frames.get("MissingFrames"), bps=result["settings"]["Bitrate"],
               sourceFps=result["settings"]["FramesPerSecond"])
    if usb:
        row["tabletLink"] = "usb"
    if auto and "controlMs" in result:
        times = sorted(result.pop("controlMs"))
        row["controlReplies"] = len(times)
        row["control95"] = times[math.ceil(.95 * len(times)) - 1] if times else None
    row.update((k, round(v, 3) if isinstance(v, float) else v)
               for k, v in result.items() if k not in ("path", "presents", "stamps", "settings", "surfaceSamples"))
    if "extraUdpDelayMs=30" in lines:
        row["profile"] += " extra_udp_delay_ms=30"
    row.update(refinement(lines, result))
    if "source" not in row:
        gaps = sorted(b - a for a, b in pairwise([0, *result['presents'], result['seconds'] * 1000]))
        row['p50'] = round(gaps[(len(gaps) - 1) // 2], 3)
        for threshold in (100, 250, 500):
            count = sum(g > threshold for g in gaps)
            row[f'over{threshold}PerMinute'] = round(count * 60 / result['seconds'], 2)
        if result['seconds'] >= 120:
            windows = list(minute_windows(result['presents'], result['seconds']))
            row['worstMinuteFreeze'] = max(w['freeze'] for w in windows)
            row['worstMinuteP99'] = max(w['p99'] for w in windows)
    if "weakTransitionsMs" in counters:
        times = counters["weakTransitionsMs"]
        check_weak_interval(times)
        row["profile"] += " weak_interval_ms=" + str(times)
        row["weakTransitionsMs"] = times
    if 'event' in counters:
        if counters["event"] == "refresh" and counters["eventLost"] != 16:
            raise ValueError("Incomplete timed bursts")
        if counters['eventErrors'] or counters['eventCount'] < 1:
            raise ValueError("Missing or failed UDP events")
        row.update({key: value for key, value in counters.items() if key.startswith("event")})
    return row


if __name__ == "__main__":
    if sys.argv[1:2] == ['--minutes']:
        log = Path(sys.argv[2])
        summary = summarize(log)
        video = next(json.loads(line[6:]) for line in log.read_text(encoding='utf-8-sig').splitlines()
                     if line.startswith('VIDEO '))
        rows = list(minute_windows(video['presents'], summary['seconds']))
        if not rows:
            raise ValueError("No full minute")
    else:
        rows = [summarize(Path(arg)) for arg in sys.argv[1:]]
    writer = csv.DictWriter(sys.stdout, fieldnames=list(dict.fromkeys(k for row in rows for k in row)), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
