"""Per-profile paired comparison, using only the weak-network tolerances."""
import hashlib
import json
import sys
from pathlib import Path

from analyze_viewer_network import PHASES, analyze, file_evidence
from compare_viewer_samples import compare


def tolerance(metric, base):
    if metric == "fps":
        return base * .05
    return max(base * .10, {"freezeMs": 100, "firstUdpMs": 200, "rttP95Ms": 10}[metric])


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
    statuses = {m["status"] for m in metrics.values()}
    if blocked:
        status = "FAIL"
    elif coverage:
        status = "INCONCLUSIVE"
    elif "FAIL" in statuses:
        status = "FAIL"
    else:
        status = "PASS" if statuses == {"PASS"} else "INCONCLUSIVE"
    return dict(networkProfile=profile, chart=chart, performance=status, failures=blocked, coverage=coverage,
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
            rows = [json.loads(line[11:]) for line in raw.decode("utf-8-sig").splitlines()
                    if line.startswith("weak_phase ")]
            pair[viewer] = analyze(rows)
            if profile == "files":
                job, = [json.loads(line[10:]) for line in raw.decode("utf-8-sig").splitlines()
                        if line.startswith("weak_file ")]
                pair[viewer]["file"] = file_evidence(job, rows[1]["begin"], rows[1]["end"])
            if pair[viewer]["networkProfile"] != profile:
                raise ValueError("Wrong profile")
        pairs.append((pair["wpf"], pair["avalonia"]))
    return pairs


if __name__ == "__main__":
    print(json.dumps(evaluate(read_pairs([Path(s) for s in sys.argv[2:]], sys.argv[1])), allow_nan=False))
