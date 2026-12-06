"""Compare H.264, HEVC and AV1 using a shared lossless office clip."""

import argparse
import json
import math
from pathlib import Path
import re
import subprocess
from threading import Thread, Timer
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
WIDTH, HEIGHT = 1280, 720
FRAME_BYTES = WIDTH * HEIGHT * 3 // 2
TIMING_WARMUP_FRAMES = 15


def run(ffmpeg, args):
    return subprocess.run(
        [str(ffmpeg), "-hide_banner", "-nostdin", "-loglevel", "info", *args],
        check=True, capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=90,
    )


def luma_psnr(ffmpeg, reference, output):
    stats_file = output.with_suffix(".psnr.txt").resolve()
    # Keep the stats filter path relative so the Windows drive colon is not a filter separator.
    quality = subprocess.run(
        [str(ffmpeg), "-hide_banner", "-nostdin", "-xerror", "-i", str(output.resolve()),
         "-i", str(reference.resolve()), "-filter_complex_threads", "1",
         "-lavfi", f"[0:v]settb=1/{FPS},setpts=N[a];[1:v]settb=1/{FPS},setpts=N[b];"
                   f"[a][b]psnr=stats_file={stats_file.name}:shortest=1", "-f", "null", "-"],
        check=True, capture_output=True, text=True, encoding="utf-8", errors="replace",
        cwd=stats_file.parent, timeout=90,
    )
    if len(stats_file.read_text(encoding="utf-8").splitlines()) != FRAMES:
        raise ValueError(f"{output.name}: PSNR did not compare {FRAMES} frames")
    luma = re.search(r"PSNR y:([0-9.]+)", quality.stderr)
    if luma is None:
        raise ValueError(f"{output.name}: missing luma PSNR")
    return float(luma.group(1))


def measure_point(ffmpeg, reference, output, encoder, codec_options, rate):
    # The FFV1 file-input comparison uses the default AV1 frame structure.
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
    output.with_suffix(".encode.log").write_text(encoded.stderr, encoding="utf-8")
    return {"encoder": encoder, "targetBps": rate, "payloadBytes": payload_bytes,
            "payloadBps": payload_bytes * 8 * FPS / FRAMES, "lumaPsnrDb": luma_psnr(ffmpeg, reference, output),
            "explicitZeroBFrames": bool(b_frames), "encodeProcessSeconds": round(wall, 3)}


def measure_paced_point(ffmpeg, reference, output, frames, encoder, variant, rate, sample):
    b_frames = [] if encoder == "av1_qsv" and variant != "zero-b" else ["-bf", "0"]
    flags = "+global_header"
    codec_options = ENCODERS["qsv"][encoder]
    if variant == "low-delay":
        flags += "+low_delay"
        codec_options = [*codec_options, "-b_strategy", "0", "-low_delay_brc", "1"]
    arguments = [
        str(ffmpeg), "-hide_banner", "-nostdin", "-loglevel", "verbose", "-nostats",
        "-f", "rawvideo", "-pixel_format", "nv12", "-video_size", f"{WIDTH}x{HEIGHT}",
        "-framerate", str(FPS), "-i", "pipe:0", "-map", "0:v:0",
        "-c:v", encoder, *codec_options, "-flags:v", flags, *b_frames,
        "-g", str(FPS), "-b:v", str(rate), "-maxrate", str(rate), "-bufsize", str(rate),
        "-f", "tee", f"[f=framecrc:flush_packets=1]pipe:1|[f=matroska:onfail=abort]{output.name}",
    ]
    result = {"encoder": encoder, "variant": variant, "targetBps": rate, "sample": sample}
    trace = []
    submitted = []
    input_error = None
    log = output.with_suffix(".encode.log")
    with log.open("wb") as diagnostics, subprocess.Popen(
        arguments, cwd=output.parent, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=diagnostics,
    ) as process:
        def read_packets():
            for line in process.stdout:
                trace.append((time.perf_counter_ns(), line))

        reader = Thread(target=read_packets)
        reader.start()
        timeout = Timer(30, process.kill)
        timeout.start()
        due = time.perf_counter_ns()
        try:
            for number in range(FRAMES):
                remaining = due - time.perf_counter_ns()
                if remaining > 0:
                    time.sleep(remaining / 1_000_000_000)
                submitted.append(time.perf_counter_ns())
                due = submitted[-1] + 1_000_000_000 // FPS
                offset = number * FRAME_BYTES
                process.stdin.write(frames[offset:offset + FRAME_BYTES])
                process.stdin.flush()
            time.sleep(0.25)
        except OSError as error:
            input_error = error
        finally:
            eof_at = time.perf_counter_ns()
            try:
                process.stdin.close()
            except OSError as error:
                input_error = input_error or error
            exit_code = process.wait()
            timeout.cancel()
            reader.join()
    if exit_code:
        return {**result, "exitCode": exit_code, "error": log.read_text(encoding="utf-8", errors="replace")[-5000:]}
    if input_error is not None:
        raise input_error
    if len(submitted) != FRAMES or not any(line.strip() == f"#tb 0: 1/{FPS}".encode() for _, line in trace):
        raise ValueError(f"{output.name}: expected {FRAMES} input frames and a 1/{FPS} packet time base")

    packets = []
    for arrived, line in trace:
        if line.strip() and not line.startswith(b"#"):
            _, dts, pts, _, size, *_ = line.split(b",")
            packets.append((int(pts), int(dts), int(size), arrived))
    pts = [pts for pts, _, _, _ in packets]
    if sorted(pts) != list(range(FRAMES)):
        raise ValueError(f"{output.name}: expected one encoded packet for each input timestamp")
    arrivals = [{"frame": pts, "dts": dts, "packetBytes": size,
                 "milliseconds": round((arrived - submitted[pts]) / 1_000_000, 3),
                 "afterEof": arrived >= eof_at} for pts, dts, size, arrived in packets]
    if any(packet["milliseconds"] < 0 for packet in arrivals):
        raise ValueError(f"{output.name}: packet recorded before submission")
    output.with_suffix(".packets.json").write_text(json.dumps(arrivals) + "\n", encoding="utf-8")
    steady = sorted(packet["milliseconds"] for packet in arrivals
                    if packet["frame"] >= TIMING_WARMUP_FRAMES and not packet["afterEof"])
    if not steady:
        raise ValueError(f"{output.name}: video produced no steady packets before the flush")
    payload = sum(size for _, _, size, _ in packets)
    return {**result, "inputFps": round((FRAMES - 1) * 1_000_000_000 / (submitted[-1] - submitted[0]), 2),
            "steadyInputFps": round((FRAMES - 1 - TIMING_WARMUP_FRAMES) * 1_000_000_000 /
                                    (submitted[-1] - submitted[TIMING_WARMUP_FRAMES]), 2),
            "firstPacketMs": arrivals[0]["milliseconds"],
            "steadyP50Ms": steady[math.ceil(len(steady) * 0.50) - 1],
            "steadyP95Ms": steady[math.ceil(len(steady) * 0.95) - 1],
            "reorderedPtsPairs": sum(a > b for a, b in zip(pts, pts[1:])),
            "ptsDtsDifferences": sum(pts != dts for pts, dts, _, _ in packets),
            "packetsAfterEof": sum(packet["afterEof"] for packet in arrivals),
            "payloadBps": payload * 8 * FPS / FRAMES, "lumaPsnrDb": luma_psnr(ffmpeg, reference, output)}


