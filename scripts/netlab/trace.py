"""Packet metadata from the private N90 loopback only. No application bytes."""
import base64
import struct
import threading
import time
import zlib


class Trace:
    def __init__(self, long_run=False, stages=1):
        self.remaining = stages
        self.started = False
        self.limit = (32 if long_run else 8) * 1024 * 1024

    def start(self):
        # The private namespace and socket stay the same across qdisc changes.
        if self.started:
            return
        self.started = True
        if (os.readlink("/proc/self/ns/net") == os.readlink("/proc/1/ns/net")
                or socket.if_nameindex() != [(1, "lo")]):
            raise RuntimeError("Capture requires a private loopback")
        self.sock = socket.socket(socket.AF_PACKET, socket.SOCK_DGRAM, socket.htons(0x0800))
        self.sock.bind(("lo", 0x0800))
        self.sock.settimeout(.05)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 2048 * 1024)
        self.sock.setsockopt(socket.SOL_SOCKET, 35, 1)  # SO_TIMESTAMPNS, Linux x64
        self.done = threading.Event()
        self.worker = threading.Thread(target=self.read, daemon=True)
        self.worker.start()

    def read(self):
        self.records = bytearray()
        while not self.done.is_set():
            try:
                head, ancillary, _, _ = self.sock.recvmsg(60, 128)
            except TimeoutError:
                continue
            if len(head) < 28 or head[0] != 0x45 or head[9] not in (6, 17):
                continue
            stamp = time.time_ns()
            for level, code, data in ancillary:
                if level == socket.SOL_SOCKET and code == 35:
                    seconds, ns = struct.unpack("qq", data)
                    stamp = seconds * 10**9 + ns
            size = int.from_bytes(head[2:4], "big")
            src, dst = struct.unpack_from("!HH", head, 20)
            seq = ack = flags = 0
            header = 28
            if head[9] == 6:
                if len(head) < 40:
                    continue
                seq, ack = struct.unpack_from("!II", head, 24)
                flags = head[33]
                header = 20 + (head[32] >> 4) * 4
            if size >= header and len(self.records) < self.limit:
                self.records.extend(struct.pack("!QBBHHHIIB", stamp, head[15], head[9], src, dst,
                                                size - header, seq, ack, flags))

    def stop(self):
        self.remaining -= 1
        if self.remaining:
            return
        self.done.set()
        self.worker.join()
        _, drops = struct.unpack("II", self.sock.getsockopt(263, 6, 8))  # PACKET_STATISTICS
        self.sock.close()
        print(json.dumps(dict(capture=base64.b64encode(zlib.compress(self.records, 1)).decode(),
                              captureDrops=drops, capped=len(self.records) >= self.limit)), flush=True)
