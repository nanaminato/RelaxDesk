"""Per-profile paired comparison, using only the weak-network tolerances."""
import hashlib
import json
import sys
from pathlib import Path

from analyze_viewer_network import PHASES, analyze_logs
from compare_viewer_samples import compare


def tolerance(metric, base):
    if metric == "fps":
        return base * .05
    return max(base * .10, {"freezeMs": 100, "firstUdpMs": 200, "rttP95Ms": 10}[metric])


def compare_quality(a, b):
    # Align by elapsed phase second. Empty seconds are gaps, never inferred quality.
    review = {}
    for phase, seconds in PHASES.items():
        left, right = (row["phases"][phase].get("qualitySeconds") for row in (a, b))
        if not left or not right or len(left) != seconds or len(right) != seconds:
            review[phase] = {"missing": True}
            continue
        metrics = {}
        for index, name in enumerate(("width", "height", "targetFps", "targetBps")):
            longest = current = lower = comparable = 0
            for base, candidate in zip(left, right):
                if base is None or candidate is None:
                    current = 0
                    continue
                comparable += 1
                if candidate[index] < base[index]:
                    current += 1
                    lower += 1
                    longest = max(longest, current)
                else:
                    current = 0
            metrics[name] = dict(comparable=comparable, lower=lower, longest=longest)
        review[phase] = metrics
    return review


def evaluate(pairs):
    if len(pairs) not in (3, 6):
        raise ValueError("Expected three or six paired rounds")
    profile = pairs[0][0]["networkProfile"]
    chart = pairs[0][0].get("chart", False)
    blocked, coverage, metrics = [], [], {}
    for index, pair in enumerate(pairs, 1):
        for viewer, row in zip(("wpf", "avalonia"), pair, strict=True):
            if row.get("chart", False) != chart or row["viewerVariant"] != viewer or row["networkProfile"] != profile:
                raise ValueError("Wrong viewer or profile")
            blocked.extend((index, viewer, reason) for reason in row["failures"])
            coverage.extend((index, viewer, reason) for reason in row["coverage"])
    for phase in PHASES:
        for name in ("fps", "freezeMs", "rttP95Ms", "firstUdpMs"):
            if name == "firstUdpMs" and phase != "recovery":
                continue
            values = [(a["phases"][phase][name], b["phases"][phase][name]) for a, b in pairs]
            metrics[phase + "." + name] = dict(pairs=values, **compare(name, values, limit=tolerance))
    quality = [compare_quality(a, b) for a, b in pairs]
    # No tolerance for a sustained downgrade is specified. Keep any observed
    # reduction pending review instead of silently accepting a faster low tier.
    pending = any(phase.get("missing") or any(v["lower"] or not v["comparable"] for v in phase.values())
                  for round_quality in quality for phase in round_quality.values())
    files = [[a.get("file"), b.get("file")] for a, b in pairs] if profile == "files" else []
    if files and any(not item for pair in files for item in pair):
        pending = True
    statuses = {m["status"] for m in metrics.values()}
    if blocked:
        status = "FAIL"
    elif coverage:
        status = "INCONCLUSIVE"
    elif "FAIL" in statuses:
        status = "FAIL"
    else:
        status = "PASS" if statuses == {"PASS"} else "INCONCLUSIVE"
    if pending and status == "PASS":
        status = "INCONCLUSIVE"
    return dict(networkProfile=profile, chart=chart, quality=quality, reviewRequired=pending,
                fileProgress=files, performance=status, failures=blocked, coverage=coverage,
                metrics=metrics, repeat=status == "INCONCLUSIVE" and not coverage and len(pairs) == 3)


def read_pairs(folders, profile):
    pairs = []
    identity = None
    for index, folder in enumerate(folders):
        report = json.loads((folder / "report.json").read_text(encoding="utf-8-sig"))
        order = ["wpf", "avalonia"] if index % 2 == 0 else ["avalonia", "wpf"]
        if report.get("error") or report["order"] != order:
            raise ValueError("Invalid execution or order")
        hashes = (report["binaries"], report["scripts"])
        if identity is not None and identity != hashes:
            raise ValueError("Different builds or scripts across rounds")
        identity = hashes
        samples = [s for s in report["samples"] if s["result"]["networkProfile"] == profile]
        if [s["result"]["viewerVariant"] for s in samples] != order:
            raise ValueError("Missing or reordered pair")
        pair = {}
        for sample, viewer in zip(samples, order):
            raw = (folder / f"{profile}-{viewer}.log").read_bytes()
            if hashlib.sha256(raw).hexdigest().upper() != sample["log"]:
                raise ValueError("Log hash mismatch")
            stderr = (folder / f"{profile}-{viewer}.log.err").read_bytes()
            if hashlib.sha256(stderr).hexdigest().upper() != sample["stderr"]:
                raise ValueError("Diagnostic hash mismatch")
            pair[viewer] = analyze_logs(raw, stderr, sample["pid"])
            if pair[viewer]["networkProfile"] != profile:
                raise ValueError("Wrong profile")
        pairs.append((pair["wpf"], pair["avalonia"]))
    return pairs


if __name__ == "__main__":
    print(json.dumps(evaluate(read_pairs([Path(s) for s in sys.argv[2:]], sys.argv[1])), allow_nan=False))
