using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyPointerSync(Application app, string hostPath)
    {
        int checks = 0;
        void Check(bool ok, string detail)
        {
            if (!ok) throw new IOException($"Pointer sync check {checks + 1} failed: {detail}");
            checks++;
        }

        var window = new ViewerWindow { ShowActivated = false };
        window._preferences = window._preferences with { FramesPerSecond = 30, Bitrate = 8_000_000, AutomaticVideoQuality = false };
        window.ApplyVideoPreferenceValues();
        window.Loaded += async (_, _) =>
        {
            try
            {
                string fullHostPath = Path.GetFullPath(hostPath);
                // Run end-to-end TLS loopback pointer sync verification on CPU mode, GPU mode, and legacy fallback mode.
                foreach (var (gpuMode, requestSync) in new[] { (false, true), (true, true), (false, false) })
                {
                    using var reservation = new TcpListener(IPAddress.Loopback, 0);
                    reservation.Start();
                    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
                    reservation.Stop();

                    var start = new ProcessStartInfo(fullHostPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fullHostPath : "dotnet")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    if (!fullHostPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        start.ArgumentList.Add(fullHostPath);
                    foreach (string arg in new[] { "127.0.0.1", port.ToString(), "test-pointer-sync" })
                        start.ArgumentList.Add(arg);

                    using var host = Process.Start(start) ?? throw new IOException("Host start failed");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var ct = deadline.Token;
                    string ReadLine() => host.StandardOutput.ReadLineAsync(ct).AsTask().GetAwaiter().GetResult() ?? throw new IOException("Host exited early");
                    string pin = ReadLine().Split(": ")[1];
                    string token = ReadLine().Split(": ")[1];
                    _ = ReadLine();
                    var approveTask = Task.Run(async () =>
                    {
                        string? line;
                        while ((line = await host.StandardOutput.ReadLineAsync(ct)) is not null)
                        {
                            if (line.Contains("Type APPROVE", StringComparison.Ordinal))
                            {
                                await host.StandardInput.WriteLineAsync("APPROVE");
                                await host.StandardInput.FlushAsync();
                            }
                        }
                    }, ct);

                    var receivedUpdates = new List<RemotePointerUpdate>();
                    int mediaFrames = 0;
                    int embeddedFramePointerBytes = 0;
                    window.host.Text = "127.0.0.1";
                    window.port.Text = port.ToString();
                    window.fingerprint.Text = pin;
                    window.token.Password = token;
                    window.pinnedConnection.IsChecked = true;
                    window.gpuRendering.IsChecked = gpuMode;
                    window._requestPointerSyncForVerification = requestSync;
                    window.CursorScaleOverrideForVerification = (1.0, 1.0);
                    window._pointerUpdateForVerification = update =>
                    {
                        lock (receivedUpdates) receivedUpdates.Add(update);
                    };
                    window._pointerFrameForVerification = frame =>
                    {
                        var decoded = CaptureMetadataCodec.Decode(frame.Metadata);
                        Interlocked.Add(ref embeddedFramePointerBytes, decoded.PointerShape.Length);
                        Interlocked.Increment(ref mediaFrames);
                    };

                    Task running = window.ConnectVideo();
                    try
                    {
                        if (requestSync)
                        {
                            // Wait for all 10 deduplicated cursor transitions while video remains completely static after frame 1.
                            while (true)
                            {
                                lock (receivedUpdates)
                                {
                                    if (receivedUpdates.Count >= 10 && Volatile.Read(ref mediaFrames) >= 1)
                                        break;
                                }
                                if (running.IsCompleted)
                                    throw new IOException("Viewer session ended before pointer sync sequence completed: " + window.status.Text);
                                await Task.Delay(20, ct);
                            }
                            await Task.Delay(120, ct); // Let UI Dispatcher apply final update and confirm no extra duplicate packets arrive.

                            RemotePointerUpdate[] snapshot;
                            lock (receivedUpdates) snapshot = receivedUpdates.ToArray();

                            // 11 synthetic steps with step 2 being a coordinate-only move -> must emit exactly 10 updates!
                            Check(snapshot.Length == 10, $"expected 10 deduplicated cursor updates, got {snapshot.Length}");
                            Check(Volatile.Read(ref mediaFrames) == 1, $"cursor updates must not require video frame refreshes (frames={mediaFrames})");
                            Check(Volatile.Read(ref embeddedFramePointerBytes) == 0, "video metadata must omit redundant cursor bitmaps when PointerSync is active");

                            // Verify Arrow (0,0), Hand (5,0), Monochrome I-Beam (type=1), Masked (type=4), Resize, Move, Forbidden, Hidden, All-zero-alpha, and Oversized->Default fallback.
                            Check(snapshot[0] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 0, HotspotY: 0 }, "Arrow cursor");
                            Check(snapshot[1] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 5, HotspotY: 0 }, "Hand cursor");
                            Check(snapshot[2] is { Mode: RemoteCursorMode.Shape, PointerType: 1, Width: 16, Height: 32, HotspotX: 8, HotspotY: 8 }, "Monochrome I-Beam cursor");
                            Check(snapshot[3] is { Mode: RemoteCursorMode.Shape, PointerType: 4, HotspotX: 8, HotspotY: 8 }, "Masked-color cursor");
                            Check(snapshot[4] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 8, HotspotY: 7 }, "Resize cursor");
                            Check(snapshot[5] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 8, HotspotY: 8 }, "Move cursor");
                            Check(snapshot[6] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 7, HotspotY: 7 }, "Forbidden cursor");
                            Check(snapshot[7] is { Mode: RemoteCursorMode.Hidden }, "Explicitly hidden cursor");
                            Check(snapshot[8] is { Mode: RemoteCursorMode.Shape, PointerType: 2, HotspotX: 3, HotspotY: 4 }, "Transparent custom cursor");
                            Check(snapshot[9] is { Mode: RemoteCursorMode.Default }, "Oversized cursor fallback to Default arrow");
                            Check(window.CurrentSyncedCursorModeForTest == RemoteCursorMode.Default && window.ActiveRemoteCursorForTest is null, "UI applied Default fallback");

                            // Exercise live DPI change on an active shape cursor (100% -> 200% DPI).
                            byte[] rawHand = PointerProtocol.ExpandShape(snapshot[1], displayVersion: true);
                            window.ApplySyncedPointerOnUi(snapshot[1], rawHand);
                            Check(window.ActiveRemoteCursorForTest is { Width: 16, Height: 16, HotspotX: 5, HotspotY: 0 }, "1x cursor dimensions");
                            window.CursorScaleOverrideForVerification = (2.0, 2.0);
                            window.RefreshRemoteCursorDpi();
                            Check(window.ActiveRemoteCursorForTest is { Width: 32, Height: 32, HotspotX: 10, HotspotY: 0 }, "2x DPI-scaled cursor dimensions and hotspot");

                            // Exercise corrupted shape fallback on UI (must fall back to Default arrow without throwing).
                            window.ApplySyncedPointerOnUi(snapshot[1] with { HotspotX = 99 }, rawHand);
                            Check(window.CurrentSyncedCursorModeForTest == RemoteCursorMode.Default && window.ActiveRemoteCursorForTest is null, "Malformed UI cursor fallback to Default");
                        }
                        else
                        {
                            // Legacy protocol compatibility (PointerSync disabled): video frames carry legacy metadata, zero pointer-state-v1 control packets.
                            while (Volatile.Read(ref mediaFrames) == 0)
                            {
                                if (running.IsCompleted) throw new IOException("Legacy session ended early");
                                await Task.Delay(20, ct);
                            }
                            await Task.Delay(100, ct);
                            lock (receivedUpdates) Check(receivedUpdates.Count == 0, "Legacy mode must not receive pointer-state-v1 packets");
                            Check(Volatile.Read(ref embeddedFramePointerBytes) > 0, "Legacy mode preserves frame metadata pointer payload");
                        }
                    }
                    finally
                    {
                        window.StopConnection();
                        await running;
                        window._pointerUpdateForVerification = null;
                        window._pointerFrameForVerification = null;
                        window.CursorScaleOverrideForVerification = null;
                        window._requestPointerSyncForVerification = true;
                        if (!host.HasExited) host.Kill(true);
                        await host.WaitForExitAsync(ct);
                        try { await approveTask; } catch (OperationCanceledException) { }
                    }
                    Check(window.ActiveRemoteCursorForTest is null && window.image.Cursor != Cursors.None, "Disconnect restores default cursor and disposes HCURSOR");
                }

                Check(GraphicsDiagnostics.Resources().Empty, "Native graphics resources released");
                Console.WriteLine($"PASS {checks} end-to-end dynamic pointer sync contracts: independent TLS cursor channel, move deduplication, static-video updates, arrow/hand/I-beam/masked/resize/move/no/custom/hidden/fallback, CPU+GPU parity, live DPI scaling, legacy compatibility and clean disconnect");
                window.Close();
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
                window.StopConnection();
                window.Close();
                app.Shutdown(1);
            }
        };
        app.Run(window);
    }
}
