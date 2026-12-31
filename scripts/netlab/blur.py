"""Join synthetic source, QUIC send, decoder release and PixelCopy by sequence/step."""
from collections import defaultdict
from dataclasses import dataclass
from itertools import pairwise
import json
import math
from pathlib import Path
from statistics import median
import sys

from video import summarize


@dataclass(frozen=True)
class Frame:
    seq: int
    step: int
    source: str
    key: int
    force: int
    eligible: int
    qp: int | None
    size: int
    bitrate: int
    ms: int
    encode_us: int
    fps: int
    matched: int
    depth: int


def read(log):
    frames, sent, configs = {}, {}, []
    video = None
    for line in log.read_text(encoding="utf-8-sig").splitlines():
        if line.startswith("VIDEO "):
            video = json.loads(line[6:])
        if not line.startswith("lab_blur "):
            continue
        _, kind, *values = line.split()
        if kind == "sent":
            seq, size, wait, elapsed, path, extra = values
            sent[int(seq)] = (int(size), int(wait), int(elapsed), path, int(extra))
        elif kind in ("stale", "hold", "gate", "deadline", "prediction_hold", "avc", "qsv_rate"):
            continue  # sender lifecycle events are joined by sequence in queue_events
        elif kind == "encoder_rate_control":
            configs.append(dict(v.split("=", 1) for v in values if "=" in v))
        else:
            step, source, key, force, eligible, qp, *rest = values
            frame = Frame(int(kind), int(step), source, int(key), int(force), int(eligible),
                          None if qp == "-" else int(qp), *map(int, rest))
            if frame.seq in frames:
                raise ValueError("Duplicate Host sequence")
            frames[frame.seq] = frame
    if not video or not frames or not configs or not sent or not video["surfaceSamples"]:
        raise ValueError("Missing tablet or Host observations")
    return frames, sent, configs, video


def percentile(values, fraction=.95):
    ordered = sorted(values)
    return ordered[math.ceil(len(ordered) * fraction) - 1] if ordered else None


def check_routes(video, frames, sent):
    paths = video["paths"]
    if video["initialPath"] not in ("UDP", "TCP/TLS") or not paths:
        raise ValueError("Missing video path")
    if paths[0]["revision"] < 0 or paths[0]["revision"] == 0 and paths[0]["path"] != video["initialPath"]:
        raise ValueError("Inconsistent initial video path")
    for a, b in pairwise(paths):
        if (a["seq"] >= b["seq"] or a["revision"] >= b["revision"] or
                a["ms"] > b["ms"] or a["path"] == b["path"]):
            raise ValueError("Invalid path transition")
    for item in paths:
        n = item["seq"]
        if (item["path"] not in ("UDP", "TCP/TLS") or n not in frames or not frames[n].key or
                n not in sent or sent[n][3] != item["path"]):
            raise ValueError("Path missing matching Host key frame")
    index = 0
    displayed = [0] * len(paths)
    for n in video["stamps"]:
        while index + 1 < len(paths) and n >= paths[index + 1]["seq"]:
            index += 1
        if n < paths[index]["seq"] or sent[n][3] != paths[index]["path"]:
            raise ValueError("Release mismatch on automatic path")
        displayed[index] += 1
    return displayed


