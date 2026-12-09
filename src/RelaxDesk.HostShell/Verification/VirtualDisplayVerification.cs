using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.HostShell.Verification;

internal static partial class VirtualDisplayVerification
{
    internal static async Task<int> Run(string? hostPath = null, string? viewerPath = null)
    {
        try
        {
            if (hostPath is not null)
            {
                await RunLease(disconnect: false, privacy: true, hostPath: hostPath, viewerPath: viewerPath);
                return 0;
            }
            await RunLease(disconnect: false, privacy: false);
            await RunLease(disconnect: true, privacy: false);
            await RunLease(disconnect: false, privacy: true);
            await RunLease(disconnect: true, privacy: true);
            await VerifyOwnerTermination();
            await RunLease(disconnect: false, privacy: true, terminateGuard: true);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    internal static async Task<int> RunOwner()
    {
        try { await RunLease(disconnect: false, privacy: true, awaitTermination: true); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task VerifyOwnerTermination()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var topology = new DisplayTopologyLease();
        var options = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("No app host."))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        options.ArgumentList.Add("--virtual-display-lab-owner");
        using var owner = Process.Start(options) ?? throw new IOException("Could not launch the test lease owner.");
        try
        {
            bool ready = false;
            while (await owner.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line == "READY FOR TERMINATION") { ready = true; break; }
                Console.WriteLine(line);
            }
            if (!ready || owner.HasExited || topology.MatchesOriginal())
                throw new IOException("The test lease owner did not enter privacy mode.");
            owner.Kill();
            await owner.WaitForExitAsync(token);
            while (!topology.MatchesOriginal()) await Task.Delay(150, token);
            Console.WriteLine("PASS restored original topology after terminating the lease owner");
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
        }
    }

    private static async Task RunLease(bool disconnect, bool privacy, bool awaitTermination = false, string? hostPath = null,
        string? viewerPath = null, bool terminateGuard = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var topology = new DisplayTopologyLease();
        string name = VirtualDisplayGuard.PipePrefix + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var options = new ProcessStartInfo(Environment.ProcessPath ?? throw new IOException("No app host."))
        { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "--virtual-display-guard", privacy ? "private" : "extended", name, Environment.ProcessId.ToString() })
            options.ArgumentList.Add(arg);
        using var guard = Process.Start(options) ?? throw new IOException("Could not launch the display guard.");
        try
        {
            await pipe.WaitForConnectionAsync(token);
            if (!VirtualDisplayGuard.IsExpectedClient(pipe, (uint)guard.Id)) throw new IOException("Unexpected pipe client.");
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var ready = await reader.ReadLineAsync(token);
            if (ready?.Split(' ') is not ["READY", var display, var identity])
                throw new IOException(ready ?? "Display guard disconnected without a result.");
            var output = WindowsDisplays.Enumerate(false);
            if (output.Length < 2 || output.Count(item => item.Id == display && item.Identity == identity) != 1)
                throw new IOException("The virtual display did not appear alongside the original output.");
            Console.WriteLine($"PASS created {display}; active displays = {output.Length}");
            if (privacy)
            {
                VerifyNativeCapture(display, token, "before privacy");
                async Task SwitchPrivacy() => await writer.WriteLineAsync("PRIVATE".AsMemory(), token);
                if (hostPath is null) await SwitchPrivacy();
                else await VerifyHostSession(hostPath, display, identity, SwitchPrivacy, token, viewerPath);
                while (!DisplayTopologyLease.IsOnlyActiveDisplay(identity))
                {
                    if (guard.HasExited) throw new IOException(await reader.ReadToEndAsync(token));
                    await Task.Delay(150, token);
                }
                Console.WriteLine("PASS only the lease's virtual output remains active");
                var selection = await WindowsDisplaySelection.WaitForConsoleOutput(
                    display, TimeSpan.FromSeconds(5), token, identity);
                VerifyNativeCapture(selection.Device, token, "after privacy");
                using var capture = new GdiCaptureBackend(selection);
                var frame = capture.Capture();
                if (frame is null || frame.Width != selection.Bounds.Width || frame.Height != selection.Bounds.Height ||
                    capture.ReadPixels(frame).Length != checked(frame.Width * frame.Height * 4))
                    throw new IOException("Capture from the virtual-only display did not match its approved bounds.");
                Console.WriteLine($"PASS captured {frame.Width}x{frame.Height} from the virtual-only display");
            }
            if (awaitTermination)
            {
                Console.WriteLine("READY FOR TERMINATION");
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (terminateGuard)
            {
                guard.Kill();
                await guard.WaitForExitAsync(token);
                if (!await VirtualDisplayGuard.RestoreAfterGuardLoss(topology))
                    throw new IOException("The Host owner could not restore its snapshot after terminating the guard.");
                Console.WriteLine("PASS Host owner restored original topology after terminating the guard");
                return;
            }
            if (disconnect) pipe.Dispose();
            else await writer.WriteLineAsync("STOP".AsMemory(), token);
            await guard.WaitForExitAsync(token);
            if (guard.ExitCode != 0)
                throw new IOException(disconnect ? $"Guard exited with {guard.ExitCode}" : await reader.ReadToEndAsync(token));
            for (int retry = 0; retry < 20 && !topology.MatchesOriginal(); retry++)
                await Task.Delay(150, token);
            if (!topology.MatchesOriginal())
                throw new IOException("The original topology was not restored.");
            Console.WriteLine($"PASS restored original topology and removed the virtual output after {(disconnect ? "pipe EOF" : "STOP")}");
        }
        finally
        {
            pipe.Dispose();
            if (!guard.HasExited) await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static void VerifyNativeCapture(string display, CancellationToken token, string stage)
    {
        using var capture = new DxgiCaptureBackend(display);
        for (int attempt = 0; attempt < 15; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (capture.Capture(150) is not { } frame) continue;
            if (capture.ReadPixels(frame).Length != checked(frame.Width * frame.Height * 4))
                throw new IOException("Native capture returned an incomplete pixel buffer.");
            Console.WriteLine($"PASS native capture {stage}: {frame.Width}x{frame.Height}");
            return;
        }
        throw new IOException($"Native capture did not produce a frame {stage}.");
    }
}
