"""Only for the USB lab. Both directions still traverse the paired N90 sockets."""
import asyncio
from contextlib import AsyncExitStack, asynccontextmanager
import os
import secrets
import socket


async def reverse(*args):
    bridge = await asyncio.create_subprocess_exec("adb", "-t", str(int(os.environ["RD_VIDEO_ADB"])),
                                                 "reverse", *args, stdout=asyncio.subprocess.DEVNULL)
    if await bridge.wait():
        raise RuntimeError("Unable to manage dedicated video reverse port")


@asynccontextmanager
async def tablet_usb(register, remote, secret):
    loop = asyncio.get_running_loop()
    ticket = secrets.token_bytes(24)
    channel = 0
    attached = False

    async def duplex(a, b):
        tasks = [asyncio.create_task(a), asyncio.create_task(b)]
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)

    async def copy(reader, writer):
        while chunk := await reader.read(65536):
            writer.write(chunk)
            await writer.drain()

    async def tcp(reader, writer):
        nonlocal channel
        target = None
        try:
            if channel >= 12:
                return
            channel += 1
            source, target = await register(channel, 0)
            await duplex(copy(reader, target), copy(source, writer))
        except ConnectionError:
            pass
        finally:
            writer.close()
            if target:
                target.close()

    async def udp(reader, writer):
        nonlocal attached
        try:
            request = await asyncio.wait_for(reader.readexactly(len(ticket)), 3)
            if attached or not secrets.compare_digest(request, ticket):
                return
            attached = True
            with socket.socket(type=socket.SOCK_DGRAM) as link:
                link.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 512 * 1024)
                link.connect(remote)
                link.setblocking(False)
                await loop.sock_sendall(link, secret + bytes((0, 0)))
                if await asyncio.wait_for(loop.sock_recv(link, 64), 3) != b"K":
                    raise ConnectionError("Viewer UDP registration failed")

                print("usbUdp=registered", flush=True)
                counts = [0, 0]

                async def upload():
                    while True:
                        size = int.from_bytes(await reader.readexactly(2), "big")
                        if not 0 < size <= 2048:
                            raise ValueError("Unexpected datagram length")
                        await loop.sock_sendall(link, await reader.readexactly(size))
                        counts[0] += 1

                async def download():
                    while data := await loop.sock_recv(link, 2049):
                        if len(data) > 2048:
                            raise ValueError("Oversized lab datagram")
                        counts[1] += 1
                        writer.write(len(data).to_bytes(2, "big") + data)
                        await writer.drain()

                try:
                    await duplex(upload(), download())
                finally:
                    print(f"usbUdp up={counts[0]} down={counts[1]}", flush=True)
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        finally:
            writer.close()

    active = set()

    def accept(handler):
        def start(reader, writer):
            task = asyncio.create_task(handler(reader, writer))
            active.add(task)
            task.add_done_callback(active.discard)
        return start

    async def stop_clients():
        for task in active:
            task.cancel()
        await asyncio.gather(*active, return_exceptions=True)

    async with AsyncExitStack() as stack:
        for port, handler in ((48200, tcp), (48201, udp)):
            server = await asyncio.start_server(accept(handler), "127.0.0.1", 0)
            stack.push_async_callback(server.wait_closed)
            stack.push_async_callback(stop_clients)
            stack.callback(server.close)
            local = server.sockets[0].getsockname()[1]
            await reverse("--no-rebind", f"tcp:{port}", f"tcp:{local}")
            stack.push_async_callback(reverse, "--remove", f"tcp:{port}")
        yield ticket.hex()
