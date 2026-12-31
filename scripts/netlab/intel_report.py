"""Export one row per validated 1080p60 tablet run. Never average away route changes."""
import csv
from pathlib import Path
import sys

from blur import analyze, read, percentile


def backend(configs, group):
    if not configs:
        raise ValueError("No encoder observations")
    if group == "G120":
        if any(c["gop_frames"] != "7200" or not c["encoder"].startswith("Intel") for c in configs):
            raise ValueError("Expected Intel MFT with 7200-frame GOP")
        return "MFT"
    encoders = {c["encoder"] for c in configs}
    modes = {"FFmpeg-h264_qsv-vertical": "readback", "FFmpeg-h264_qsv-d3d11": "d3d11",
             "FFmpeg-h264_qsv-dynamic": "dynamic", "oneVPL-h264": "vpl"}
    if group != "Q" or len(encoders) != 1 or not encoders <= modes.keys():
        raise ValueError(f"Missing or mixed QSV backends: {encoders}")
    return modes[encoders.pop()]


def report(log):
    r = analyze(log)
    frames, _, configs, video = read(log)
    mode = backend(configs, r["group"])
    if not r.get("autoPath") or r["tabletLink"] != "usb" or not r["motionMae95"]:
        raise ValueError("Expected USB auto-path test with PixelCopy samples")
    first, last = video["stamps"][0], video["stamps"][-1]
    encode = [frames[i].encode_us for i in range(first, last + 1)]
    lines = log.read_text(encoding="utf-8-sig").splitlines()
    if mode != "MFT" and not any(line.startswith("lab_blur avc ") and "bootstrap=0 recovery=" in line
                                and "recovery=-1" not in line for line in lines):
        raise ValueError("No gradual AVC recovery observed")
    return dict(run=r["run"], log=log.stem, encoder=mode, profile=r["profile"], seconds=r["seconds"],
                fps=r["fps"], encode50Ms=percentile(encode, .5) / 1000, encode95Ms=r["encode95"] / 1000,
                decode99Ms=round(r["decodeP99"], 2), control95Ms=r["control95"],
                relativeAge99Ms=round(r["relativeAgeP99"], 2), fixedMae95=r["motionMae95"][0],
                movingMae95=r["motionMae95"][1], lowMs=r["lowMs"], severeMs=r["severeMs"],
                freezeMs=r["freeze250"], clearMs=r["longestBreak"]["clear"], forced=r["forced"],
                maxKeyBytes=r["maxKey"], resets=r["qsvRateApplied"], resetAttempts=r["qsvRateRequests"],
                instances=r["encoderInstances"], minTargetMbps=min(r["rate"]) / 1e6,
                maxTargetMbps=max(r["rate"]) / 1e6, payloadMbps=r["payload"],
                paths=">".join(item["path"] for item in r["paths"]))


if __name__ == "__main__":
    rows = [report(Path(arg)) for arg in sys.argv[1:]]
    if not rows:
        raise SystemExit("Pass one or more VideoLab log paths")
    writer = csv.DictWriter(sys.stdout, list(rows[0]), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