def avc_refresh(lines, segment, released):
    """Keep independent frames distinct from gradual recovery announcements."""
    traces = {}
    for line in lines:
        if not line.startswith("lab_blur avc "):
            continue
        _, _, seq, *values = line.split()
        seq = int(seq)
        if seq in traces:
            raise ValueError("Duplicate AVC trace")
        traces[seq] = dict(item.split("=", 1) for item in values)
    if not traces:
        return {}  # Previous Host versions didn't emit NAL diagnostics.
    forced, points, requested, rebuilt = [], [], [], []
    previous = None
    first = segment[0].seq if segment else 0
    for seq, trace in traces.items():
        if seq < first and "instance" in trace:
            previous = trace["instance"]
    for frame in segment:
        fields = traces.get(frame.seq, {})
        independent = fields.get("bootstrap") == "1"
        if independent != bool(frame.key):
            raise ValueError(f"Key flag and SPS/PPS/IDR disagree on {frame.seq}")
        if frame.force and independent and frame.seq in released:
            forced.append(frame.seq)
            if fields.get("request") == "1":
                requested.append(frame.seq)
            if previous is not None and fields.get("instance") != previous:
                rebuilt.append(frame.seq)
        if "instance" in fields:
            previous = fields["instance"]
        prefix = int(fields.get("recovery", -1))
        if prefix >= 0:
            # recovery_frame_cnt is the first unsigned Exp-Golomb value.
            zeros = 16 - prefix.bit_length()
            if zeros < 0 or zeros > 7:
                raise ValueError("Incomplete recovery count")
            points.append([frame.seq, (prefix >> (15 - zeros * 2)) - 1])
    result = dict(releasedForcedIdr=forced, recoveryPoints=points)
    if any("instance" in trace for trace in traces.values()):
        result.update(requestedIdr=requested, rebuiltIdr=rebuilt)
    return result


def lost_recovery(video, frames, released, idrs):
    lost = video.get("damagedFrames", [])
    if len(lost) != 3 or sorted(set(lost)) != lost or video.get("damagedFragments") != 5:
        raise ValueError("Expected one P loss and two unrepaired key losses")
    if any(n not in frames or n in released for n in lost) or frames[lost[0]].key:
        raise ValueError("Missing source or damaged picture reached the decoder")
    keys = sorted(n for n, f in frames.items() if n > lost[0] and f.key)
    if keys[:2] != lost[1:] or not all(frames[n].force for n in lost[1:]):
        raise ValueError("Did not damage consecutive recovery keys")
    before = max((n for n in released if n < lost[0]), default=None)
    after = min((n for n in released if n > lost[0]), default=None)
    if before is None or after is None or after <= lost[-1] or after not in idrs:
        raise ValueError("No verified independent recovery after the two lost keys")
    return dict(damagedFrames=lost, recoveryIdr=after, recoveryGap=round(released[after] - released[before]))


