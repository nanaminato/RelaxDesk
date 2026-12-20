"""Summarize isolated N90 header records. Never infer application RTT from a TCP ACK."""
from collections import Counter, defaultdict
import csv
import io
from zipfile import ZipFile
import json
from math import ceil
from pathlib import Path
import re
import struct
import sys


def decode(path):
    # ns, source address suffix, IP protocol, ports, payload length, seq, ack, flags.
    return struct.iter_unpack("!QBBHHHIIB", path if isinstance(path, bytes) else path.read_bytes())


def summarize(path, flows):
    ports = {v["port"]: k.split(".")[0] for k, v in flows.items() if k.endswith(".0")}
    pending = defaultdict(list)
    times = defaultdict(list)
    size = Counter()
    largest = Counter()
    data = Counter()
    for ns, src, proto, sport, dport, length, seq, ack, flags in decode(path):
        channel = ports.get(sport if src == 2 else dport, "udp" if proto == 17 else "?")
        key = f"{channel}.{int(src == 3)}"
        if length:
            data[key] += 1
            size[key] += length
            largest[key] = max(largest[key], length)
        if proto != 6:
            continue
        opposite = f"{channel}.{int(src == 2)}"
        if flags & 16:
            waiting = pending[opposite]
            while waiting and (ack - waiting[0][0]) % (1 << 32) < 1 << 31:
                _, sent = waiting.pop(0)
                times[opposite].append((ns - sent) / 1e6)
        if length:
            pending[key].append(((seq + length) % (1 << 32), ns))

    for key in sorted(data):
        samples = sorted(times[key])
        p95 = round(samples[ceil(.95 * len(samples)) - 1], 2) if samples else None
        yield dict(flow=key, packets=data[key], payload=size[key], maxSegment=largest[key],
                   retrans=flows.get(key, {}).get("retrans"), captureToAckP95=p95,
                   over150ms=sum(t >= 150 for t in samples))


def reports(log, folder):
    trace = None
    for line in Path(log).read_text(encoding="utf-8-sig").splitlines():
        if match := re.match(r"trace=([0-9a-f]{32}) ", line):
            trace = match[1]
        if trace and line.startswith('{"hopUpPackets"'):
            metrics = json.loads(line)
            for row in summarize(Path(folder) / (trace + ".bin"), metrics["flows"]):
                yield dict(trace=trace, **row)
            trace = None


def verify(archive):
    """Recompute the per-flow CSV directly from headers and TCP_INFO."""
    with ZipFile(archive) as data:
        def rows(name):
            return csv.DictReader(io.StringIO(data.read(f"netlab2-{name}.csv").decode("utf-8")))

        flows = json.loads(data.read("flows.json"))
        expected = defaultdict(list)
        for row in rows("segments"):
            expected[row.pop("trace")].append(row)
        seen = set()
        for table in ("matrix", "sessions"):
            for item in rows(table):
                trace = item["trace"]
                raw = data.read("trace/" + trace + ".bin")
                if (trace in seen or len(raw) != 25 * int(item["packets"]) or not raw
                        or item["drops"] != "0" or item["capped"] != "False"):
                    raise ValueError(f"Incomplete or duplicate capture {trace}")
                seen.add(trace)
                actual = [{k: "" if v is None else str(v) for k, v in row.items()}
                          for row in summarize(raw, flows[trace])]
                if actual != expected[trace]:
                    raise ValueError(f"Segment summary mismatch {trace}")
        if not seen or seen != flows.keys() or seen != expected.keys():
            raise ValueError("Unmatched traces")
        print(f"Verified {len(seen)} captures and {sum(map(len, expected.values()))} flow summaries")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--verify"]:
        verify(sys.argv[2])
    else:
        for result in reports(*sys.argv[1:]):
            print(json.dumps(result))
