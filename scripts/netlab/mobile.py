"""Back end for the physical device test. Only the loopback synthetic Host is reachable."""
import asyncio
from contextlib import AsyncExitStack
import os
import socket

from tablet_usb import tablet_usb


async def run():
    address, port = os.environ["RD_LAB_ENDPOINT"].split(":")
    remote = address, int(port)
    secret = bytes.fromhex(os.environ["RD_LAB_TOKEN"])

    async def register(channel, side=1):
        reader, writer = await asyncio.open_connection(*remote)
        try:
            writer.write(secret + bytes((channel, side)))
            if await asyncio.wait_for(reader.readexactly(1), 3) != b"K":
                raise ConnectionError("Pair registration failed")
            return reader, writer
        except BaseException:
            writer.close()
            raise

    async def forward(reader, writer):
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()

    async def pair(reader, writer):
        target = None
        try:
            first = await reader.read(65536)
            if not first:
                return
            source, target = await asyncio.open_connection("127.0.0.1", 49327)
            target.write(first)
            tasks = [asyncio.create_task(forward(reader, target)), asyncio.create_task(forward(source, writer))]
            try:
                await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            finally:
                for task in tasks:
                    task.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)
        finally:
            writer.close()
            if target:
                target.close()

    loop = asyncio.get_running_loop()

    auto = os.getenv("RD_VIDEO_AUTO") == "1"

    async def receive(source):
        # A closed loopback UDP listener can report an ICMP port unreachable
        # between retiring the initial QUIC path and binding its replacement.
        if source is not host or not auto:
            return await loop.sock_recv(source, 65536)
        for attempt in range(64):
            try:
                return await loop.sock_recv(source, 65536)
            except OSError as error:
                if getattr(error, "winerror", None) not in (1234, 10054):
                    raise
                if attempt == 0:
                    print("loopbackUdp=unreachable", flush=True)
        raise ConnectionError("Host UDP port remained unavailable")

    async def pump(source, dest):
        if os.getenv("RD_VIDEO_UDP_EXTRA") != "30":
            while True:
                data = await receive(source)
                await loop.sock_sendall(dest, data)

        # N90 caps netem at 60 ms per direction. Only the 180 ms QUIC
        # profile adds another 30 ms on each local UDP leg, in order.
        pending = asyncio.Queue(maxsize=256)

        async def delayed():
            while True:
                due, data = await pending.get()
                await asyncio.sleep(max(0, due - loop.time()))
                await loop.sock_sendall(dest, data)

        timed = os.getenv("RD_VIDEO_EVENT") == "weak"
        first = None
        writer = asyncio.create_task(delayed())
        try:
            while True:
                data = await receive(source)
                if writer.done():
                    writer.result()
                now = loop.time()
                if first is None:
                    first = now
                delay = .030 if not timed or 22 <= now - first < 24 else 0
                pending.put_nowait((now + delay, data))
        finally:
            writer.cancel()
            await asyncio.gather(writer, return_exceptions=True)

    with socket.socket(type=socket.SOCK_DGRAM) as link, socket.socket(type=socket.SOCK_DGRAM) as host:
        link.connect(remote)
        host.connect(("127.0.0.1", 48200))
        link.setblocking(False)
        host.setblocking(False)
        await loop.sock_sendall(link, secret + bytes((0, 1)))
        if await asyncio.wait_for(loop.sock_recv(link, 64), 3) != b"K":
            raise ConnectionError("UDP registration failed")
        channels = await asyncio.gather(*(register(number) for number in range(1, 13)))
        tasks = [asyncio.create_task(pair(*streams)) for streams in channels]
        tasks.extend([asyncio.create_task(pump(host, link)), asyncio.create_task(pump(link, host))])
        print("Mobile gateway ready", flush=True)
        if os.getenv("RD_VIDEO_UDP_EXTRA") == "30":
            print("extraUdpDelayMs=30", flush=True)

        async def shutdown():
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)

        async with AsyncExitStack() as stack:
            stack.push_async_callback(shutdown)
            env = dict(os.environ)
            env.pop("RD_LAB_USB_TICKET", None)
            if env.get("RD_LAB_TABLET") == "usb":
                env["RD_LAB_USB_TICKET"] = await stack.enter_async_context(tablet_usb(register, remote, secret))
                print("tabletLink=usb", flush=True)
            if os.getenv("RD_LAB_VIDEO") == "motion" and os.getenv("RD_LAB_TABLET"):
                host_executable = ("build/video-lab-host/RelaxDesk.Host.exe" if env.get("RD_VIDEO_ENCODER_LAB") == "1"
                                   else "src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe")
                tests = "src/RelaxDesk.Tests/bin/Release/net11.0-windows/RelaxDesk.Tests.dll"
                if env.get("RELAXDESK_INTEL_ENCODER") in ("d3d11", "dynamic", "vpl"):
                    host_executable = "build/intel-host/RelaxDesk.Host.exe"
                    tests = "build/intel-tests/RelaxDesk.Tests.dll"
                process = await asyncio.create_subprocess_exec(
                    "dotnet", tests,
                    "--netlab-path", host_executable, "DirectQuic", env=env)
                try:
                    seconds = int(os.getenv("RD_VIDEO_SECONDS") or 14)
                    if await asyncio.wait_for(process.wait(), seconds + 30 if seconds > 16 else 29):
                        raise RuntimeError("Mobile video run failed")
                finally:
                    if process.returncode is None:
                        process.kill()
                        await process.wait()
            else:
                await asyncio.sleep(31)
            for task in tasks:
                if task.done():
                    task.result()


if __name__ == "__main__":
    asyncio.run(run())