def analyze(log):
    summary = summarize(log)  # checks path, cleanup, presentation order and trace completeness
    frames, sent, configs, video = read(log)
    released = dict(zip(video["stamps"], video["presents"], strict=True))
    if not released:
        raise ValueError("No releases in measurement window")
    lo, hi = min(released), max(released)
    segment = sorted((f for f in frames.values() if lo <= f.seq <= hi), key=lambda f: f.seq)
    if len(segment) != hi - lo + 1 or any(n not in sent for n in released):
        raise ValueError("Release without source frame")
    if video["settings"]["FramesPerSecond"] != 60 or not video["blur"]:
        raise ValueError("Expected a 60 FPS blur profile")
    if video["Width"] != 1920 or video["Height"] != 1080 or not video["HardwareEncoded"]:
        raise ValueError("Not a 1080p hardware run")
    natural = [f for f in segment if f.eligible]
    key_frames = [f for f in segment if f.key]
    delivered = [sent[f.seq] for f in segment if f.seq in sent]
    if video.get("autoPath"):
        path_counts = check_routes(video, frames, sent)
    elif not delivered or any(s[3] != "UDP" for s in delivered):
        raise ValueError("Missing datagram path")
    sampled = defaultdict(list)
    if any(a[0] > b[0] for a, b in pairwise(video["surfaceSamples"])):
        raise ValueError("Surface time regressed")
    for ms, step, *metrics in video["surfaceSamples"]:
        if 0 <= ms < video["seconds"] * 1000:
            sampled[step].append((ms, *(x / 100 for x in metrics)))
    samples = sorted((row[0], step, *row[1:]) for step, items in sampled.items() for row in items)
    last = None
    phase = defaultdict(list)
    for f in segment:
        if f.key:
            last = f
        if last and f.matched and f.source == "motion" and f.seq in released and f.step in sampled:
            delta = f.seq - last.seq
            name = ("K" if not delta else "P1-3" if delta <= 3 else "P4-15" if delta <= 15
                    else "P16-45" if delta <= 45 else "later")
            if last.eligible:
                phase[name].append(sampled[f.step][0])
    row = dict(run=log.parent.name, group=video["blur"], frames=len(segment), released=len(released),
               read=len(sampled), seconds=video["seconds"], natural=len(natural),
               unsent=len(segment) - len(delivered), forced=sum(f.force for f in key_frames),
               minPacing=min(f.fps for f in segment),
               missingK=sum(f.seq not in released for f in natural),
               unmatched=sum(not f.matched for f in segment), rate=sorted({f.bitrate for f in segment}),
               buffer=[c.get("buffer_readback_bytes") for c in configs], gop=[c["gop_frames"] for c in configs],
               mode=[c["mode"] for c in configs], mean=[c["mean"] for c in configs],
               kBytes=percentile([f.size for f in natural], .5), maxKey=max((f.size for f in key_frames), default=0),
               encode95=percentile([f.encode_us for f in segment]), queue95=percentile([s[1] for s in delivered]),
               send95=percentile([s[2] for s in delivered]), sendMax=max(s[2] for s in delivered),
               sendK50=percentile([sent[f.seq][2] for f in natural if f.seq in sent], .5),
               qpK=percentile([f.qp for f in natural if f.qp is not None], .5),
               qpP=percentile([f.qp for f in segment if not f.key and f.qp is not None], .5),
               cached=sum(f.source == "cached" for f in segment),
               releasedExtra=sum(sent[n][4] != 0 for n in released if n in sent), sentExtra=sum(s[4] != 0 for s in delivered),
               extraBytes=sum(s[0] for s in delivered if s[4]),
               payload=round(sum(f.size for f in segment)*8e-6/video["seconds"], 3),
               wire=round(sum(s[0] for s in delivered)*8e-6/video["seconds"], 3))
    for k in ("fps", "p99", "max", "over250PerMinute", "peak100ms", "queueDrops", "missing", "requests",
              "rttUs", "surfaceFailures", "downDrops", "upDrops"):
        row[k] = summary[k]
    for key in ("tabletLink", "autoPath", "legacyQueue", "firstReadMs", "initialPath", "paths", "controlReplies", "control95", "pendingPings",
                "initialKeyProgress", "switchRequests", "stallRefreshes"):
        if key in summary:
            row[key] = summary[key]
    gaps = list(pairwise([0, *video["presents"], video["seconds"] * 1000]))
    row["freeze250"] = round(sum(max(0, b - a - 250) for a, b in gaps))
    row["lastGap"] = round(gaps[-1][1] - gaps[-1][0])
    row["firstPresent"] = round(video["presents"][0])
    if "progressDeferrals" in video:
        row["progressDeferrals"] = video["progressDeferrals"]
        row["retryGuard"] = video.get("retryGuard", "progress")
    row["phase"] = {key: [len(data), *(round(median(col), 3) for col in list(zip(*data))[1:])]
                    for key, data in phase.items()}
    # A long-GOP run may have no K during the entire measurement window.
    # Keep a per-step quality comparison even when the K-relative phases are empty.
    quality = [sampled[f.step][0] for f in segment if f.matched and f.source == "motion"
               and f.seq in released and f.step in sampled]
    row["motionMae"] = [round(median(col), 3) for col in list(zip(*quality))[3:]]
    row["motionMae95"] = [percentile(col) for col in list(zip(*quality))[3:]]
    row.update(events(segment, released, samples, video["seconds"]))
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    row.update(avc_refresh(lines, segment, released))
    changes = [line for line in lines if line.startswith("lab_blur qsv_rate ")]
    row["qsvRateRequests"] = len(changes)
    row["qsvRateApplied"] = sum(line.endswith(" applied=True") for line in changes)
    row["encoderInstances"] = len({c["instance"] for c in configs if "instance" in c})
    row["profile"] = summary["profile"]
    row["decodeP99"] = video.get("decodeP99")
    row["relativeAgeP99"] = video.get("relativeAgeP99")
    row["loopbackInterruptions"] = lines.count("loopbackUdp=unreachable")
    if video["blur"] in ("L", "LT"):
        row.update(lost_recovery(video, frames, released, row.get("releasedForcedIdr", [])))
    row.update(queue_events(log, segment, released, samples, video["seconds"]))
    if video.get("autoPath"):
        row["releasesByPath"] = path_counts
        first = video["paths"][0]["seq"]
        if first + 1 in frames:
            row["afterFirstEncodeMs"] = frames[first + 1].ms - frames[first].ms
        row["recoveryKeys"] = [
            dict(seq=item["seq"], size=frames[item["seq"]].size, released=item["seq"] in released,
                 sendMs=round(sent[item["seq"]][2] / 1000))
            for item in video["paths"] if item["revision"] > 0 and item["path"] == "UDP"]
        for hold in row["stalls"]:
            if not any(k["seq"] == hold["seq"] and k["released"] for k in row["recoveryKeys"]):
                raise ValueError("Held key did not start a displayed UDP recovery")
    row["longestBreak"] = longest_break(segment, released, samples)
    if "weakTransitionsMs" in summary:
        row["weakTransitionsMs"] = summary["weakTransitionsMs"]
        # Report load before injection on the source clock. This does not
        # timestamp the event or assume that the two clocks are aligned.
        row["earlyFps"] = round(sum(15000 <= f.ms < 19500 for f in frames.values()) / 4.5, 1)
    if summary.get("event") == "refresh":
        row["burstMs"] = summary["eventBurstMs"]
    row["refresh"] = refreshes(segment, released, samples)
    # For static holds compare a settled plateau at +300..1000 ms with
    # the last pre-stop prediction, even if PixelCopy missed the key itself.
    holds = []
    for f in natural:
        copies = sampled.get(f.step, [])
        if not copies or copies[-1][0] - copies[0][0] < 1000:
            continue
        plateau = [r for r in copies if 300 <= r[0] - copies[0][0] <= 1000]
        if plateau:
            holds.append([median(col) for col in list(zip(*plateau))[1:]])
    if holds:
        row["holds"] = len(holds)
        row["plateau"] = [round(median(col), 3) for col in zip(*holds)]
        row["stillLow"] = sum(min(r[2:]) >= 1.5 for r in holds)
    return row


