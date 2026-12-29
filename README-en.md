# RelaxDesk

[简体中文](README.md) · English · [Documentation (zh-CN)](docs/README.md)

RelaxDesk lets you control a Windows 10 or 11 computer, including Home editions, from Windows or Android. Both people see the same physical desktop, and the Host can stop sharing at any time. Standard sharing runs in the signed-in user’s session without enabling Windows Remote Desktop.

> **Experimental release.** Use matching Host and Viewer versions. The default Windows x64 packages require the .NET 11 Desktop Runtime. Review the [acceptance checklist (zh-CN)](docs/acceptance/PHYSICAL-ACCEPTANCE.md) before deployment.

## Connect over a local network

1. Install [RelaxDesk Host](packaging/roles/HOST.md) on the computer you want to control. For a portable package, extract the entire ZIP and run `Start-RelaxDesk-Host.cmd`.
2. Open the login settings from the connection page. Save a RelaxDesk username (6–64 characters) and password (8–128 characters). Keep automatic listening and port `48200`, then start sharing.
3. Open [RelaxDesk Viewer](packaging/roles/VIEWER.md) on the other computer or run `Start-RelaxDesk-Viewer.cmd` from the extracted package. Add the Host using its reachable IP address or domain name, port and login details (do not enter `auto`, `0.0.0.0`, or `::`). On [Android (zh-CN)](docs/guides/ANDROID-VIEWER.md), you can also scan the Host’s connection QR code.
4. Compare the entire SHA-256 fingerprint with the one shown in the Host login settings using a separate trusted channel. **Cancel if any character differs.** Approve the device on the Host or enter an [authenticator code (zh-CN)](docs/design/TOTP-DEVICE-ADMISSION.md) if configured.
5. Close the Viewer session to disconnect. Stop sharing on the Host to close the listener, or revoke device trust at any time ([admission guide (zh-CN)](docs/guides/SESSION-ADMISSION.md)).

## Unattended access

In Host **Settings → Unattended access**, select trusted Windows or Android devices and configure expiration, lock-screen unlock, and startup sign-in permissions. When post-sign-in handoff is enabled, signing in to the authorized Windows account resumes control in the same Viewer window. Pre-sign-in relay requires an updated Rendezvous server and explicit opt-in. See [service and unattended setup (zh-CN)](docs/guides/SERVICE-SETUP-UI.md#无人值守).

## Common tasks

| Task | Where to start |
| --- | --- |
| Toggle full screen or open session menu | Press `Ctrl+Alt+Break` for full screen, `Ctrl+Alt+Home` for the [session menu (zh-CN)](docs/guides/VIEWER-UI.md) on Windows |
| Sharp text for code and spreadsheets | Try 1:1 scaling first, or choose [H.264 4:4:4 or RGB lossless (zh-CN)](docs/guides/RGB-LOSSLESS-SETTINGS.md). Standard mode prefers H.265 when hardware-supported and falls back to H.264 |
| Transfer files between Windows PCs | Copy files or folders in File Explorer on one side and paste on the other. Text, images, and HTML also sync over the clipboard |
| Send files to Android | Use Windows **Send to** in File Explorer and review the list on the phone before accepting, or [download copied files / browse an authorized folder (zh-CN)](docs/guides/ANDROID-VIEWER.md#send-to) |
| Hear remote audio | Check [system audio (zh-CN)](docs/guides/SYSTEM-AUDIO.md), mute state, and volume in the session menu |
| Self-host a device directory & relay | Run `docker pull ghcr.io/nanaminato/relaxdesk-relay:latest` (Linux AMD64 / ARM64). Configure HTTPS, persistent storage, and Viewer access with the [Docker guide (zh-CN)](docs/guides/RELAY-DOCKER.md) and [Compose template](packaging/relay/compose.yaml) |
| Connect outside your LAN | See [virtual LAN, port forwarding, and device IDs (zh-CN)](docs/guides/REMOTE-ACCESS.md) |
| Troubleshoot connection, black screen, or input | Start with [diagnostics (zh-CN)](docs/guides/DIAGNOSTICS.md); for elevated windows and UAC boundaries, see [system service setup (zh-CN)](docs/guides/SERVICE-SETUP-UI.md) |

Control connections are encrypted with TLS and can negotiate QUIC video. Standard sharing runs in the user session without modifying Windows RDP components, licensing checks, or UAC policy.

## Build on Windows x64

Install PowerShell 7.2+, the [.NET 11.0.100 SDK](global.json), Visual Studio C++ desktop tools with CMake and Ninja, and Windows SDK 10.0.26100.0 or later. Run this command at the repository root.

```powershell
./build.ps1
```

Open `build/desktop/` and run `Start-RelaxDesk-Host.cmd` or `Start-RelaxDesk-Viewer.cmd`. Keep the sibling folders together. Use `-Check` to check prerequisites, `-Full` to include ICE, Opus and FFmpeg, or `-Test` for the solution and integration tests (requires Node.js and npm). See the [build guide (zh-CN)](docs/guides/BUILD.md) for packages, installers and Android builds.

See the [architecture (zh-CN)](docs/ARCHITECTURE.md), [roadmap (zh-CN)](docs/ROADMAP.md), [benchmark methods (zh-CN)](docs/BENCHMARKS.md) and [license](LICENSE).