def measure_paced(ffmpeg, reference, output, rate, samples):
    raw = subprocess.run(
        [str(ffmpeg), "-hide_banner", "-loglevel", "error", "-nostdin", "-i", str(reference),
         "-map", "0:v:0", "-pix_fmt", "nv12", "-f", "rawvideo", "pipe:1"],
        check=True, capture_output=True, timeout=30,
    ).stdout
    if len(raw) != FRAMES * FRAME_BYTES:
        raise ValueError(f"Expected {FRAMES} complete {WIDTH}x{HEIGHT} input frames")
    failed_reference = False
    with (output / "paced-measurements.jsonl").open("w", encoding="utf-8") as results:
        for sample in range(1, samples + 1):
            for encoder in ENCODERS["qsv"]:
                variants = ("reference", "low-delay", "zero-b") if encoder == "av1_qsv" else ("reference", "low-delay")
                for variant in variants:
                    clip = output / f"{encoder}-{variant}-{sample}.mkv"
                    row = measure_paced_point(ffmpeg, reference, clip, memoryview(raw), encoder, variant, rate, sample)
                    failed_reference |= variant == "reference" and "error" in row
                    line = json.dumps(row)
                    print(line, flush=True)
                    results.write(line + "\n")
                    results.flush()
    if failed_reference:
        raise SystemExit("A QSV reference configuration failed")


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
    parser.add_argument("--paced", action="store_true", help="measure QSV packet latency with real-time input")
    parser.add_argument("--rate", type=int, default=800_000, help="target bits per second in paced mode")
    parser.add_argument("--samples", type=int, default=3, help="repetitions per configuration in paced mode")
    options = parser.parse_args()
    if options.paced and (options.backend != "qsv" or options.rate < 1 or options.samples < 1):
        parser.error("paced mode requires the qsv backend, a positive rate and at least one sample")
    ffmpeg = options.ffmpeg.resolve(strict=True)
    output = options.output_directory.resolve()
    output.mkdir(parents=True, exist_ok=False)
    reference = output / "reference.mkv"
    run(ffmpeg, ["-loop", "1", "-framerate", str(FPS), "-i", str(options.reference_png.resolve(strict=True)),
                 "-vf", "format=yuv420p,scroll=vertical=0.008333333", "-frames:v", str(FRAMES),
                 "-threads", "2", "-c:v", "ffv1", str(reference)])
    if options.paced:
        measure_paced(ffmpeg, reference, output, options.rate, options.samples)
        return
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