def longest_break(segment, released, samples):
    # Both timestamps are local to Android. Do not subtract a gateway
    # stage timestamp from the release or PixelCopy clock.
    if len(released) < 2:
        return None
    before, after = max(pairwise(released), key=lambda p: released[p[1]] - released[p[0]])
    resumed = released[after]
    steps = {f.step for f in segment if f.matched and f.seq >= after and f.seq in released}

    def elapsed(threshold):
        return next((round(ms - released[before]) for ms, step, _, _, fixed, moving in samples
                     if ms >= resumed and step in steps and min(fixed, moving) < threshold), None)

    return dict(at=round(released[before]), gap=round(resumed - released[before]), after=after,
                usable=elapsed(5), clear=elapsed(1.5))


def queue_events(log, segment, released, samples, seconds):
    series = {"hold": {}, "gate": {}, "stale": {}, "deadline": {}, "prediction_hold": {}}
    for line in log.read_text(encoding="utf-8-sig").splitlines():
        if not line.startswith("lab_blur "):
            continue
        _, kind, *fields = line.split()
        if kind not in series:
            continue
        seq, value = fields[0], fields[-1]
        if segment[0].seq <= int(seq) <= segment[-1].seq:
            series[kind][int(seq)] = int(value)
    holds = []
    for seq, delay in series["hold"].items():
        # Match by producer sequence, never compare gateway and device clocks.
        following = [f for f in segment if seq < f.seq <= seq + 16]
        steps = {f.step for f in following if f.matched and f.seq in released and f.source == "motion"}
        observed = [(i, row) for i, row in enumerate(samples) if row[1] in steps]
        severe = sum((samples[i + 1][0] if i + 1 < len(samples) else seconds * 1000) - row[0]
                     for i, row in observed if min(row[-2:]) >= 5)
        holds.append(dict(seq=seq, delayMs=delay, gateUs=series["gate"].get(seq, 0),
                          observed=len(observed), severeMs=severe if observed else None,
                          stale=sum(f.seq in series["stale"] for f in following),
                          forced=sum(f.key and f.force for f in following)))
    return dict(stalls=holds, deadlines=series["deadline"], predictionHolds=series["prediction_hold"],
                stale=len(series["stale"]), gated=len(series["gate"]),
                gateMs=round(sum(series["gate"].values()) / 1000, 1))


