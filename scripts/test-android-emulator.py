#!/usr/bin/env python3
"""Install and exercise the actual Android UI on a disposable emulator."""
import argparse
from collections import deque
import base64
import hashlib
import json
import os
import queue
import re
import secrets
import socket
import subprocess
import threading
import time
import tempfile
from pathlib import Path
import xml.etree.ElementTree as ET

PACKAGE = "com.relaxdesk.viewer.probe"


def run(*args: str, timeout: int = 30) -> str:
    return subprocess.check_output(args, encoding="utf-8", timeout=timeout).strip()


def smoke(adb: str, serial: str, aapt: str, apk: str, fixture: tuple[str, str] | None,
          api: int = 37, quic_host: str | None = None, switch_network: bool = False,
          require_quic_rtt: bool = False, require_ice_runtime: bool = False,
          require_opus_audio: bool = False, usb_audio_device: bool = False,
          audio_hold_seconds: int = 0, video_settings_host: str | None = None,
          encoder_fallback_host: str | None = None, stall_test: bool = False, rebind_test: bool = False) -> None:
    if not usb_audio_device and not re.fullmatch(r"emulator-\d+", serial):
        raise ValueError("A local disposable emulator serial is required.")

    def device(*args: str, timeout: int = 30) -> str:
        return run(adb, "-s", serial, *args, timeout=timeout)

    device("wait-for-device", timeout=180)
    deadline = time.monotonic() + 210
    while device("shell", "getprop", "sys.boot_completed") != "1":
        if time.monotonic() > deadline:
            raise TimeoutError("Android did not finish its normal boot")
        time.sleep(2)
    assert (device("shell", "getprop", "ro.kernel.qemu") == "1") != usb_audio_device, "Wrong device type"
    assert device("shell", "getprop", "ro.build.version.sdk") == str(api), "Wrong Android API"
    abi = "arm64-v8a" if usb_audio_device else "x86_64"
    assert device("shell", "getprop", "ro.product.cpu.abi") == abi, "Wrong ABI"
    print(f"PASS Android API {api} {abi} device ready", flush=True)

    badging = run(aapt, "dump", "badging", apk)
    start = re.search(r"^launchable-activity: name='([^']+)'", badging, re.MULTILINE)
    if not start or "package: name='" + PACKAGE + "'" not in badging:
        raise ValueError("Unexpected APK launcher or package")
    assert "Success" in device("install", "--no-incremental", "-r", apk, timeout=60)
    print("PASS APK install", flush=True)

    def wait_node(predicate, label: str) -> dict:
        deadline = time.monotonic() + 80
        while time.monotonic() < deadline:
            try:
                report = "/sdcard/relaxdesk-ci-layout.xml"
                device("shell", "uiautomator", "dump", report, timeout=15)
                root = ET.fromstring(device("shell", "cat", report, timeout=5))
                for n in root.iter("node"):
                    if predicate(n.attrib) and n.get("enabled") != "false":
                        return n.attrib
                    if n.get("resource-id") == "com.android.systemui:id/ok":
                        tap(n.attrib)
                        break
                    if (n.get("text") or "").startswith("设备密钥自检未通过"):
                        raise RuntimeError(n.attrib["text"])
            except (subprocess.SubprocessError, ET.ParseError):
                pass
            time.sleep(1)
        raise TimeoutError(f"Expected UI state not found: {label}")

    def node(text: str) -> dict:
        return wait_node(lambda n: (n.get("text") or "").casefold() == text.casefold(), text)

    def tap(view: dict) -> None:
        x1, y1, x2, y2 = map(int, re.findall(r"\d+", view["bounds"]))
        device("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))

    def turn_off_live_metrics() -> None:
        # The HUD refreshes every half second, so UI Automator cannot obtain
        # an idle layout. Read view bounds directly to turn it off first.
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            ancestors = []
            toolbar_visible = False
            hud_hidden = False
            for line in device("shell", "dumpsys", "activity", "top").splitlines():
                bounds = re.match(r"^(\s+)\S+\{\w+ ([VIG]).*? (-?\d+),(-?\d+)-(-?\d+),(-?\d+)(?: |\})", line)
                if not bounds:
                    continue
                indent, visibility = len(bounds[1]), bounds[2]
                left, top, right, bottom = map(int, bounds.groups()[2:])
                while ancestors and ancestors[-1][0] >= indent:
                    ancestors.pop()
                _, parent_x, parent_y = ancestors[-1] if ancestors else (0, 0, 0)
                ancestors.append((indent, parent_x + left, parent_y + top))
                if ":id/session_hud " in line:
                    hud_hidden = visibility == "G"
                if ":id/session_pill_bar " in line:
                    toolbar_visible = visibility == "V"
                if ":id/btn_hud_toggle" in line and toolbar_visible and visibility == "V":
                    if hud_hidden:
                        return
                    device("shell", "input", "tap", str(parent_x + (left + right) // 2), str(parent_y + (top + bottom) // 2))
                    break
            time.sleep(0.5)
        raise RuntimeError("Could not turn off the live metrics HUD: " + str([
            line.strip() for line in device("shell", "dumpsys", "activity", "top").splitlines()
            if any(key in line for key in ("session_hud", "session_pill_bar", "btn_hud_toggle"))]))

    def launch() -> None:
        device("shell", "am", "force-stop", PACKAGE)
        completed = device("shell", "am", "start", "-W", "-n", f"{PACKAGE}/{start[1]}")
        assert "Status: ok" in completed, "Launcher activity failed"

    def diagnostics() -> None:
        tap(wait_node(lambda n: (n.get("resource-id") or "").endswith("/btn_more_menu"), "More options"))
        tap(node(labels["diag_title"]))

    def enter(label: str, value: str) -> None:
        assert re.fullmatch(r"[A-Za-z0-9.]+", value), "Unsafe synthetic input"
        tap(node(label))
        try:
            device("shell", "input", "text", value)
        except subprocess.SubprocessError:
            raise RuntimeError(f"Could not enter fixture value in {label}") from None

    def app_session() -> None:
        if api != 36:
            raise ValueError("The full session fixture currently uses API 36")
        diagnostics()
        enable_log = labels["diag_enable_logging"]
        toggle = wait_node(lambda n: n.get("text") in (enable_log, labels["diag_disable_logging"]), "Diagnostic logging")
        if toggle["text"] == enable_log:
            tap(toggle)
        device("shell", "am", "start", "-W", "-f", "0x04000000", "-n", f"{PACKAGE}/{start[1]}")
        user = "emulator-fixture"
        password = secrets.token_hex(16)
        salt = secrets.token_bytes(32)
        verifier = json.dumps({
            "UserName": user,
            "Salt": base64.b64encode(salt).decode("ascii"),
            "Hash": base64.b64encode(hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 600_000)).decode("ascii"),
        })
        with tempfile.TemporaryDirectory() as root:
            with socket.socket() as reservation:
                reservation.bind(("127.0.0.1", 0))
                port = str(reservation.getsockname()[1])
            backend = "test-video-policy" if video_settings_host and not rebind_test else "test-audio" if require_opus_audio else "test-software"
            if encoder_fallback_host:
                backend = "test-runtime-fallback"
            process = subprocess.Popen(
                ["dotnet", encoder_fallback_host or video_settings_host or quic_host, "--shell", "--file-root", root, "127.0.0.1", port, backend],
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                text=True, encoding="utf-8", errors="replace",
                env={**os.environ, "RELAXDESK_TEST_PASSWORD_VERIFIER": verifier})
            events = queue.Queue()
            host_tail = deque(maxlen=24)

            def read_host() -> None:
                for line in process.stdout:
                    if not line.startswith("RD_EVENT "):
                        host_tail.append(line.rstrip())
                    if line.startswith("RD_EVENT "):
                        events.put(json.loads(line[9:]))

            reader = threading.Thread(target=read_host, daemon=True)
            reader.start()

            def host_event(kind: str) -> dict:
                end = time.monotonic() + 45
                while time.monotonic() < end:
                    try:
                        event = events.get(timeout=max(0.01, end - time.monotonic()))
                    except queue.Empty:
                        break
                    if event["type"] == kind:
                        return event
                raise TimeoutError(f"Missing host event {kind}. Host: " + "\n".join(host_tail))

            def approve(request: dict) -> None:
                process.stdin.write(f"APPROVE {request['sessionId']}\n")
                process.stdin.flush()

            def by_id(name: str) -> dict:
                return wait_node(lambda n: (n.get("resource-id") or "").endswith("/" + name), name)

            def wait_log(predicate, label: str) -> str:
                end = time.monotonic() + 30
                while time.monotonic() < end:
                    pid_filter = ["--pid", device("shell", "pidof", PACKAGE)] if usb_audio_device else []
                    logs = device("logcat", "-d", *pid_filter, "-s", "RelaxDesk:I")
                    if predicate(logs):
                        return logs
                    time.sleep(1)
                raise TimeoutError(f"Missing Android milestone: {label}")

            def default_network() -> str | None:
                state = device("shell", "dumpsys", "connectivity")
                match = re.search(r"Active default network: (\d+)", state)
                return match[1] if match else None

            wifi_disabled = False
            reverse = None
            stalled_link = None
            try:
                if usb_audio_device:
                    endpoint = f"tcp:{port}"
                    device("reverse", "--no-rebind", endpoint, endpoint)
                    reverse = endpoint
                pin = host_event("listening")["serverFingerprint"]
                if stall_test or rebind_test:
                    from android_stall_fixture import StalledLoopback
                    stalled_link = StalledLoopback(int(port))
                    port = str(stalled_link.port)
                tap(by_id("btn_add_pc"))
                tap(node(labels["Directory.UseDirect"]))
                name = "PhaseE" + port
                fields = [("hint_name", name), ("hint_host", "127.0.0.1" if usb_audio_device else "10.0.2.2"), ("hint_port", port), ("hint_user", user)]
                for key, value in fields:
                    view = wait_node(lambda n: n.get("class") == "android.widget.EditText" and
                                     (labels[key] in (n.get("hint"), n.get("text")) or
                                      key == "hint_port" and n.get("text") == "48200"), labels[key])
                    tap(view)
                    if key == "hint_port":
                        device("shell", "input", "keyevent", "KEYCODE_MOVE_END")
                        device("shell", "input", "keyevent", *["KEYCODE_DEL"] * 5)
                    device("shell", "input", "text", value)
                device("shell", "input", "keyevent", "KEYCODE_BACK")
                tap(node(labels["save"]))
                tap(node(name))
                tap(by_id("input_password"))
                device("shell", "input", "text", password)
                wait_node(lambda n: (n.get("resource-id") or "").endswith("/input_password") and
                          len(n.get("text") or "") == len(password), "complete password entry")
                if not usb_audio_device:
                    device("logcat", "-c")
                device("shell", "input", "keyevent", "KEYCODE_BACK")
                tap(by_id("btn_connect"))
                wait_node(lambda n: pin in (n.get("text") or "").replace(":", "").upper(), "Host fingerprint")
                tap(node(labels["cert_trust"]))
                initial = host_event("approval-request")
                if initial.get("reconnectOnly") or not initial.get("deviceFingerprint"):
                    raise RuntimeError("Initial App connection did not prove a device identity")
                approve(initial)
                if rebind_test:
                    wait_log(lambda logs: "first_frame_presented transport=TCP/TLS" in logs, "TCP first frame")
                    time.sleep(6)
                    stalled_link.block_video()
                    logs = wait_log(lambda log: "video_rebind attached" in log and
                                    "video_transport=TCP/TLS" in log, "frame received on replacement video socket")
                    assert logs.count("first_frame_presented transport=") == 1 and "reconnect_wait" not in logs
                    print("PASS replaced stalled TCP video without reconnecting control", flush=True)
                    return
                if video_settings_host:
                    wait_log(lambda log: "first_frame_presented transport=TCP/TLS" in log and
                             re.search(r"MediaCodec configured: [^\n]+ 1280x720 ", log) is not None,
                             "H.264 720p first frame through MediaCodec")

                    if stalled_link:
                        # Permit first-frame setup and any initial recovery probe to settle.
                        time.sleep(7)
                        for seconds in (3, 8):
                            before = device("logcat", "-d", "-s", "RelaxDesk:I").count("weak_network action=Refresh")
                            stalled_link.pause(seconds)
                            print("Resumed fixture after", seconds, "seconds", flush=True)
                            wait_log(lambda logs: logs.count("weak_network action=Refresh") > before, "stalled video refresh")
                            if seconds == 3:
                                log = wait_log(lambda logs: "weak_network action=Resumed" in logs.split("weak_network action=Refresh")[-1],
                                               "same-session output after delivery resumes")
                                if log.count("first_frame_presented transport=") != 1:
                                    raise RuntimeError("Short interruption restarted the session")
                                print("PASS three-second TCP pause recovered in the same session", flush=True)
                                time.sleep(7)
                        wait_log(lambda logs: "weak_network action=Reconnect" in logs, "bounded stall recovery")
                        wait_log(lambda logs: "weak_network snapshot=ready" in logs, "frozen remote frame")
                        replacement = host_event("approval-request")
                        if not replacement.get("reconnectOnly") or replacement.get("deviceFingerprint") != initial["deviceFingerprint"]:
                            raise RuntimeError("Recovery did not retain the original device identity")
                        approve(replacement)
                        wait_log(lambda logs: logs.count("first_frame_presented transport=") >= 2, "new presentation after recovery")
                        print("PASS eight-second TCP pause triggered pinned Android reconnection and presentation", flush=True)
                        log = device("logcat", "-d", "-s", "RelaxDesk:I")
                        retries = log.count("reconnect_wait attempt=")
                        decoders = log.count("MediaCodec configured:")
                        # Bring an opaque Activity to the front and return via Back.
                        # Launching MainActivity again may create a separate launcher task.
                        device("shell", "am", "start", "-W", "-a", "android.settings.SETTINGS")
                        time.sleep(2)
                        device("shell", "input", "keyevent", "KEYCODE_BACK")
                        wait_log(lambda logs: logs.count("MediaCodec configured:") > decoders,
                                 "decoder reattached after background")
                        time.sleep(6)
                        log = device("logcat", "-d", "-s", "RelaxDesk:I")
                        if log.count("reconnect_wait attempt=") != retries or log.count("first_frame_presented transport=") != 2:
                            raise RuntimeError("Foreground resume unexpectedly reconnected")
                        print("PASS Android foreground return reattached MediaCodec without another reconnect", flush=True)
                        return

                    def current_video(fps: int, require_height_limit: bool = False) -> None:
                        target = f"{labels['video_current']} {fps} FPS · 2 Mbps"
                        wait_node(lambda n: (n.get("text") or "").startswith(target) and
                                  "…" not in n.get("text", "") and
                                  (not require_height_limit or "720p" in n.get("text", "")), target)

                    turn_off_live_metrics()
                    tap(by_id("btn_video"))
                    current_video(15, require_height_limit=True)
                    tap(node("30 FPS"))
                    menu = wait_node(lambda n: n.get("scrollable") == "true" and
                                     n.get("class") == "android.widget.ListView", "Frame-rate options")
                    left, top, right, bottom = map(int, re.findall(r"\d+", menu["bounds"]))
                    middle = str((left + right) // 2)
                    device("shell", "input", "swipe", middle, str(top + (bottom - top) // 4),
                           middle, str(top + 3 * (bottom - top) // 4), "400")
                    tap(node("10 FPS"))
                    tap(node(labels["video_apply"]))
                    wait_log(lambda _: any(re.search(r"\bvideo_settings generation=2 fps_limit=10 target_bitrate=2000000\b", row)
                                           for row in list(host_tail)), "Host accepted the second video generation")
                    tap(by_id("btn_video"))
                    current_video(10)
                    tap(node(labels["cancel"]))
                    print("PASS Android MediaCodec presented 720p with a Host-clamped 15 FPS target and confirmed a live change to 10 FPS", flush=True)
                elif encoder_fallback_host:
                    wait_log(lambda log: "first_frame_presented transport=TCP/TLS" in log and
                             "MediaCodec configured:" in log and
                             any("video_settings_fallback generation=2 request_sequence=0 reason=HardwareFailed" in row
                                 for row in list(host_tail)),
                             "H.264 first presentation and unsolicited Host hardware fallback")
                    core_locale = src / "RelaxDesk.Core/Localization/Locales" / f"{language}.viewer.json"
                    fallback_notice = json.loads(core_locale.read_text(encoding="utf-8"))["strings"]["Viewer.HardwareEncoderFailed"]
                    turn_off_live_metrics()
                    tap(by_id("btn_video"))
                    wait_node(lambda n: (n.get("text") or "").startswith(labels["video_current"]) and
                              fallback_notice in n.get("text", ""), "Presented software encoder fallback notice")
                    tap(node(labels["cancel"]))
                    print("PASS Android MediaCodec presented the software H.264 fallback and reported its reason in the same session", flush=True)
                elif require_opus_audio:
                    logs = wait_log(lambda log: "first_frame_presented transport=" in log and
                                    re.search(r"audio_first_write [^\n]*codec=Opus transport=", log) is not None,
                                    "Opus AudioTrack write and first frame")
                    carrier = re.search(r"audio_first_write [^\n]*codec=Opus transport=(\S+)", logs).group(1)
                    print(f"PASS Android App decoded Opus and wrote AudioTrack samples over {carrier}", flush=True)
                    if audio_hold_seconds:
                        device("shell", "log", "-t", "RelaxDeskAcceptance", "run=usb-audio event=steady-start")
                        time.sleep(audio_hold_seconds)
                        device("shell", "log", "-t", "RelaxDeskAcceptance", "run=usb-audio event=steady-end")
                else:
                    wait_log(lambda log: "transport=UDP, control_transport=QUIC" in log and
                             "first_frame_presented transport=UDP" in log, "QUIC session and first frame")
                    print("PASS emulator App negotiated QUIC video and control and presented the first frame", flush=True)
                if require_quic_rtt:
                    pattern = r"first_frame_presented transport=UDP quic_rtt_us=([1-9][0-9]*)"
                    logs = wait_log(lambda log: re.search(pattern, log) is not None, "nonzero native QUIC RTT")
                    print(f"PASS emulator App reported native QUIC RTT {re.search(pattern, logs).group(1)} us", flush=True)
                if switch_network:
                    before = default_network()
                    if before is None or 'Wifi is connected' not in device("shell", "cmd", "wifi", "status"):
                        raise RuntimeError("The emulator must begin with Wi-Fi as its default route")
                    device("shell", "svc", "wifi", "disable")
                    wifi_disabled = True
                    wait_log(lambda log: "reconnect_wait attempt=" in log, "system route loss starts recovery")
                    current = default_network()
                    if not current or current == before:
                        raise RuntimeError("The emulator did not switch to another default network")
                    # Emulator cellular traffic need not reach host loopback. Restore Wi-Fi
                    # after observing the replacement system route and App recovery.
                    device("shell", "svc", "wifi", "enable")
                    wifi_disabled = False
                    replacement = host_event("approval-request")
                    if not replacement.get("reconnectOnly") or replacement.get("deviceFingerprint") != initial["deviceFingerprint"]:
                        raise RuntimeError("The replacement session did not reuse the authenticated device identity")
                    approve(replacement)
                    wait_log(lambda log: log.count("first_frame_presented transport=") == 2, "replacement first frame")
                    print("PASS emulator App changed default network and presented a new frame after reconnect-only authentication", flush=True)
            finally:
                if stalled_link:
                    stalled_link.close()
                device("shell", "am", "force-stop", PACKAGE)
                if wifi_disabled:
                    device("shell", "svc", "wifi", "enable")
                if reverse is not None:
                    device("reverse", "--remove", reverse)
                if process.poll() is None:
                    process.stdin.write("STOP\n")
                    process.stdin.flush()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)

    def app_lan() -> None:
        def permission(allow: bool) -> None:
            suffix = "/permission_allow_button" if allow else "/permission_deny_button"
            tap(wait_node(lambda n: (n.get("resource-id") or "").endswith(suffix),
                          "Android LAN permission dialog"))

        def open_form(pin: str) -> None:
            launch()
            diagnostics()
            tap(node(labels["diag_probe"]))
            enter(labels["hint_host"], "10.0.2.2")
            enter(labels["hint_port"], port)
            enter(labels["probe_hint_pin"], pin)
            enter(labels["hint_user"], user)

        def lines() -> list[str]:
            return path.read_text().splitlines()

        def count(line: str) -> int:
            return lines().count(line)

        def await_line(line: str, n: int) -> None:
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline:
                if count(line) == n:
                    return
                if host.poll() is not None:
                    raise RuntimeError("Synthetic host exited unexpectedly")
                time.sleep(0.25)
            raise TimeoutError(f"Fixture did not emit milestone {line}")

        def connect() -> None:
            enter(labels["hint_password"], password)
            tap(node(labels["probe_connect_btn"]))

        def no_socket_after_callback() -> None:
            time.sleep(2)
            assert count("ACCEPT control") == 0, "Permission callback dialed without explicit approval"
            node(labels["hint_password"])

        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "fixture.log"
            with path.open("w") as stream:
                host = subprocess.Popen(["dotnet", fixture[0], "--serve-probe", fixture[1]], stdout=stream)
            try:
                deadline = time.monotonic() + 10
                while not lines() or not lines()[0].startswith("READY "):
                    if time.monotonic() > deadline or host.poll() is not None:
                        raise RuntimeError("Synthetic host did not start")
                    time.sleep(0.15)
                _, port, pin, user, password = lines()[0].split()
                wrong_pin = ("1" if pin[0] == "0" else "0") + pin[1:]
                open_form(wrong_pin)
                if api >= 37:
                    connect()
                    permission(False)
                    node(labels["probe_perm_denied"])
                    no_socket_after_callback()
                    print("PASS permission denied, no TCP or retained password", flush=True)

                    connect()
                    permission(True)
                    node(labels["probe_perm_granted"])
                    no_socket_after_callback()
                    print("PASS permission allowed, no automatic TCP or retained password", flush=True)

                connect()
                node(labels["probe_auth_failed"])
                await_line("ACCEPT control", 1)
                assert count("RECV login-request") == 0, "Wrong pin sent a login request"
                print("PASS wrong pin dials TLS but sends no login", flush=True)

                failure_prefix = labels["probe_failed"].split("{0}", 1)[0]
                submitted = "submitted 1 frames to Surface"
                decode_failures = []
                for attempt in range(1, 3):
                    open_form(pin)
                    connect()
                    outcome = wait_node(lambda n: submitted in (n.get("text") or "") or
                                        (n.get("text") or "").startswith(failure_prefix), "first-frame result")["text"]
                    await_line("VALID device-proof-and-password", attempt)
                    await_line("VALID attachments", attempt)
                    await_line("SENT first-avc-frame", attempt)
                    await_line("VALID control-closed", attempt)
                    if submitted in outcome:
                        print(f"PASS emulator submits one AVC frame after launch {attempt}", flush=True)
                    elif outcome == labels["probe_failed"].format("NotSupportedException"):
                        print("SKIP decoder acceptance: emulator has no qualifying AVC decoder", flush=True)
                    else:
                        decode_failures.append(outcome)
                    print(f"PASS pinned Android TLS, device proof and all bindings after launch {attempt}", flush=True)
                await_line("VALID same-device-fingerprint", 1)
                assert count("INFO different-device-fingerprint") == 0
                print("PASS same authenticated Android device identity across force-stop", flush=True)
                if decode_failures:
                    raise RuntimeError("Unexpected Android first-frame outcome: " + ", ".join(decode_failures))
            finally:
                host.terminate()
                try:
                    host.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    host.kill()
                    host.wait(timeout=5)

    if not usb_audio_device:
        device("shell", "input", "keyevent", "82")
    launch()
    more = wait_node(lambda n: (n.get("resource-id") or "").endswith("/btn_more_menu"), "More options")
    language = "zh-CN" if more.get("content-desc") in ("更多选项", "设置") else "en"
    src = Path(__file__).resolve().parent.parent / "src"
    labels = {}
    for part in sorted((src / "RelaxDesk.Android/Assets/Locales").glob(f"{language}.*.json")):
        labels.update(json.loads(part.read_text(encoding="utf-8")))
    if require_ice_runtime:
        diagnostics()
        check = node(labels["diag_ice_runtime"])
        device("logcat", "-c")
        tap(check)
        deadline = time.monotonic() + 12
        while time.monotonic() < deadline:
            logs = device("logcat", "-d", "-s", "RelaxDesk:I", timeout=5)
            result = re.search(r"\bice_runtime_check result=(\w+)", logs)
            if result:
                if result[1] != "diag_ice_runtime_ok":
                    raise RuntimeError(f"Android native ICE and QUIC self-test failed: {result[1]}")
                print("PASS Android loaded the native QUIC library and gathered an ICE loopback candidate", flush=True)
                break
            time.sleep(0.5)
        else:
            raise TimeoutError("No Android native ICE and QUIC self-test result")
        launch()
    if quic_host or video_settings_host or encoder_fallback_host:
        app_session()
    elif fixture:
        app_lan()
    else:
        diagnostics()
        node(labels["diag_keystore"])
        print("PASS diagnostics menu exposes the Keystore self-test", flush=True)
    device("shell", "am", "force-stop", PACKAGE)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk")
    parser.add_argument("--serial", default=os.environ.get("ANDROID_SERIAL", "emulator-5554"))
    parser.add_argument("--adb", required=True)
    parser.add_argument("--aapt", required=True)
    parser.add_argument("--api", type=int, choices=(35, 36, 37), default=37)
    parser.add_argument("--fixture", nargs=2, metavar=("TEST_DLL", "SYNTHETIC_RDM2"))
    session_host = parser.add_mutually_exclusive_group()
    session_host.add_argument("--quic-host", metavar="HOST_DLL")
    session_host.add_argument("--video-settings-host", metavar="HOST_DLL", help="Check Host policy and a live video change on API 36")
    session_host.add_argument("--encoder-fallback-host", metavar="HOST_DLL", help="Check live hardware encoder fallback on API 36")
    faults = parser.add_mutually_exclusive_group()
    faults.add_argument("--rebind-test", action="store_true", help="Block only the original TCP video stream")
    faults.add_argument("--stall-test", action="store_true", help="Pause encrypted loopback TCP delivery during the API 36 video settings fixture")
    parser.add_argument("--switch-network", action="store_true", help="Switch the disposable emulator off Wi-Fi after the first QUIC frame")
    parser.add_argument("--require-quic-rtt", action="store_true", help="Require a nonzero RTT from the packaged native QUIC library")
    parser.add_argument("--require-ice-runtime", action="store_true", help="Require the installed APK to pass the native ICE and QUIC self-test")
    parser.add_argument("--require-opus-audio", action="store_true", help="Require decoded Opus samples written to AudioTrack")
    parser.add_argument("--usb-audio-device", action="store_true", help="Run the loopback audio fixture over USB ADB reverse on an ARM64 device")
    parser.add_argument("--audio-hold-seconds", type=int, default=0)
    args = parser.parse_args()
    if args.usb_audio_device and (not args.require_opus_audio or not args.quic_host or args.switch_network or args.require_quic_rtt):
        parser.error("--usb-audio-device requires the Opus Host fixture and does not support network switching")
    if (args.stall_test or args.rebind_test) and not args.video_settings_host:
        parser.error("Network fault testing requires --video-settings-host")
    if args.audio_hold_seconds < 0:
        parser.error("--audio-hold-seconds must be nonnegative")
    if (args.switch_network or args.require_quic_rtt or args.require_opus_audio) and not args.quic_host:
        parser.error("--switch-network, --require-quic-rtt and --require-opus-audio require --quic-host")
    smoke(args.adb, args.serial, args.aapt, args.apk, args.fixture, args.api, args.quic_host, args.switch_network,
          args.require_quic_rtt, args.require_ice_runtime, args.require_opus_audio, args.usb_audio_device, args.audio_hold_seconds,
          args.video_settings_host, args.encoder_fallback_host, args.stall_test, args.rebind_test)
