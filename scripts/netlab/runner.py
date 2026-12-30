"""Run one local test over the private Linux N90 hop with an ephemeral pair token."""
import base64
import ipaddress
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import time
import zlib
import uuid

import paramiko


def run(root, target, user, peer, port, rate, delay, loss, *child):
    tailnet = ipaddress.ip_network("100.64.0.0/10")
    if not all(ipaddress.ip_address(ip) in tailnet for ip in (target, peer)) or target == peer:
        raise ValueError("Expected two distinct Tailscale IPv4 addresses")
    if int(rate) not in (1, 2, 5, 20, 100, 500) or not 48000 <= int(port) <= 49000:
        raise ValueError("Bad profile")
    lan = os.getenv("RD_LAB_LAN", "")
    tablet = os.getenv("RD_LAB_TABLET", "")
    wired = tablet == "usb"
    if wired:
        if lan or child[:2] != ("python", "scripts/netlab/mobile.py") or not os.getenv("RD_VIDEO_ADB"):
            raise ValueError("Expected a dedicated USB video test")
    elif lan or tablet:
        network = ipaddress.ip_network(lan + "/24", strict=False)
        if (not all(ipaddress.ip_address(i) in network and ipaddress.ip_address(i).is_private
                    and not ipaddress.ip_address(i).is_loopback for i in (lan, tablet))
                or lan == tablet or network.version != 4 or child[:2] != ("python", "scripts/netlab/mobile.py")):
            raise ValueError("Expected a dedicated LAN peer and the mobile test endpoint")
    source = (Path(root) / "src/RelaxNetLab.Linux/packet.py").read_bytes()
    capture = os.getenv("RD_LAB_CAPTURE")
    seconds = int(os.getenv("RD_VIDEO_SECONDS") or 14) if os.getenv("RD_LAB_VIDEO") == "motion" else 14
    if not 5 <= seconds <= 1200 or seconds > 16 and not capture:
        raise ValueError("Expected 5–1200 seconds and a trace for long tests")
    extra = seconds + 10 if seconds > 16 else 0
    stage_seconds = 36 if not extra else extra + 26
    relay = len(child) == 5 and child[2] in ("--relay-lab-wss", "--relay-lab-quic")
    jitter = int(os.getenv("RD_RELAY_LAB_JITTER") or 0) if relay else 0
    if not 0 <= jitter <= min(30, int(delay)):
        raise ValueError("Invalid gateway jitter")
    event = os.getenv("RD_VIDEO_EVENT") or "off"
    if event != "off" and (not capture or event not in ("burst", "late", "mixed", "refresh", "weak") or os.getenv("RD_LAB_VIDEO") != "motion"):
        raise ValueError("UDP events require an instrumented video run")
    if event == "weak" and (not tablet or seconds < 22):
        raise ValueError("Weak interval requires at least 22 measured seconds on a tablet")
    if capture:
        source += b"\n" + Path(__file__).with_name("trace.py").read_bytes()
    source += b"\n" + Path(__file__).with_name("events.py").read_bytes()
    source += b"\n" + Path(__file__).with_name("pair.py").read_bytes()
    encoded = base64.b64encode(zlib.compress(source)).decode("ascii")
    loader = f"import zlib,base64;exec(zlib.decompress(base64.b64decode('{encoded}')))"
    command = shlex.join(["sudo", "-S", "-p", "", "--", "systemd-run", "--quiet", "--pipe", "--collect", "--wait",
                          "-p", f"RuntimeMaxSec={stage_seconds + 19}", "-p", "TimeoutStopSec=2", "-p", "KillMode=control-group",
                          "-p", "ProtectHome=yes", "-p", "PrivateTmp=yes", "-p", "NoNewPrivileges=yes",
                          "/usr/bin/python3", "-I", "-c", loader, target, peer, port, rate, delay, loss, "1" if capture else "0", lan, "" if wired else tablet, event, str(stage_seconds), str(jitter), "1" if wired else "0"])
    with paramiko.SSHClient() as client:
        client.load_host_keys(str(Path.home() / ".ssh/known_hosts"))
        password = sys.stdin.readline().rstrip("\r\n")
        client.connect(target, username=user, password=password, allow_agent=False, look_for_keys=False, timeout=6)
        if relay and time.time() + stage_seconds + 30 >= int(os.environ["RD_RELAY_LAB_END"]):
            raise TimeoutError("Insufficient time for a bounded Relay worker")
        control, out, errors = client.exec_command(command, timeout=stage_seconds + 9)
        control.write(password+"\n")
        control.flush()
        def failure():
            log = errors.read().decode(errors="replace")
            return RuntimeError("\n".join(line for line in log.splitlines() if len(line) < 300))

        token = out.readline().strip()
        if len(bytes.fromhex(token)) != 24:
            raise failure()
        print(f"netem Mbps={rate} delay_ms={delay} loss_percent={loss} queue=96 jitter_ms={jitter}", flush=True)
        try:
            env = dict(os.environ, RD_LAB_ENDPOINT=f"{target}:{port}", RD_LAB_TOKEN=token,
                       RD_LAB_RATE=rate, RD_LAB_DELAY=delay, RD_LAB_LOSS=loss)
            code = subprocess.run(child, env=env, timeout=stage_seconds - 2, stdin=subprocess.DEVNULL).returncode
        finally:
            control.channel.shutdown_write()
            lines = out.readlines()
            if capture and lines and "capture" in lines[0]:
                report = json.loads(lines.pop(0))
                raw = zlib.decompress(base64.b64decode(report.pop("capture")))
                directory = Path(capture)
                directory.mkdir(parents=True, exist_ok=True)
                name = uuid.uuid4().hex
                (directory / (name + ".bin")).write_bytes(raw)
                print(f"trace={name} packets={len(raw)//25} drops={report['captureDrops']} capped={report['capped']}", flush=True)
                if not raw or report["capped"] or report["captureDrops"]:
                    raise RuntimeError("Incomplete packet capture")
            elif capture:
                raise failure()
            print("".join(lines), end="", flush=True)
            if out.channel.recv_exit_status() or len(lines) != 2 or not json.loads(lines[1])["packetCleanup"]:
                raise failure()
        counters = json.loads(lines[0])
        if not min(counters["hopUpPackets"], counters["hopDownPackets"]):
            raise RuntimeError("Empty kernel hop")
        return code


if __name__ == "__main__":
    sys.exit(run(*sys.argv[1:]))
