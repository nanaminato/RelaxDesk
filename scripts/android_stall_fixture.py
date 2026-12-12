"""Pause delivery on an isolated synthetic Host fixture without touching device networking."""
import socket
import threading
import time


class StalledLoopback:
    def __init__(self, host_port: int):
        self.target = ("127.0.0.1", host_port)
        self.ready = threading.Event()
        self.ready.set()
        self.listener = socket.socket()
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen()
        self.port = self.listener.getsockname()[1]
        threading.Thread(target=self._accept, daemon=True).start()

    def pause(self, seconds: int):
        self.ready.clear()
        try:
            time.sleep(seconds)
        finally:
            self.ready.set()

    def close(self):
        self.ready.set()
        self.listener.close()

    def _accept(self):
        while True:
            try:
                client, _ = self.listener.accept()
            except OSError:
                return
            try:
                # The synthetic Host bounds a single socket write to two seconds.
                # Buffer this low-rate fixture so a pause tests the Viewer deadline.
                host = socket.socket()
                host.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 * 1024 * 1024)
                host.connect(self.target)
            except OSError:
                host.close()
                client.close()
                continue
            for pair in ((client, host), (host, client)):
                threading.Thread(target=self._forward, args=pair, daemon=True).start()

    def _forward(self, source, dest):
        try:
            while data := source.recv(65536):
                self.ready.wait()
                dest.sendall(data)
        except OSError:
            pass
        finally:
            for endpoint in (source, dest):
                try:
                    endpoint.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                endpoint.close()
