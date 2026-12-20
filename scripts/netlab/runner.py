"""Run one local test over the private Linux N90 hop with an ephemeral pair token."""
import base64
import ipaddress
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import zlib

import paramiko


def run(root, target, user, peer, port, rate, delay, loss, *child):
    tailnet = ipaddress.ip_network("100.64.0.0/10")
    if not all(ipaddress.ip_address(ip) in tailnet for ip in (target, peer)) or target == peer:
        raise ValueError("Expected two distinct Tailscale IPv4 addresses")
    if int(rate) not in (1, 2, 5, 20, 100, 500) or not 48000 <= int(port) <= 49000:
        raise ValueError("Bad profile")
    source = (Path(root) / "src/RelaxNetLab.Linux/packet.py").read_bytes()
    source += b"\n" + Path(__file__).with_name("pair.py").read_bytes()
    encoded = base64.b64encode(zlib.compress(source)).decode("ascii")
    loader = f"import zlib,base64;exec(zlib.decompress(base64.b64decode('{encoded}')))"
    command = shlex.join(["sudo", "-S", "-p", "", "--", "systemd-run", "--quiet", "--pipe", "--collect", "--wait",
                          "-p", "RuntimeMaxSec=55", "-p", "TimeoutStopSec=2", "-p", "KillMode=control-group",
                          "-p", "ProtectHome=yes", "-p", "PrivateTmp=yes", "-p", "NoNewPrivileges=yes",
                          "/usr/bin/python3", "-I", "-c", loader, target, peer, port, rate, delay, loss])
    with paramiko.SSHClient() as client:
        client.load_host_keys(str(Path.home() / ".ssh/known_hosts"))
        password = sys.stdin.readline().rstrip("\r\n")
        client.connect(target, username=user, password=password, allow_agent=False, look_for_keys=False, timeout=6)
        control, out, errors = client.exec_command(command, timeout=45)
        control.write(password+"\n")
        control.flush()
        def failure():
            log = errors.read().decode(errors="replace")
            return RuntimeError("\n".join(line for line in log.splitlines() if len(line) < 300))

        token = out.readline().strip()
        if len(bytes.fromhex(token)) != 24:
            raise failure()
        print(f"netem Mbps={rate} delay_ms={delay} loss_percent={loss} queue=96", flush=True)
        try:
            env = dict(os.environ, RD_LAB_ENDPOINT=f"{target}:{port}", RD_LAB_TOKEN=token,
                       RD_LAB_RATE=rate, RD_LAB_DELAY=delay, RD_LAB_LOSS=loss)
            code = subprocess.run(child, env=env, timeout=34, stdin=subprocess.DEVNULL).returncode
        finally:
            control.channel.shutdown_write()
            lines = out.readlines()
            print("".join(lines), end="", flush=True)
            if out.channel.recv_exit_status() or len(lines) != 2 or not json.loads(lines[1])["packetCleanup"]:
                raise failure()
        counters = json.loads(lines[0])
        if not min(counters["hopUpPackets"], counters["hopDownPackets"]):
            raise RuntimeError("Empty kernel hop")
        return code


if __name__ == "__main__":
    sys.exit(run(*sys.argv[1:]))
