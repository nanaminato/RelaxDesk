using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeCursorInfo
    {
        public uint Size, Flags;
        public nint Cursor;
        public int X, Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref ProbeCursorInfo info);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern nint LoadProbeCursor(nint instance, nint id);

    private sealed record ProbeCursorSample(string ExpectedMode, string? BitmapSha256, string Displayed);

    // Explicit real-host probe. Requires an existing saved credential and pin;
    // stores bounded cursor-only metadata, never video, clipboard or credentials.
    internal static void VerifyRemotePointer(Application app, string address, int number, string userName, string output, bool gpu)
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(address), number).ToString();
        var saved = new ViewerCredentialStore().Read(endpoint) ?? throw new IOException("Saved credential required");
        if (saved.UserName != userName || string.IsNullOrEmpty(PasswordLoginSettings.ReadServerPin(endpoint)))
            throw new IOException("Matching saved user and verified pin required");
        if (Directory.Exists(output)) throw new IOException("Use a fresh pointer probe output directory");
        Directory.CreateDirectory(output);
        var window = new ViewerWindow();
        window.host.Text = address; window.port.Text = number.ToString();
        window.loginName.Text = userName; window.token.Password = saved.Password;
        window.gpuRendering.IsChecked = gpu; window.startFullScreen.IsChecked = false;
        window.networkMode.SelectedIndex = 1;
        int frames = 0;
        var shapes = new Dictionary<string, object>();
        var observations = new List<object>();
        ProbeCursorSample? previousSample = null;
        byte[]? previousShape = null;
        string? bitmapHash = null;
        nint arrow = LoadProbeCursor(0, 32512);
        var sampler = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        sampler.Tick += (_, _) =>
        {
            if (!window._remotePointerVisible)
            {
                previousSample = null;
                return;
            }

            var info = new ProbeCursorInfo { Size = (uint)Marshal.SizeOf<ProbeCursorInfo>() };
            if (!GetCursorInfo(ref info)) return;
            nint expected = window._activeRemoteCursor?.Handle ?? 0;
            byte[] rawShape = window._currentPointerRawShape;
            if (!ReferenceEquals(previousShape, rawShape))
            {
                previousShape = rawShape;
                bitmapHash = rawShape.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(rawShape));
            }
            string displayed = (info.Flags & 1) == 0 ? "hidden" :
                expected != 0 && info.Cursor == expected ? "remote_shape" :
                arrow != 0 && info.Cursor == arrow ? "system_arrow" : "other_cursor";
            var sample = new ProbeCursorSample(window._currentPointerUpdate.Mode.ToString(), bitmapHash, displayed);
            if (sample == previousSample || observations.Count >= 256) return;
            previousSample = sample;
            observations.Add(new { utc = DateTimeOffset.UtcNow, sample.ExpectedMode, sample.BitmapSha256, sample.Displayed });
        };
        void RecordShape(CaptureMetadata pointer)
        {
            PointerCompositor.Validate(pointer);
            if (pointer.PointerShape.Length == 0) return;
            lock (shapes)
            {
                if (shapes.Count >= 32) return;
                string key = Convert.ToHexString(SHA256.HashData(pointer.PointerShape));
                if (shapes.ContainsKey(key)) return;
                int index = shapes.Count;
                // Strip desktop timing/geometry and normalize the cursor origin.
                var cursorOnly = pointer with { Timestamp = 0, DirtyRectangles = [], MoveRectangles = [], PointerX = 0, PointerY = 0 };
                File.WriteAllBytes(Path.Combine(output, $"pointer-{index}.bin"), CaptureMetadataCodec.Encode(cursorOnly));
                shapes.Add(key, new { index, pointer.PointerType, pointer.PointerWidth, pointer.PointerHeight, pointer.PointerPitch, bytes = pointer.PointerShape.Length, sha256 = key });
            }
        }
        window._pointerUpdateForVerification = update =>
        {
            if (update.Mode != RemoteCursorMode.Shape) return;
            byte[] raw = PointerProtocol.ExpandShape(update, displayVersion: true);
            RecordShape(new CaptureMetadata(0, 0, [], [], 0, 0, true, update.PointerType, (uint)update.Width, (uint)update.Height, (uint)update.Pitch, update.HotspotX, update.HotspotY, raw));
        };
        window._pointerFrameForVerification = frame =>
        {
            var pointer = CaptureMetadataCodec.Decode(frame.Metadata);
            Interlocked.Increment(ref frames);
            RecordShape(pointer);
        };
        window.Loaded += async (_, _) =>
        {
            Task? running = null;
            try
            {
                running = window.ConnectVideo();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                while (Volatile.Read(ref frames) == 0)
                {
                    if (running.IsCompleted) throw new IOException("Connection ended before pointer probe received video");
                    await Task.Delay(20, deadline.Token);
                }
                sampler.Start();
                await Task.Delay(TimeSpan.FromSeconds(60));
                sampler.Stop();
                if (running.IsCompleted) throw new IOException("Connection ended during pointer observation");
                window.StopConnection(); await running;
                File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { frames, renderer = gpu ? "gpu" : "cpu", shapes = shapes.Values, observations, videoSaved = false, physicalVisualAcceptance = "MANUAL" }, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"PASS real-host pointer probe: frames={frames}, shapes={shapes.Count}; visual results require observation");
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally
            {
                sampler.Stop();
                window.StopConnection();
                if (running is not null) await running;
                window._pointerFrameForVerification = null;
                window._pointerUpdateForVerification = null;
                window.Close(); app.Shutdown(Environment.ExitCode);
            }
        };
        app.Run(window);
    }
}
