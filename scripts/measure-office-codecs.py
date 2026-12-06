"""Compare H.264, HEVC and AV1 using a shared lossless office clip."""

import argparse
import json
import math
from pathlib import Path
import re
import subprocess
import time


FPS = 30
FRAMES = 120
ENCODERS = {
    "qsv": {
        "h264_qsv": ["-preset", "veryfast", "-async_depth", "1"],
        "hevc_qsv": ["-preset", "veryfast", "-async_depth", "1"],
        "av1_qsv": ["-preset", "veryfast", "-async_depth", "1"],
    },
    "software": {
        "libx264": ["-preset", "veryfast", "-tune", "zerolatency"],
        "libx265": ["-preset", "veryfast", "-tune", "zerolatency"],
        "libaom-av1": ["-usage", "realtime", "-cpu-used", "8", "-lag-in-frames", "0"],
    },
}
RATES = (350_000, 550_000, 800_000, 1_200_000, 1_800_000, 2_800_000)
QUALITY_POINTS = (24, 28, 32)


def run(ffmpeg, args):
    return subprocess.run(
        [str(ffmpeg), "-hide_banner", "-nostdin", "-loglevel", "info", *args],
        check=True, capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=90,
    )


def measure_point(ffmpeg, reference, output, encoder, codec_options, rate):
    # This AV1 QSV driver fails when FFmpeg explicitly sets -bf 0.
    b_frames = [] if encoder == "av1_qsv" else ["-bf", "0"]
    start = time.perf_counter()
    try:
        encoded = run(ffmpeg, [
            "-i", str(reference), "-an", "-pix_fmt", "nv12" if encoder.endswith("_qsv") else "yuv420p",
            "-c:v", encoder, *codec_options,
            "-g", str(FPS), *b_frames, "-b:v", str(rate), "-maxrate", str(rate),
            "-bufsize", str(rate), "-y", str(output),
        ])
    except subprocess.CalledProcessError as error:
        return {"encoder": encoder, "targetBps": rate, "error": error.stderr[-6000:]}
    wall = time.perf_counter() - start
    sizes = run(ffmpeg, ["-i", str(output), "-map", "0:v:0", "-c", "copy", "-f", "framecrc", "-"]).stdout
    packets = [line.split(",") for line in sizes.splitlines() if line and not line.startswith("#")]
    if len(packets) != FRAMES:
        raise ValueError(f"{encoder} at {rate}: expected {FRAMES} packets, got {len(packets)}")
    payload_bytes = sum(int(packet[4]) for packet in packets)
    stats_file = output.with_suffix(".psnr.txt").resolve()
    # Keep the stats filter path relative so the Windows drive colon is not a filter separator.
    quality = subprocess.run(
        [str(ffmpeg), "-hide_banner", "-nostdin", "-i", str(output.resolve()),
         "-i", str(reference.resolve()), "-filter_complex_threads", "1",
         "-lavfi", f"[0:v]settb=1/{FPS},setpts=N[a];[1:v]settb=1/{FPS},setpts=N[b];"
                   f"[a][b]psnr=stats_file={stats_file.name}:shortest=1", "-f", "null", "-"],
        check=True, capture_output=True, text=True, encoding="utf-8", errors="replace",
        cwd=stats_file.parent, timeout=90,
    )
    if len(stats_file.read_text(encoding="utf-8").splitlines()) != FRAMES:
        raise ValueError(f"{encoder} at {rate}: PSNR did not compare {FRAMES} frames")
    luma = re.search(r"PSNR y:([0-9.]+)", quality.stderr)
    if luma is None:
        raise ValueError(f"{encoder} at {rate}: missing luma PSNR")
    output.with_suffix(".encode.log").write_text(encoded.stderr, encoding="utf-8")
    return {"encoder": encoder, "targetBps": rate, "payloadBytes": payload_bytes,
            "payloadBps": payload_bytes * 8 * FPS / FRAMES, "lumaPsnrDb": float(luma.group(1)),
            "explicitZeroBFrames": bool(b_frames), "encodeProcessSeconds": round(wall, 3)}


def bitrate_at_quality(rows, quality):
    # Use only measured brackets; never extrapolate beyond the tested range.
    points = sorted(rows, key=lambda row: row["payloadBps"])
    for low, high in zip(points, points[1:]):
        low_psnr, high_psnr = low["lumaPsnrDb"], high["lumaPsnrDb"]
        if low_psnr <= quality <= high_psnr and low_psnr < high_psnr:
            fraction = (quality - low_psnr) / (high_psnr - low_psnr)
            return round(math.exp(math.log(low["payloadBps"]) * (1 - fraction)
                                  + math.log(high["payloadBps"]) * fraction))
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ffmpeg", type=Path)
    parser.add_argument("reference_png", type=Path)
    parser.add_argument("output_directory", type=Path)
    parser.add_argument("--backend", choices=ENCODERS, default="qsv")
    options = parser.parse_args()
    ffmpeg = options.ffmpeg.resolve(strict=True)
    output = options.output_directory.resolve()
    output.mkdir(parents=True, exist_ok=False)
    reference = output / "reference.mkv"
    run(ffmpeg, ["-loop", "1", "-framerate", str(FPS), "-i", str(options.reference_png.resolve(strict=True)),
                 "-vf", "format=yuv420p,scroll=vertical=0.008333333", "-frames:v", str(FRAMES),
                 "-threads", "2", "-c:v", "ffv1", str(reference)])
    curves = {}
    with (output / "measurements.jsonl").open("w", encoding="utf-8") as results:
        for encoder, codec_options in ENCODERS[options.backend].items():
            curves[encoder] = []
            for rate in RATES:
                result = measure_point(ffmpeg, reference, output / f"{encoder}-{rate}.mkv", encoder, codec_options, rate)
                row = json.dumps(result)
                print(row, flush=True)
                results.write(row + "\n")
                results.flush()
                if "error" in result:
                    break
                curves[encoder].append(result)
    if not any(curves.values()):
        raise SystemExit("No codec produced a measurable result")
    estimates = [{"lumaPsnrDb": quality, **{encoder: bitrate_at_quality(rows, quality)
                                           for encoder, rows in curves.items()}}
                 for quality in QUALITY_POINTS]
    (output / "equal-quality-bps.json").write_text(json.dumps(estimates, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
