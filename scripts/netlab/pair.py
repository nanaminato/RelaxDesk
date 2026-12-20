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

    async def accept(reader, writer):
        inner = None
        try:
            if writer.get_extra_info("peername")[0] != peer:
                return
            channel, side = identify(await aio.wait_for(reader.readexactly(26), 2))
            if (channel, side) in active or channel not in channels and not hop.tcp:
                return
            active.add((channel, side))
            if channel not in channels:
                channels[channel] = hop.tcp.pop()
            incoming, inner = await aio.open_connection(sock=channels[channel][side])
            writer.write(b"K")
            await aio.gather(copy(reader, inner), copy(incoming, writer))
        except (OSError, ValueError, TimeoutError, aio.IncompleteReadError):
            pass
        finally:
            writer.close()
            if inner:
                inner.close()

    udp = socket.socket(type=socket.SOCK_DGRAM)
    udp.setblocking(False)
    udp.bind(bind)
    pairs, endpoints, clients = {}, {}, {}

    def send(source, destination):
        try:
            data = source.recv(65536)
            if destination in clients:
                udp.sendto(data, clients[destination])
        except BlockingIOError:
            pass

    def receive():
        try:
            data, addr = udp.recvfrom(65536)
            if addr[0] != peer:
                return
            if addr in endpoints:
                endpoints[addr].send(data)
                return
            channel, side = identify(data)
            if (channel, side) in clients or channel not in pairs and not hop.udp:
                return
            if channel not in pairs:
                pairs[channel] = hop.udp.pop()
            sock = pairs[channel][side]
            endpoints[addr] = sock
            clients[channel, side] = addr
            loop.add_reader(sock, send, sock, (channel, side))
            udp.sendto(b"K", addr)
        except (ValueError, BlockingIOError):
            pass

    with udp:
        async with await aio.start_server(lambda r, w: start(accept(r, w)), *bind):
            hop.advance()
            loop.add_reader(udp, receive)
            print(token.hex(), flush=True)
            try:
                await aio.wait_for(done.wait(), 36)
            finally:
                loop.remove_reader(udp)
                for task in tasks:
                    task.cancel()
                print(json.dumps(dict(hop.advance(True), tcp=len(channels), udp=len(pairs))), flush=True)


gateway, peer, port, rate, delay, loss = sys.argv[1:]
stage = dict(durationMs=36000, rateMbps=int(rate), delayMs=int(delay), lossPercent=int(loss), queuePackets=96)
plan = dict(protocol="all", stages=[stage] + [dict(stage, durationMs=2000)] * 2)
run_packet(((gateway, int(port)), peer), plan, paired, **({"high_capacity": True} if int(rate) == 500 else {}))
