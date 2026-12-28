"""Local preflight for the Relay lab. Pairs authenticated sockets, optional deterministic UDP loss."""
import argparse
import asyncio
import os
import json
import secrets
import socket
import sys


class Pairs(asyncio.DatagramProtocol):
    def __init__(self, interval):
        self.interval = interval
        self.media = self.lost = 0
        self.key = secrets.token_bytes(24)
        self.tcp = {}
        self.udp = {}
        self.sources = {}

    def identify(self, data):
        if len(data) == 26 and data[-1] < 2 and secrets.compare_digest(data[:24], self.key):
            return data[-2], data[-1]
        raise ValueError("Invalid pair registration")

    async def accept(self, reader, writer):
        try:
            channel, side = self.identify(await asyncio.wait_for(reader.readexactly(26), 3))
            own = self.tcp.setdefault((channel, side), asyncio.Future())
            if own.done():
                return
            peer = self.tcp.setdefault((channel, 1-side), asyncio.Future())
            writer.write(b'K')
            own.set_result(writer)
            other = await asyncio.wait_for(peer, 3)
            while chunk := await reader.read(65536):
                other.write(chunk)
                await other.drain()
        except (ValueError, TimeoutError, ConnectionError, asyncio.IncompleteReadError):
            pass
        finally:
            writer.close()

    def connection_made(self, transport):
        self.transport = transport

    def datagram_received(self, data, source):
        if source not in self.sources:
            try:
                channel, side = self.identify(data)
            except ValueError:
                return
            if (channel, side) not in self.udp:
                self.udp[channel, side] = source
                self.sources[source] = channel, 1-side
                self.transport.sendto(b'K', source)
        elif target := self.udp.get(self.sources[source]):
            # Test only. Let the association start, then cut large datagrams
            # at a fixed interval. Do not parse ciphertext or shape TCP.
            if self.interval and len(data) >= 1000:
                self.media += 1
                if self.media > 300 and self.media % self.interval == 0:
                    self.lost += 1
                    return
            self.transport.sendto(data, target)


async def main(command, interval, expect):
    pairs = Pairs(interval)
    # TCP and UDP can have different reserved port ranges on Windows.
    for attempt in range(10):
        server = await asyncio.start_server(pairs.accept, '127.0.0.1', 0)
        addr = server.sockets[0].getsockname()
        udp = socket.socket(type=socket.SOCK_DGRAM)
        try:
            udp.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1024 * 1024)
            udp.bind(addr)
            break
        except OSError:
            server.close()
            await server.wait_closed()
            udp.close()
            if attempt == 9:
                raise
    transport, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda: pairs, sock=udp)
    async with server:
        try:
            env = dict(os.environ, RD_LAB_ENDPOINT=f'127.0.0.1:{addr[1]}', RD_LAB_TOKEN=pairs.key.hex())
            child = await asyncio.create_subprocess_exec(*command, env=env, stdout=asyncio.subprocess.PIPE)
            try:
                stdout, _ = await asyncio.wait_for(child.communicate(), 48)
                sys.stdout.buffer.write(stdout)
                if not child.returncode and expect:
                    samples = [json.loads(line.removeprefix(b"RELAY_SAMPLE ")) for line in stdout.splitlines()
                               if line.startswith(b"RELAY_SAMPLE ")]
                    if len(samples) != 1 or samples[0]["quic_frames"] == 0:
                        raise RuntimeError("Missing QUIC sample")
                    if expect == "loss-fallback":
                        if not pairs.lost or samples[0]["loss_fallbacks"] == 0:
                            raise RuntimeError("No persistent-loss fallback")
                    elif samples[0]["fallbacks"]:
                        raise RuntimeError("Unexpected fallback")
                return child.returncode
            finally:
                if child.returncode is None:
                    child.kill()
                    await child.wait()
        finally:
            transport.close()
            print(f"Loopback large datagrams={pairs.media} injected drops={pairs.lost}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--drop-every", type=int, choices=(0, 20, 50, 100, 200), default=0)
    parser.add_argument("--expect", choices=("loss-fallback", "steady"))
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    sys.exit(asyncio.run(main(args.command, args.drop_every, args.expect)))