def refreshes(segment, released, samples):
    # Report each released forced K separately. The gateway clock cannot
    # measure the tablet's elapsed time; only use release and sample clocks.
    result = []
    previous = None
    for i, frame in enumerate(segment):
        if frame.seq not in released:
            continue
        start = released[frame.seq]
        if frame.key and frame.force:
            end = next((f.step for f in segment[i + 1:] if f.key), segment[-1].step + 1)
            recovery = next((ms - start for ms, step, _, _, a, b in samples
                             if frame.step <= step < end and ms >= start and min(a, b) < 1.5), None)
            result.append(dict(seq=frame.seq, gap=None if previous is None else round(start - previous),
                               clear=None if recovery is None else round(recovery)))
        previous = start
    return result


def events(segment, released, samples, seconds):
    # Use only the tablet clock for timings. Hold each observed value until
    # the next sample, report gaps separately. A held K and a cached P have
    # the same source step so do not attribute later copies to a specific frame.
    source = {f.step: f for f in segment if f.matched and f.source == "motion"}
    keys = [f for f in segment if f.key]
    starts = {f.step: f for f in keys if f.eligible and f.seq in released}
    k_gaps = [released[f.seq] - released[f.seq - 1] for f in starts.values() if f.seq - 1 in released]
    intervals = [b.ms - a.ms for a, b in pairwise(keys) if b.eligible]
    observed, blurred, recovered = set(), set(), []
    total = severe = predicted = repeats = unknown = gap_max = censored = 0
    active = None
    by_key = {}
    last = None
    for frame in segment:
        if frame.key:
            last = frame
        by_key[frame.seq] = last
    natural_ms = forced_ms = 0
    for i, (ms, step, fixed, moving, fixed_mae, moving_mae) in enumerate(samples):
        duration = (samples[i + 1][0] if i + 1 < len(samples) else seconds * 1000) - ms
        gap_max = max(duration, gap_max)
        low = fixed_mae >= 1.5 and moving_mae >= 1.5
        f = source.get(step)
        if not f or f.seq not in released:
            unknown += 1
            continue
        if i and samples[i - 1][1] == step:
            repeats += 1
        if active and by_key[f.seq] != starts[active[0]]:
            censored += 1
            active = None
        if low:
            if by_key[f.seq] and by_key[f.seq].eligible:
                natural_ms += duration
            elif by_key[f.seq] and by_key[f.seq].force:
                forced_ms += duration
            total += duration
            if not f.key:
                predicted += duration
            if min(fixed_mae, moving_mae) >= 5:
                severe += duration
        if active is not None and not low:
            recovered.append(ms - active[1])
            active = None
        if step in starts and step not in observed:
            observed.add(step)
            if low:
                blurred.add(step)
                active = step, ms
    return dict(gopMs=percentile(intervals, .5), preKGap=round(percentile(k_gaps, .5), 3) if k_gaps else None,
                sampledK=len(observed), lowK=len(blurred), censored=censored + int(active is not None),
                recovery50=percentile(recovered, .5), recovery95=percentile(recovered),
                worst=max(recovered, default=None), lowMs=total, pLowMs=predicted, severeMs=severe,
                naturalMs=natural_ms, forcedMs=forced_ms, repeats=repeats, unknown=unknown, sampleGap=gap_max)


if __name__ == "__main__":
    for arg in sys.argv[1:]:
        print(json.dumps(analyze(Path(arg))))
