"""Summarize one VIDEO report per isolated N90 run, including setup traffic."""
import csv
import json
from pathlib import Path
import re
import sys

from analyze import decode


def summarize(log):
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    def one(prefix):
        items = [s for s in lines if s.startswith(prefix)]
        if len(items) != 1:
            raise ValueError(f"{log.name}: missing or ambiguous {prefix}")
        return items[0]
    result = json.loads(one("VIDEO ")[6:])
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
    return row


if __name__ == "__main__":
    rows = [summarize(Path(arg)) for arg in sys.argv[1:]]
    writer = csv.DictWriter(sys.stdout, fieldnames=list(dict.fromkeys(k for row in rows for k in row)), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
