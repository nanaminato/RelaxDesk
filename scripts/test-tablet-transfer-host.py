"""Run an opt-in Windows desktop fixture through a single attached Android device."""
import argparse
import base64
import getpass
import hashlib
import json
from pathlib import Path
import secrets
import subprocess
import sys


def verifier(check):
    password = secrets.token_hex(16) if check else getpass.getpass("Temporary mobileqa password: ")
    if not 8 <= len(password) <= 128:
        raise ValueError("Choose a password of 8 to 128 characters")
    salt = secrets.token_bytes(32)
    digest = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 600_000)
    return json.dumps(dict(UserName="mobileqa", Salt=base64.b64encode(salt).decode(),
                           Hash=base64.b64encode(digest).decode()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path, help="RelaxDesk.Host.dll built with RelaxDeskTabletAcceptance=true")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--serial", help="adb device serial for the manual transfer test")
    group.add_argument("--check", action="store_true", help="Test certificate, listener and cleanup without a device")
    args = parser.parse_args()
    if args.host.name.lower() != "relaxdesk.host.dll" or not args.host.is_file():
        parser.error("Specify the fixture DLL")
    if not args.check and not sys.stdin.isatty():
        parser.error("Approval requires an interactive console")
    host = ["dotnet", str(args.host.resolve())]
    subprocess.run(host + ["--direct-control-ticket-contract"], check=True)
    config = verifier(args.check)
    reverse = ["adb", "-s", args.serial, "reverse"] if args.serial else []
    bound = False
    root = None
    ready = False
    with subprocess.Popen(host + ["--tablet-transfer-fixture"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
                          creationflags=subprocess.CREATE_NEW_PROCESS_GROUP) as process:
        def send(message):
            process.stdin.write(message + "\n")
            process.stdin.flush()

        try:
            send(config)
            for line in process.stdout:
                if line.startswith("RD_FIXTURE_UPLOADS "):
                    root = Path(line.removeprefix("RD_FIXTURE_UPLOADS ").strip())
                    print("Temporary uploads (removed on exit):", root)
                if not line.startswith("RD_EVENT "):
                    continue
                event = json.loads(line[9:])
                kind = event["type"]
                if kind == "listening" and not ready:
                    if not root or not root.is_dir() or not event["serverFingerprint"]:
                        raise RuntimeError("Incomplete fixture startup")
                    ready = True
                    if args.check:
                        (root / "cleanup-test.bin").write_bytes(b"test")
                        break
                    subprocess.run(reverse + ["--no-rebind", "tcp:48200", f"tcp:{event['port']}"], check=True)
                    bound = True
                    print("Tablet: mobileqa at 127.0.0.1:48200. Verify SHA-256", event["serverFingerprint"])
                    print("Ctrl+C stops sharing. Verify uploaded files before stopping.")
                elif kind == "approval-request":
                    print("Physical desktop access requested by", event["deviceFingerprint"])
                    approve = (bound and event["passwordLogin"] and event["clientPlatform"] == "Android"
                               and event["deviceFingerprint"] and input("Type APPROVE for this tablet: ") == "APPROVE")
                    send(("APPROVE " if approve else "DENY ") + event["sessionId"])
                elif kind in ("approved", "session-ended", "file-received"):
                    print(kind, flush=True)
        except KeyboardInterrupt:
            print("Stopping fixture")
        finally:
            try:
                if process.poll() is None:
                    try:
                        send("STOP")
                    except OSError:
                        pass  # The fixture may already have reached its deadline.
                    process.wait(timeout=15)
            finally:
                if bound:
                    subprocess.run(reverse + ["--remove", "tcp:48200"], check=True)
        if not ready or process.returncode or root is None or root.parent.exists():
            raise RuntimeError("Fixture startup, shutdown or temporary directory cleanup failed")
    print("PASS tablet fixture startup and cleanup")


if __name__ == "__main__":
    main()
