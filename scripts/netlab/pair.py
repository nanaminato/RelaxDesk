"""Loaded alongside RelaxNetLab's packet.py. No forwarding to arbitrary destinations."""
import secrets
import sys


async def paired(profile, scenario, hop):
    bind, peer = profile
    token = secrets.token_bytes(24)
    done = aio.Event()
    loop = aio.get_running_loop()
    loop.add_reader(0, done.set)
    tasks = set()

    def start(coro):
        task = aio.create_task(coro)
        tasks.add(task)
        task.add_done_callback(tasks.discard)

    def identify(data):
        if len(data) == 26 and secrets.compare_digest(data[:24], token) and data[25] < 2:
            return data[24], data[25]
        raise ValueError("Bad handshake")

    async def copy(reader, writer):
        while chunk := await reader.read(65536):
            writer.write(chunk)
            await writer.drain()
        writer.write_eof()

    channels = {}
    active = set()
    mobile = aio.Queue()
    flows = {}
    totals = {}

    def record(channel, side, sock):
        info = sock.getsockopt(socket.IPPROTO_TCP, socket.TCP_INFO, 104)
        totals[f"{channel}.{side}"] = dict(port=sock.getsockname()[1],
            retrans=int.from_bytes(info[100:104], "little"),
            srttUs=int.from_bytes(info[68:72], "little"))

    async def accept(reader, writer, device=False):
        inner = None
        try:
            if writer.get_extra_info("peername")[0] != (tablet if device else peer):
                return
            if device:
                channel, side = await aio.wait_for(mobile.get(), 2), 0
            else:
                channel, side = identify(await aio.wait_for(reader.readexactly(26), 2))
            if (channel, side) in active or channel not in channels and not hop.tcp:
                return
            active.add((channel, side))
            if channel not in channels:
                channels[channel] = hop.tcp.pop()
            incoming, inner = await aio.open_connection(sock=channels[channel][side])
            flows[channel, side] = channels[channel][side]
            if not device:
                writer.write(b"K")
                if tablet and side == 1:
                    mobile.put_nowait(channel)
            await aio.gather(copy(reader, inner), copy(incoming, writer))
        except (OSError, ValueError, TimeoutError, aio.IncompleteReadError):
            pass
        finally:
            writer.close()
            if inner:
                record(channel, side, flows.pop((channel, side)))
                inner.close()

    udp = socket.socket(type=socket.SOCK_DGRAM)
    udp.setblocking(False)
    udp.bind(bind)
    pairs, endpoints, clients = {}, {}, {}
    events = VideoEvents(event, loop)

    def send(source, destination):
        try:
            data = source.recv(65536)
            if destination in clients:
                sender = local if tablet and destination == (0, 0) else udp
                if destination[1] == 0 and event != "off" and events.intercept(sender, data, clients[destination]):
                    return
                sender.sendto(data, clients[destination])
        except BlockingIOError:
            pass

    def receive(device=False):
        try:
            data, addr = (local if device else udp).recvfrom(65536)
            if addr[0] != (tablet if device else peer):
                return
            if addr in endpoints:
                endpoints[addr].send(data)
                return
            if device and (0, 1) not in clients:
                return
            channel, side = (0, 0) if device else identify(data)
            if (channel, side) in clients or channel not in pairs and not hop.udp:
                return
            if channel not in pairs:
                pairs[channel] = hop.udp.pop()
            sock = pairs[channel][side]
            endpoints[addr] = sock
            clients[channel, side] = addr
            loop.add_reader(sock, send, sock, (channel, side))
            if device:
                sock.send(data)
            else:
                udp.sendto(b"K", addr)
        except (ValueError, BlockingIOError):
            pass

    from contextlib import AsyncExitStack
    with udp, socket.socket(type=socket.SOCK_DGRAM) as local:
        async with AsyncExitStack() as stack:
            await stack.enter_async_context(await aio.start_server(lambda r, w: start(accept(r, w)), *bind))
            if tablet:
                # The physical client speaks the unmodified TLS/QUIC protocol.
                local.setblocking(False)
                local.bind((lan, 48200))
                loop.add_reader(local, receive, True)
                await stack.enter_async_context(await aio.start_server(
                    lambda r, w: start(accept(r, w, True)), lan, 48200))
            hop.advance()
            loop.add_reader(udp, receive)
            print(token.hex(), flush=True)
            try:
                await aio.wait_for(done.wait(), stage_seconds)
            finally:
                if tablet:
                    loop.remove_reader(local)
                loop.remove_reader(udp)
                for key, sock in flows.items():
                    record(*key, sock)
                for task in tasks:
                    task.cancel()
                extra = events.finish() if event != "off" else {}
                print(json.dumps(dict(hop.advance(True), flows=totals, tcp=len(channels), udp=len(pairs), **extra)), flush=True)


gateway, peer, port, rate, delay, loss, trace, lan, tablet, event, duration, jitter = sys.argv[1:]
stage_seconds = int(duration)
if not 36 <= stage_seconds <= 1236:
    raise ValueError("Bad stage duration")
stage = dict(durationMs=stage_seconds * 1000, rateMbps=int(rate), delayMs=int(delay), jitterMs=int(jitter), lossPercent=int(loss), queuePackets=96)
plan = dict(protocol="all", stages=[stage] + [dict(stage, durationMs=2000)] * 2)
options = {"high_capacity": True} if int(rate) == 500 else {}
if trace == "1":
    options["observer"] = Trace(stage_seconds > 300 or int(rate) >= 100 and stage_seconds > 36)
if stage_seconds > 36:
    options["video_soak"] = True
run_packet(((gateway, int(port)), peer), plan, paired, **options)
