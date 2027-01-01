"""Inspect real Viewer submissions and loopback impairment evidence per phase."""
import json
import math
import sys
from collections import Counter
from pathlib import Path

PROFILES = {"files": (250000, 60, .02), "B": (250000, 60, .02), "C": (100000, 100, .05), "outage": (250000, 0, 1)}
PHASES = {"baseline": 12, "impaired": 45, "recovery": 42}


def gaps(begin, end, times):
    edges = [begin, *times, end]
    return max(b - a for a, b in zip(edges, edges[1:]))


def traffic(row):
    before, after = row["before"], row["after"]
    def totals(snapshot):
        values = Counter()
        for relay in snapshot["udp"]:
            for key in ("endpoint", "host"):
                if not relay[key].startswith("127.0.0.1:"):
                    raise ValueError("Non-loopback fixture")
            for key in ("DownstreamBytes", "UpstreamBytes", "ReceivedPackets", "Dropped", "DelayQueueDrops",
                        "DelayedPackets", "QueueMs", "ChargedBytes"):
                values[key] += relay[key]
        values["tcp"] = snapshot["tcp"]["DownstreamBytes"]
        values["tcpCharged"] = snapshot["tcp"]["ChargedBytes"]
        values["budget"] = snapshot["ChargedBytes"]
        values["waitMs"] = snapshot["WaitMs"]
        return values
    delta = totals(after)
    delta.subtract(totals(before))
    if any(not math.isfinite(x) or x < 0 for x in delta.values()):
        raise ValueError("Invalid relay counters")
    return delta


def file_evidence(job, begin, end):
    total = 4 * 1024 * 1024
    if job["verified"] is not True or job["CompletedBytes"] != total:
        raise ValueError("Missing receiver file verification")
    last, previous, completion, moved = begin, 0, None, 0
    for sample in job["progress"]:
        ms, value = sample["ms"], sample["CompletedBytes"]
        if (not 0 < ms - last <= 2500 or not previous <= value <= total or
                sample["TotalBytes"] != total or sample["Failed"]):
            raise ValueError("Invalid progress sample")
        if value > previous and ms <= end:
            moved += 1
        if sample["Completed"] == 1 and completion is None:
            completion = ms - begin
        last, previous = ms, value
    if completion is None or moved < 2:
        raise ValueError("Missing progress during impairment")
    return dict(completionMs=completion, activeSamples=moved, verifiedBytes=total)


def control_evidence(row, failures, coverage):
    samples = row.get("controlSamples", [])
    name = row["phase"]
    if not samples:
        coverage.append(name + " missing control proxy samples")
        return None
    if any(s["Closed"] or s["hostExited"] for s in samples):
        failures.append(name + " original TCP control closed or Host exited")
    times = [s["ms"] for s in samples]
    if (not all(math.isfinite(t) and row["begin"] <= t <= row["end"] for t in times)
            or any(b < a for a, b in zip(times, times[1:]))):
        raise ValueError("Invalid control sample clock")
    if gaps(row["begin"], row["end"], times) > 2500:
        coverage.append(name + " sparse control proxy samples")
    result = {}
    for key in ("UpstreamBytes", "DownstreamBytes"):
        values = [s[key] for s in samples]
        if any(type(v) is not int or v < 0 for v in values) or any(b < a for a, b in zip(values, values[1:])):
            raise ValueError("Invalid control byte counters")
        changed = [s["ms"] for previous, s in zip(values, samples[1:]) if s[key] > previous]
        result[key] = values[-1] - values[0]
        result[key + "IdleMs"] = gaps(row["begin"], row["end"], changed)
    return result


