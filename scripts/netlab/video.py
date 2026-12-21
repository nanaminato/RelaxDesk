"""Summarize one VIDEO report per isolated N90 run, including setup traffic."""
import csv
import json
import math
from itertools import pairwise
from pathlib import Path
import re
import sys

from analyze import decode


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


def summarize(log):
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    def one(prefix):
        items = [s for s in lines if s.startswith(prefix)]
        if len(items) != 1:
            raise ValueError(f"{log.name}: missing or ambiguous {prefix}")
        return items[0]
    result = json.loads(one("VIDEO ")[6:])
    if result['seconds'] > 16 and result.get('warmup') != 10:
        raise ValueError("Missing warmup")
    if len(result['presents']) != len(result['stamps']) or any(
            t < 0 or t > result["seconds"] * 1000 for t in result['presents']):
        raise ValueError("Invalid measurement window")
    counters = json.loads(one('{"hopUpPackets"'))
    if not json.loads(one('{"packetCleanup"'))["packetCleanup"] or not min(
            counters["hopUpPackets"], counters["hopDownPackets"], counters["udp"]):
        raise ValueError(f"{log.name}: path or cleanup failed")
    trace = re.fullmatch(r"trace=([0-9a-f]{32}) packets=(\d+) drops=0 capped=False", one("trace="))
    if not trace:
        raise ValueError(f"{log.name}: incomplete capture")
    amounts = {2: 0, 3: 0}
    records = 0
    for _, src, _, _, _, payload, *_ in decode(log.parent / "trace" / (trace[1] + ".bin")):
        amounts[src] += payload
        records += 1
    if records != int(trace[2]) or min(amounts.values()) <= 0:
        raise ValueError(f"{log.name}: invalid trace")
    if any(a >= b for a, b in zip(result['stamps'], result['stamps'][1:])):
        raise ValueError(f"{log.name}: repeated/out-of-order display")
    row = dict(run=log.stem, profile=one("netem "), down=amounts[3], up=amounts[2],
               total=sum(amounts.values()), downDrops=counters['hopDownDrops'], upDrops=counters['hopUpDrops'],
               rttUs=result["path"]["Quic"]["RttMicroseconds"],
               queueDrops=result["path"]["Quic"]["ReceiverQueueDrops"],
               missing=result["path"]["Frames"]["MissingFrames"], bps=result["settings"]["Bitrate"])
    row.update((k, round(v, 3) if isinstance(v, float) else v)
               for k, v in result.items() if k not in ("path", "presents", "stamps", "settings"))
    row.update(refinement(lines, result))
    if "source" not in row:
        row['over100PerMinute'] = round(result['over100'] * 60 / result['seconds'], 2)
    if 'event' in counters:
        if counters['eventErrors'] or counters['eventCount'] < 1:
            raise ValueError("Missing or failed UDP events")
        row.update({key: value for key, value in counters.items() if key.startswith("event")})
    return row


if __name__ == "__main__":
    rows = [summarize(Path(arg)) for arg in sys.argv[1:]]
    writer = csv.DictWriter(sys.stdout, fieldnames=list(dict.fromkeys(k for row in rows for k in row)), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
