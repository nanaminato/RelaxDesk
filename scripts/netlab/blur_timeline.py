"""Render measured runs to a standalone SVG. No captured images or device identifiers."""
from html import escape
from pathlib import Path
import sys

from blur import analyze, read


def timeline(logs):
    height = 160 + 155 * len(logs)
    svg = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1200 {height}">',
           '<rect width="100%" height="100%" fill="#f8fafc"/>',
           '<g font-family="Segoe UI, Microsoft YaHei, sans-serif" fill="#14283b">',
           '<text x="38" y="45" font-size="25" font-weight="bold">Android 解码画面的文字误差与关键帧</text>',
           '<text x="38" y="79" font-size="15">取固定与滚动区 MAE 较小者，高于 6 截顶。虚线为 1.5。时间从预热结束算起。</text>',
           '<text x="820" y="79" fill="#097563">● 自然关键帧</text>',
           '<text x="980" y="79" fill="#be3d12">● 强制关键帧</text>']
    for i, log in enumerate(logs):
        row = analyze(log)
        frames, _, _, video = read(log)
        y = 130 + i * 155
        duration = video["seconds"]
        title = escape(log.parent.name)
        svg.append(f'<text x="38" y="{y}" font-size="17" font-weight="bold">{title}</text>')
        if row["stalls"]:
            missed = sum(h["stale"] for h in row["stalls"])
            forced = sum(h["forced"] for h in row["stalls"])
            svg.append(f'<text x="275" y="{y}" font-size="15" fill="#6c4499">'
                       f'紫色区间为停顿后 16 帧，过期 {missed} 次，强制刷新 {forced} 次</text>')
        svg.append(f'<text x="845" y="{y}" font-size="15">严重低谷 {row["severeMs"]} ms</text>')
        svg.append(f'<text x="1040" y="{y}" font-size="15">低谷 {row["lowMs"]} ms</text>')
        y += 102
        svg.append(f'<rect x="75" y="{y-90}" width="1080" height="90" fill="white"/>')
        released = dict(zip(video["stamps"], video["presents"], strict=True))
        for hold in row["stalls"]:
            times = [released[n] for n in range(hold["seq"] + 1, hold["seq"] + 17) if n in released]
            if times:
                left = 75 + 1.08 * times[0] / duration
                width = max(1, 1.08 * (times[-1] - times[0]) / duration)
                svg.append(f'<rect x="{left:.1f}" y="{y-90}" width="{width:.1f}" height="90" fill="#e9defa">'
                           f'<title>#{hold["seq"]} 后首末释放帧</title></rect>')
        for tick in range(0, duration + 1, 10 if duration == 60 else 6):
            x = 75 + 1080 * tick / duration
            svg.append(f'<path stroke="#d5dee7" d="M{x} {y-90}v90"/>')
            svg.append(f'<text x="{x}" y="{y+18}" font-size="12" text-anchor="middle">{tick}s</text>')
        for value in (0, 1.5, 6):
            sy = y - 15 * value
            svg.append(f'<text x="59" y="{sy+4}" text-anchor="end" font-size="12">{value}</text>')
            svg.append(f'<path stroke="#a9b4be" stroke-dasharray="4 4" d="M75 {sy}h1080"/>')
        points = []
        for ms, _, _, _, fixed, moving in video["surfaceSamples"]:
            if 0 <= ms < duration * 1000:
                points.append(f'{75 + 1.08 * ms/duration:.1f},{y - .15 * min(600, fixed, moving):.1f}')
        svg.append(f'<polyline fill="none" stroke="#284e82" stroke-width="1.5" points="{" ".join(points)}"/>')
        for n, ms in released.items():
            frame = frames[n]
            if frame.eligible or frame.key and frame.force:
                color = "#097563" if frame.eligible else "#be3d12"
                svg.append(f'<circle cx="{75 + 1.08 * ms/duration:.1f}" cy="{y-94}" r="3" fill="{color}">'
                           f'<title>#{n} · {ms:.1f} ms · {frame.size} B</title></circle>')
    svg.append('</g></svg>')
    return "\n".join(svg)


if __name__ == "__main__":
    Path(sys.argv[1]).write_text(timeline([Path(arg) for arg in sys.argv[2:]]), encoding="utf-8")
