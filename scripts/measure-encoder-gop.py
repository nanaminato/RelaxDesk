"""Compare GOP settings, rate control modes or fixed QP on the Windows software H.264 encoder."""

import argparse
import ctypes as c
from pathlib import Path
from statistics import median
from time import perf_counter_ns

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("native_dll", type=Path, help="Path to the freshly built RelaxDesk.Native.dll")
comparison_group = parser.add_mutually_exclusive_group()
comparison_group.add_argument("--rate-control", action="store_true", help="Compare CBR and constrained VBR")
comparison_group.add_argument("--constant-quality", action="store_true", help="Compare CBR and fixed QP 28")
args = parser.parse_args()
dll = c.CDLL(str(args.native_dll.resolve(strict=True)))
pointer, u32, i64, int32 = c.c_void_p, c.c_uint32, c.c_int64, c.c_int32
create = dll.rd_encoder_create_tuned
create.argtypes = [pointer, u32, u32, u32, u32, int32, u32, u32, u32, c.POINTER(pointer)]
read_gop = dll.rd_encoder_gop_frames
read_gop.argtypes = [pointer, c.POINTER(u32)]
read_rate_control = dll.rd_encoder_rate_control
read_rate_control.argtypes = [pointer, c.POINTER(u32), c.POINTER(u32), c.POINTER(u32), c.POINTER(int32), c.POINTER(int32)]
read_quality_qp = dll.rd_encoder_quality_qp
read_quality_qp.argtypes = [pointer, c.POINTER(u32)]
encode = dll.rd_encoder_bgra
encode.argtypes = [pointer, pointer, u32, i64, int32, c.POINTER(pointer), c.POINTER(u32), c.POINTER(int32), c.POINTER(i64)]
destroy = dll.rd_encoder_destroy
destroy.argtypes = [pointer]
destroy.restype = None
width, height, fps, bitrate, frames = 1280, 720, 30, 8_000_000, 180
pixels = bytearray(bytes([240, 245, 250, 255]) * width * height)
bar = bytes([48, 44, 42, 255]) * 160
blank = bytes([240, 245, 250, 255]) * 160
for row in range(30, 490, 19):
    start = (row * width + 80) * 4
    pixels[start:start + len(bar)] = bar
if args.constant_quality:
    baseline, comparison = "cbr", "qp28"
elif args.rate_control:
    baseline, comparison = "cbr", "peak-vbr"
else:
    baseline, comparison = "automatic-gop", "2s-gop"
results = {baseline: [], comparison: []}

def check(result, operation):
    if result != 0:
        raise RuntimeError(f"{operation} failed with result {result:#x}")


for setting in (baseline, comparison, comparison, baseline, baseline, comparison):
    gop_seconds = 2 if setting == "2s-gop" else 0
    rate_control = {"cbr": 1, "peak-vbr": 2, "qp28": 3}.get(setting, 0)
    qp = 28 if setting == "qp28" else 0
    handle = pointer()
    check(create(None, width, height, fps, bitrate, 0, gop_seconds, rate_control, qp, c.byref(handle)), "create encoder")
    actual = u32()
    try:
        check(read_gop(handle, c.byref(actual)), "read GOP")
        mode, mean, media = u32(), u32(), u32()
        mode_status, bitrate_status = int32(), int32()
        check(read_rate_control(handle, c.byref(mode), c.byref(mean), c.byref(media),
                                c.byref(mode_status), c.byref(bitrate_status)), "read rate control")
        qp_readback = u32()
        qp_result = ""
        if qp:
            check(read_quality_qp(handle, c.byref(qp_readback)), "read quality QP")
            if mode.value != 3 or qp_readback.value != qp:
                raise RuntimeError("The encoder did not enter the requested quality mode")
            qp_result = f" qp={qp_readback.value}"
        timings, keys, size = [], [], 0
        previous = (600 * width) * 4
        memory = (c.c_ubyte * len(pixels)).from_buffer(pixels)
        for i in range(frames):
            pixels[previous:previous + len(blank)] = blank
            start = (600 * width + i * 4) * 4
            pixels[start:start + len(bar)] = bar
            previous = start
            data, written, key, timestamp = pointer(), u32(), int32(), i64()
            start_ns = perf_counter_ns()
            hr = encode(handle, memory, len(pixels), i * 10_000_000 // fps, 0, c.byref(data), c.byref(written), c.byref(key), c.byref(timestamp))
            elapsed = (perf_counter_ns() - start_ns) / 1_000_000
            check(hr, f"encode frame {i}")
            timings.append(elapsed)
            size += written.value
            if key.value: keys.append(i)
        pixels[previous:previous + len(blank)] = blank
        results[setting].extend(timings)
        print(f"setting={setting} rate_mode={mode.value}{qp_result} readback_frames={actual.value} key_indices={keys} bytes={size}")
    finally:
        destroy(handle)
for setting, times in results.items():
    times.sort()
    print(f"setting={setting} samples={len(times)} p50_ms={median(times):.3f} p95_ms={times[(len(times) * 95 + 99) // 100 - 1]:.3f}")
