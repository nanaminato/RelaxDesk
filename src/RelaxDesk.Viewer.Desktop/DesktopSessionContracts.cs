using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Transport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal static class DesktopSessionContracts
{
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint key, nint flags);

    internal static async Task Run(string hostPath, NativeVideoSurface surface, bool udp)
    {
        if (!udp)
        {
            await RunCase(hostPath, surface, false, Scenario.RejectFingerprint);
            await RunCase(hostPath, surface, false, Scenario.Deny);
            await RunCase(hostPath, surface, false, Scenario.Cancel);
        }
        await RunCase(hostPath, surface, udp, Scenario.Approve);
    }

    private enum Scenario { RejectFingerprint, Deny, Cancel, Approve }

    private static async Task RunCase(string hostPath, NativeVideoSurface surface, bool udp, Scenario scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        const string user = "desktop-contract";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Loopback-");
        var start = new ProcessStartInfo(Path.GetFullPath(hostPath))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(start.FileName);
            start.FileName = "dotnet";
        }
        foreach (string arg in new[] { "--shell", "--file-root", root.FullName, "127.0.0.1", port.ToString(), "test-displays" })
            start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var host = Process.Start(start) ?? throw new IOException("Synthetic host failed to start");
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256);
        using var client = new SessionClient { Network = udp ? NetworkMode.Udp : NetworkMode.Tcp,
            OfferMicrophone = true,
            ConnectQuic = udp ? WindowsQuicDatagrams.Connect : null,
            OpenDeviceKey = () => new ECDsaCng(key) };
        var displayed = Channel.CreateUnbounded<DisplaySessionInfo>();
        using var attempt = new DesktopAttempt(client, surface, action => Dispatcher.UIThread.Post(action),
            state => displayed.Writer.TryWrite(state!));
        using var cancel = token.Register(attempt.Stop);
        Task? running = null;
        try
        {
            string expected = (await Event("listening")).GetProperty("serverFingerprint").GetString()!;
            int confirmations = 0;
            using var login = CancellationTokenSource.CreateLinkedTokenSource(token);
            var connect = client.ConnectWithPassword("127.0.0.1", port, "", user, password,
                (pin, _) => Task.FromResult(++confirmations == 1 && pin == expected && scenario != Scenario.RejectFingerprint), login.Token);
            if (scenario == Scenario.RejectFingerprint)
            {
                try { await connect; }
                catch (System.Security.Authentication.AuthenticationException error)
                    when (confirmations == 1 && error.Message == "Server certificate was not confirmed")
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Unconfirmed fingerprint accepted");
            }
            var request = Event("approval-request");
            if (await Task.WhenAny(request, connect) == connect)
            {
                await connect;
                throw new IOException("Skipped approval");
            }
            var approval = await request;
            if (confirmations != 1 || string.IsNullOrEmpty(approval.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Device proof or fingerprint confirmation missing");
            if (scenario == Scenario.Cancel)
            {
                login.Cancel();
                try { await connect; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Canceled login completed");
            }
            await host.StandardInput.WriteLineAsync((scenario == Scenario.Deny ? "DENY " : "APPROVE ") + approval.GetProperty("sessionId").GetString());
            await host.StandardInput.FlushAsync(token);
            if (scenario == Scenario.Deny)
            {
                try { await connect; }
                catch (HostConsentRejectedException)
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Host denial ignored");
            }
            await connect;
            Console.WriteLine($"transport={client.Video.TransportName}");
            if (udp && client.Video.TransportName != "UDP") throw new IOException("UDP was not negotiated");
            int accepted = 0, routed = 0;
            surface.RichInput = input => { routed++; if (attempt.TryInput(input)) accepted++; };
            surface.RenderInvalidated = attempt.Redraw;
            running = attempt.Run();
            var first = await WaitDisplay();
            // test-displays never allows capture. Exercise only the status command.
            if (attempt.CanCapture || !attempt.CanQueryMicrophone) throw new IOException("Unexpected microphone grant");
            var status = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool registered = false;
            attempt.ToggleMicrophone(() =>
            {
                if (attempt.Microphone.Lifetime is null) status.TrySetResult();
            }, () => registered = true, () => { });
            await status.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (registered || attempt.Microphone.Capture is not null || attempt.Microphone.Status != "Microphone.Unsupported")
                throw new IOException("Unexpected status-only microphone result");
            Console.WriteLine("PASS unavailable microphone query without capture");
            var target = first.Allowed.First(id => id != first.Selected);
            surface.FocusInput();
            SendMessageW(surface.Handle, 0x100, 65, 0x1e0001);
            SendMessageW(surface.Handle, 0x101, 65, unchecked((int)0xc01e0001));
            Console.WriteLine($"ready generation={first.Generation} focus={surface.OwnsKeyboard} routed={routed} queued={accepted}");
            if (accepted != 2) throw new IOException("Expected one key down and one key up");
            await VerifyInput(first.Generation);
            attempt.Select(target);
            if (attempt.TryInput(new("key", VirtualKey: 65))) throw new IOException("Input accepted during display switch");
            var next = await WaitDisplay();
            if (next.Selected != target || next.Generation != first.Generation + 1)
                throw new IOException("Display switch was not presented");
            SendMessageW(surface.Handle, 0x100, 65, 0x1e0001);
            SendMessageW(surface.Handle, 0x101, 65, unchecked((int)0xc01e0001));
            await VerifyInput(next.Generation);
            if (!attempt.SendShortcut(RemoteShortcut.SwitchWindow)) throw new IOException("Shortcut rejected");
            await VerifyInput(next.Generation, 4);
            var channel = attempt.Files ?? throw new IOException("No authorized file channel");
            var selection = Directory.CreateTempSubdirectory("RelaxDesk-Upload-");
            try
            {
                byte[] sample = RandomNumberGenerator.GetBytes(8192);
                await File.WriteAllBytesAsync(Path.Combine(selection.FullName, "demo.bin"), sample, token);
                await channel.Send([selection.FullName]);
                string copy = Directory.EnumerateFiles(root.FullName, "demo.bin", SearchOption.AllDirectories).Single();
                if (!(await File.ReadAllBytesAsync(copy, token)).SequenceEqual(sample))
                    throw new IOException("Authenticated attachment changed file contents");
            }
            finally { selection.Delete(true); }
            await attempt.Disconnect();
            try { await running; } catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            Console.WriteLine("PASS password, full fingerprint, approval, synthetic input applied, display switch, shortcut, scoped upload and disconnect");
        }
        finally
        {
            surface.RichInput = null;
            surface.RenderInvalidated = null;
            attempt.Stop();
            if (running is not null) await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!host.HasExited) { host.Kill(true); await host.WaitForExitAsync(); }
            root.Delete(true);
        }

        void VerifyBlocked()
        {
            token.ThrowIfCancellationRequested();
            if (attempt.TryInput(new("key", VirtualKey: 65)) || displayed.Reader.TryPeek(out _) || attempt.Submitted != 0)
                throw new IOException("Rejected attempt accepted input or presented a frame");
            Console.WriteLine($"PASS {scenario} blocked connection, presentation and input");
        }

        async Task VerifyInput(long generation, int expectedCount = 2)
        {
            int count = 0;
            while (await host.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("test_display_input ", StringComparison.Ordinal)) continue;
                if (!line.StartsWith($"test_display_input generation={generation} ", StringComparison.Ordinal))
                    throw new IOException("Host applied stale input");
                if (++count == expectedCount) return;
            }
            throw new IOException("Missing input acknowledgement");
        }

        async Task<DisplaySessionInfo> WaitDisplay()
        {
            var next = displayed.Reader.ReadAsync(token).AsTask();
            if (await Task.WhenAny(next, running!) == running) await running!;
            return await next;
        }

        async Task<JsonElement> Event(string name)
        {
            while (await host.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                if (json.RootElement.GetProperty("type").GetString() == name) return json.RootElement.Clone();
            }
            throw new IOException("Missing " + name);
        }
    }
}