def quality_seconds(frames, begin, seconds):
    # Median submitted tier per second, without extrapolating across freezes.
    buckets = [[] for _ in range(seconds)]
    for frame in frames:
        second = int((frame["ms"] - begin) / 1000)
        if second >= seconds:
            continue
        tier = (frame["Width"], frame["Height"], frame["quality"]["FramesPerSecond"], frame["quality"]["Bitrate"])
        if any(type(value) is not int or value <= 0 for value in tier):
            raise ValueError("Invalid video tier")
        buckets[second].append(tier)
    return [sorted(group)[len(group) // 2] if group else None for group in buckets]


def analyze(rows):
    if [r["phase"] for r in rows] != list(PHASES):
        raise ValueError("Missing or unordered phases")
    profile, viewer = rows[0]["networkProfile"], rows[0]["viewerVariant"]
    chart = rows[0].get("chart", False)
    rate, delay, loss = PROFILES[profile]
    failures, coverage, phases = [], [], {}
    previous = None
    seen = set()
    for row in rows:
        name, begin, end = row["phase"], row["begin"], row["end"]
        duration = (end - begin) / 1000
        if (not PHASES[name] - .05 <= duration <= PHASES[name] + 1 or
                previous is not None and begin != previous or
                row.get("chart", False) != chart or row["networkProfile"] != profile or row["viewerVariant"] != viewer):
            raise ValueError("Invalid phase boundary or identity")
        previous = end
        samples = row["samples"]
        if (any(not begin <= s["ms"] <= end for s in samples) or
                any(a["ms"] > b["ms"] for a, b in zip(samples, samples[1:]))):
            raise ValueError("Sample outside phase")
        frames = [s for s in samples if "Sequence" in s]
        pongs = [s for s in samples if "rtt" in s]
        if len(frames) < 2 or len(pongs) < 2:
            failures.append(name + " missing presentation or control")
        if gaps(begin, end, [p["ms"] for p in pongs]) > 11000:
            failures.append(name + " lost control heartbeat")
        if gaps(begin, end, [f["ms"] for f in frames]) > 11000:
            failures.append(name + " stalled presentation")
        if any(not s["hardware"] or not s["sameSession"] or s["codec"] != "H264" for s in frames):
            failures.append(name + " hardware or control session changed")
        paths = Counter()
        routes = []
        for f in frames:
            identity = (f["revision"], f["VideoGeneration"], f["Sequence"])
            if identity in seen:
                failures.append(name + " repeated submission")
            seen.add(identity)
            paths[f["transport"]] += f["bytes"]
            route = dict(video=f["transport"], control=f.get("control"), revision=f["revision"])
            if not routes or routes[-1]["path"] != route:
                routes.append(dict(offsetMs=f["ms"] - begin, path=route))
            if not f["quality"] or min(f["Width"], f["Height"], f["bytes"]) <= 0:
                raise ValueError("Missing frame evidence")
        delta = traffic(row)
        if (set(paths) - {"UDP", "TCP/TLS"} or delta["DownstreamBytes"] < .8 * paths["UDP"]
                or delta["tcp"] < .8 * paths["TCP/TLS"]):
            coverage.append(name + " unaccounted media")
        if name == "impaired":
            packets = delta["ReceivedPackets"]
            if (not row["after"]["impaired"] or not delta["Dropped"] or packets < 10 or
                    abs(delta["Dropped"] / packets - loss) > max(.015, 4 * math.sqrt(loss * (1-loss) / packets)) or
                    delta["DelayQueueDrops"] or delta["budget"] > rate * (duration + .1) or
                    abs(delta["budget"] - delta["ChargedBytes"] - delta["tcpCharged"]) > 4096 or
                    delta["waitMs"] <= 0 or delta["tcpCharged"] < .8 * paths["TCP/TLS"] or
                    delay and (delta["DelayedPackets"] < 100 or delta["ChargedBytes"] < .8 * paths["UDP"]
                               or delta["QueueMs"] < (delay - 2) * delta["DelayedPackets"])):
                coverage.append("IMPAIRMENT_NOT_APPLIED")
            if profile in ("C", "outage") and not paths["TCP/TLS"] and not coverage:
                failures.append("missing TCP fallback")
        elif (not paths["UDP"] or sum(f["transport"] == "UDP" for f in frames) < 2 or
              frames[-1]["transport"] != "UDP"):
            failures.append(name + " missing QUIC")
        rtts = sorted(p["rtt"] for p in pongs)
        if any(not math.isfinite(x) or x < 0 for x in rtts):
            raise ValueError("Invalid RTT")
        control = control_evidence(row, failures, coverage)
        phases[name] = dict(qualitySeconds=quality_seconds(frames, begin, PHASES[name]),
                            controlProxy=control, routeChanges=routes, fps=len(frames)/duration, freezeMs=gaps(begin, end, [f["ms"] for f in frames]),
                            controlGapMs=gaps(begin, end, [p["ms"] for p in pongs]),
                            rttP95Ms=rtts[math.ceil(.95 * len(rtts))-1] if rtts else None,
                            firstUdpMs=next((f["ms"]-begin for f in frames if f["transport"] == "UDP"), None),
                            keyframes=sum(f["KeyFrame"] for f in frames), mediaBps=sum(paths.values())*8/duration,
                            quality=frames[-1]["quality"] if frames else None, paths=paths, traffic=delta)
    return dict(viewerVariant=viewer, networkProfile=profile, chart=chart, failures=failures, coverage=coverage, phases=phases)


def check_interruptions(result, stderr, pid):
    for line in stderr.decode("utf-8-sig").splitlines():
        if not line.startswith("{"):
            continue
        event = json.loads(line)
        if "failure" not in event:
            continue
        if (event.get("pid") != pid or event.get("viewerVariant") != result["viewerVariant"]
                or event.get("networkProfile") != result["networkProfile"]):
            raise ValueError("Wrong interruption identity")
        result["failures"].append("session interrupted: " + event["failure"])


def analyze_logs(raw, stderr, pid):
    lines = raw.decode("utf-8-sig").splitlines()
    rows = [json.loads(s[11:]) for s in lines if s.startswith("weak_phase ")]
    result = analyze(rows)
    check_interruptions(result, stderr, pid)
    if result["networkProfile"] == "files":
        job, = [json.loads(s[10:]) for s in lines if s.startswith("weak_file ")]
        result["file"] = file_evidence(job, rows[1]["begin"], rows[1]["end"])
    return result


if __name__ == "__main__":
    raw = Path(sys.argv[1]).read_bytes()
    stderr = Path(sys.argv[1] + ".err").read_bytes()
    print(json.dumps(analyze_logs(raw, stderr, int(sys.argv[2])), allow_nan=False))
