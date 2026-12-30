"""Private gateway test only. Impair the viewer-bound UDP stream after shaping."""


class VideoEvents:
    def __init__(self, mode, loop):
        self.mode, self.loop = mode, loop
        self.packets = self.count = self.errors = 0
        self.lost = 0
        self.pending = None
        self.total_ms = 0.
        self.first = None
        self.remaining = 0
        self.bursts = []

    def intercept(self, sender, packet, target):
        self.packets += 1
        if self.mode == "refresh":
            # Two bounded bursts after the tablet has started. Count only
            # full-size viewer-bound UDP packets, without inspecting payloads.
            now = self.loop.time()
            if self.first is None:
                self.first = now
            if len(packet) < 1000:
                return False
            index = len(self.bursts)
            if not self.remaining and index < 2 and now - self.first >= (22, 30)[index]:
                self.bursts.append(round(1000 * (now - self.first)))
                self.remaining = 8
            if self.remaining:
                self.remaining -= 1
                self.count += 1
                self.lost += 1
                return True
            return False
        if self.packets < 200:
            return False
        if self.mode in ("burst", "mixed") and self.packets % 200 in (0, 1):
            self.count += 1
            self.lost += 1
            return True
        if self.mode in ("late", "mixed") and self.packets % 100 == 0 and self.pending is None:
            start = self.loop.time()

            def release():
                self.pending = None
                try:
                    sender.sendto(packet, target)
                    self.count += 1
                    self.total_ms += 1000 * (self.loop.time() - start)
                except OSError:
                    self.errors += 1

            self.pending = self.loop.call_later(.037, release)
            return True
        return False

    def finish(self):
        if self.pending is not None:
            self.pending.cancel()
        return dict(**({"eventBurstMs": self.bursts} if self.mode == "refresh" else {}),
                    event=self.mode, eventPackets=self.packets, eventCount=self.count,
                    eventErrors=self.errors, eventCancelled=int(self.pending is not None),
                    eventLost=self.lost, eventDelayed=self.count - self.lost,
                    eventMeanMs=round(self.total_ms / max(1, self.count - self.lost), 3))
