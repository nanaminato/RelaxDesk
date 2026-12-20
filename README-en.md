# RelaxDesk

[简体中文](README.md) · English · [Documentation](docs/README.md)

RelaxDesk lets you control a Windows 10 or 11 computer, including Home editions, from Windows or Android. Both people see the same physical desktop. Standard sharing runs in the signed-in user’s session without enabling Windows Remote Desktop.

**Experimental release.** Use matching Host and Viewer versions. The default Windows x64 packages require the .NET 11 Desktop Runtime.

## Connect over a local network

1. Install [RelaxDesk Host](packaging/roles/HOST.md) on the computer you want to control. For a portable package, extract the entire ZIP and run `Start-RelaxDesk-Host.cmd`.
2. Open the login settings from the connection page. Save a RelaxDesk username (6–64 characters) and password (8–128 characters). Keep automatic listening and port `48200`, then start sharing.
3. Open [RelaxDesk Viewer](packaging/roles/VIEWER.md) on the other computer or run `Start-RelaxDesk-Viewer.cmd` from the extracted package. Add the Host using its reachable IP address or domain name, port and login details. On [Android](docs/guides/ANDROID-VIEWER.md), you can also scan the Host’s connection QR code.
4. Compare the entire SHA-256 fingerprint with the one shown in the Host login settings using a separate trusted channel. **Cancel if any character differs.** Approve the device on the Host or enter an authenticator code if configured.
5. Close the Viewer session to disconnect. Stop sharing on the Host to close the listener.

## During a session

- Press `Ctrl+Alt+Home` for the session menu or `Ctrl+Alt+Break` to toggle full screen in Windows.
- Copy and paste files between Windows computers in File Explorer. Use **Send to** to offer selected files to a connected Android device. Review the selection on the device before accepting it.
- For access outside your LAN, see the [network setup guide](docs/guides/REMOTE-ACCESS.zh-CN.md). For connection failures, see [diagnostics](docs/guides/DIAGNOSTICS.md).

For a self-hosted device directory and relay on Linux AMD64 or ARM64, run `docker pull ghcr.io/nanaminato/relaxdesk-relay:latest`. Follow the [Docker deployment guide](docs/guides/RELAY-DOCKER.md) to configure HTTPS, persistent storage and Viewer access with the [Compose template](packaging/relay/compose.yaml).

## Build on Windows x64

Install PowerShell 7.2+, the [.NET 11.0.100 SDK](global.json), Visual Studio C++ desktop tools with CMake and Ninja, and Windows SDK 10.0.26100.0 or later. Run this command at the repository root.

```powershell
./build.ps1
```

Open `build/desktop/` and run `Start-RelaxDesk-Host.cmd` or `Start-RelaxDesk-Viewer.cmd`. Keep the sibling folders together. Use `-Check` to check prerequisites, `-Full` to include ICE, Opus and FFmpeg, or `-Test` for the solution and integration tests (requires Node.js and npm). See the [build guide](docs/guides/BUILD.md) for packages, installers and Android builds.

See the [architecture](docs/ARCHITECTURE.md), [acceptance checklist](docs/acceptance/PHYSICAL-ACCEPTANCE.md), [benchmark methods](docs/BENCHMARKS.md) and [license](LICENSE).
