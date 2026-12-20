"""Bulk TCP reference for one paired link. No video, TLS, control traffic or disk."""
import os
import socket
import threading
import time


def measure():
    address, port = os.environ["RD_LAB_ENDPOINT"].split(":")
    key = bytes.fromhex(os.environ["RD_LAB_TOKEN"])
    with socket.create_connection((address, int(port)), timeout=12) as source, \
            socket.create_connection((address, int(port)), timeout=12) as sink:
        for side, sock in enumerate((source, sink)):
            sock.sendall(key + bytes((1, side)))
            if sock.recv(1) != b"K":
                raise RuntimeError("Pair not registered")
        block = bytes(65536)
        limit = 20 * 1024 * 1024
        received = 0

        def read():
            nonlocal received
            while data := sink.recv(65536):
                received += len(data)

        reader = threading.Thread(target=read)
        reader.start()
        start = time.monotonic()
        sent = 0
        while time.monotonic() - start < 6:
            source.sendall(block)
            sent += len(block)
            pause = sent / limit - (time.monotonic() - start)
            if pause > 0:
                time.sleep(pause)
        source.shutdown(socket.SHUT_WR)
        reader.join(timeout=12)
        elapsed = time.monotonic() - start
        if reader.is_alive() or sent != received:
            raise RuntimeError("Incomplete TCP reference")
        print(f"bytes={received} seconds={elapsed:.3f} tcp_Mbps={received * 8e-6 / elapsed:.3f}", flush=True)


if __name__ == "__main__":
    measure()
