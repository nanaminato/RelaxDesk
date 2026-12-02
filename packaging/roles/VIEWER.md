RelaxDesk Viewer (Windows x64, experimental)

1. Extract the whole ZIP into a new local folder and double-click "Start-RelaxDesk-Viewer.cmd". The default package requires the .NET 11 Desktop Runtime (x64). Self-contained release packages include the runtime. Keep the complete directory.
2. Enter the IP address, port, and the user name and password configured on the Host. Before the first connection, compare the Host TLS fingerprint and wait for the Host to approve this device.
3. An approved device can connect directly with the correct password. Unexpected network interruptions are retried a limited number of times; by default the password is kept only for this connection and its reconnects. With "Remember my credentials" checked, the successful user name and password are stored by Windows Credential Manager for the current Windows user only; clearing the check deletes the entry for that address.
4. Click "Show options" and choose text, image, HTML, file clipboard and audio under "Local resources". After the connection is approved, copy files or folders in File Explorer on either side and paste on the other side when ready.
   On a limited network, reduce the file-transfer rate limit under "Advanced". The limit applies to both uploads and downloads.

In windowed mode the remote desktop appears below the title bar. Press Ctrl+Alt+Home for the session menu, Ctrl+Alt+Break to toggle full screen, or close the window to disconnect. Full-screen mode uses a thin blue connection bar that stays pinned by default; after unpinning it hides after about one second and reappears when you touch the top of the screen at the bar's current position for about 0.2 seconds. Drag the computer name in the middle to move the bar left or right. The icons on the right are the session menu, minimize (in full screen), full screen/restore, and disconnect; the pin on the left fixes the bar in full screen. Files, shortcuts, audio, displays and statistics are in the session menu. Closing the window also disconnects. To use a local input method, send the completed text from the toolbar.

The controlled computer uses the separate RelaxDesk-Host-win-x64.zip. Connect only over a trusted LAN and verify the certificate fingerprint shown on the Host during the first connection.

This package contains only the Viewer; it does not install a system service or include Host components. The integrity manifest is SHA256SUMS.json, the version is in package.json, and third-party notices are under ThirdParty.

The software is not code-signed. Real Home dual-PC input, audio, graphics and long-running experience still require validation on the target machines; local automation is not treated as physical acceptance testing.
On failure, expand the secure error details in the window. Application logs are in %LOCALAPPDATA%\RelaxDesk\logs; review them for privacy before sharing and never send passwords, private keys or private screen/input/clipboard content.

Full screen covers the Viewer computer's entire display. It does not hide the taskbar in the remote desktop shown by the Host.

The session toolbar's "Video settings" offers 15/30/60/120/144 FPS limits and H.264 target bitrates up to 100 Mbit/s. Higher settings require both sides to be updated; actual frame rate depends on the display, encoder and network.

The file rate limit under "Advanced" adds 50/100/250 MiB/s and "Unlimited". Unlimited removes the application-level waits for uploads and downloads but is still bounded by the network, disk and per-chunk acknowledgement throughput. The file clipboard reuses the same transfer channel. Video bitrate is an encoder target; this unlimited setting applies only to file transfers.

Frame rate and video bitrate can also be set and saved under "Advanced" before connecting. With "Automatically detect connection quality" checked, the program adjusts frame rate and bitrate to the connection, using the selected values as upper bounds; choosing a value manually from the top menu leaves automatic mode and saves the choice.
