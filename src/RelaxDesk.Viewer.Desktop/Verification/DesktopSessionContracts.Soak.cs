using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal static partial class DesktopSessionContracts
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint kind);

    internal static async Task RunCycles(string hostPath)
    {
        using var process = Process.GetCurrentProcess();
        for (int cycle = 1; cycle <= 100; cycle++)
        {
            var video = new VideoHost();
            var window = new Window { Title = $"RelaxDesk · {cycle}/100", Width = 960, Height = 600, Content = video };
            bool joined = false;
            window.Closing += (_, e) => e.Cancel = !joined;
            window.Show();
            try
            {
                await Task.Delay(100);
                await RunCase(hostPath, window, video.Surface, false, Scenario.Approve);
            }
            finally
            {
                joined = true;
                window.Content = null;
                window.Close();
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var resources = Windows.Media.GraphicsDiagnostics.Resources();
            process.Refresh();
            var record = new
            {
                cycle, pid = process.Id, utc = DateTimeOffset.UtcNow, process.PrivateMemorySize64,
                process.WorkingSet64, process.HandleCount, threads = process.Threads.Count,
                gen2 = GC.CollectionCount(2), gdi = GetGuiResources(process.Handle, 0),
                user = GetGuiResources(process.Handle, 1), resources.Windows, resources.Renderers,
                resources.Decoders, resources.Frames, resources.Callbacks, resources.Empty
            };
            Console.WriteLine("cycle_result " + JsonSerializer.Serialize(record));
            if (!resources.Empty || video.Surface.Handle != 0)
                throw new IOException($"Unreleased video resources after cycle {cycle}");
        }
        // Diagnostics only, after the measured interval. Never use this sample
        // to replace a cycle count or to hide a pre-collection resource failure.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(500);
        process.Refresh();
        Console.WriteLine($"post_collection handles={process.HandleCount} private_bytes={process.PrivateMemorySize64}");
        Console.WriteLine("PASS 100 fresh connections, display switch, minimize/restore, disconnect and close cycles");
    }

    internal static async Task Soak(string hostPath, Window window, VideoHost video, int seconds)
    {
        if (seconds is < 15 or > 14400) throw new ArgumentOutOfRangeException(nameof(seconds));
        await RunCase(hostPath, window, video.Surface, false, Scenario.Approve, seconds);
        window.Content = null;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (video.Surface.Handle != 0 || !Windows.Media.GraphicsDiagnostics.Resources().Empty)
            throw new IOException("Soak retained native resources");
        Console.WriteLine($"PASS continuous desktop soak seconds={seconds} resources_empty=true");
    }

    private static async Task ObserveSoak(DesktopAttempt attempt, Task session, Process host, int seconds,
        CancellationToken token)
    {
        using var process = Process.GetCurrentProcess();
        var elapsed = Stopwatch.StartNew();
        int submitted = -1;
        while (true)
        {
            process.Refresh();
            host.Refresh();
            var resources = Windows.Media.GraphicsDiagnostics.Resources();
            var row = new
            {
                pid = process.Id, hostPid = host.Id, elapsed = elapsed.Elapsed.TotalSeconds,
                utc = DateTimeOffset.UtcNow, process.PrivateMemorySize64, process.WorkingSet64,
                process.HandleCount, threads = process.Threads.Count, cpuMs = process.TotalProcessorTime.TotalMilliseconds,
                hostPrivate = host.PrivateMemorySize64, hostCpuMs = host.TotalProcessorTime.TotalMilliseconds,
                gen2 = GC.CollectionCount(2), gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1),
                resources.Windows, resources.Renderers, resources.Decoders, resources.Frames, resources.Callbacks,
                attempt.Received, attempt.Submitted, attempt.BitmapFrames, attempt.ReadbackBytes, attempt.Busy
            };
            Console.WriteLine("soak_result " + JsonSerializer.Serialize(row));
            if (row.BitmapFrames != 0 || row.ReadbackBytes != 0 || row.Submitted <= submitted ||
                row.Windows == 0 || row.Renderers == 0 || row.Decoders == 0)
                throw new IOException("Missing hardware progress during soak");
            submitted = row.Submitted;
            if (row.elapsed >= seconds) break;
            // Avoid a near-zero last interval when the deadline is close.
            var delay = TimeSpan.FromSeconds(seconds - row.elapsed <= 12 ? seconds - row.elapsed : 10);
            if (await Task.WhenAny(session, Task.Delay(delay + TimeSpan.FromMilliseconds(2), token)) == session)
            {
                await session;
                throw new IOException("Desktop ended before soak deadline");
            }
            token.ThrowIfCancellationRequested();
        }
    }

    private sealed class MemoryClipboard : IContentClipboard
    {
        private ClipboardContentSnapshot _snapshot = new(1, null);
        public bool TryRead(ClipboardFormats formats, out ClipboardContentSnapshot snapshot)
        {
            snapshot = _snapshot;
            return true;
        }
        public bool TryWrite(ClipboardContent content, long expectedVersion, out long writtenVersion)
        {
            writtenVersion = _snapshot.Version;
            if (writtenVersion != expectedVersion) return false;
            _snapshot = new(++writtenVersion, content);
            return true;
        }
        public void Dispose() { }
    }
}
