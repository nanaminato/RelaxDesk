"""Compare two GOP configurations on the Windows software H.264 encoder."""

import argparse
import ctypes as c
from pathlib import Path
from statistics import median
from time import perf_counter_ns

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("native_dll", type=Path, help="Path to the freshly built RelaxDesk.Native.dll")
args = parser.parse_args()
dll = c.CDLL(str(args.native_dll.resolve(strict=True)))
pointer, u32, i64, int32 = c.c_void_p, c.c_uint32, c.c_int64, c.c_int32
create = dll.rd_encoder_create_with_gop
create.argtypes = [pointer, u32, u32, u32, u32, int32, u32, c.POINTER(pointer)]
read_gop = dll.rd_encoder_gop_frames
read_gop.argtypes = [pointer, c.POINTER(u32)]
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
results = {0: [], 2: []}

def check(result, operation):
    if result != 0:
        raise RuntimeError(f"{operation} failed with result {result:#x}")


for gop in (0, 2, 2, 0, 0, 2):
    handle = pointer()
    check(create(None, width, height, fps, bitrate, 0, gop, c.byref(handle)), "create encoder")
    actual = u32()
    try:
        check(read_gop(handle, c.byref(actual)), "read GOP")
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
        results[gop].extend(timings)
        print(f"gop_pref={gop} readback_frames={actual.value} key_indices={keys} bytes={size}")
    finally:
        destroy(handle)
for gop, times in results.items():
    times.sort()
    print(f"gop_pref={gop} samples={len(times)} p50_ms={median(times):.3f} p95_ms={times[(len(times) * 95 + 99) // 100 - 1]:.3f}")
