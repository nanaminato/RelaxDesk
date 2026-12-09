using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.HostShell.Verification;

internal static partial class VirtualDisplayVerification
{
    private static async Task VerifyHostSession(string hostPath, string display, string identity,
        Func<Task> switchPrivacy, CancellationToken token, string? viewerPath)
    {
        const string account = "display-lab";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string verifier = JsonSerializer.Serialize(PasswordVerifier.Create(account, secret));
        using var login = Registry.CurrentUser.CreateSubKey(@"Software\RelaxDesk\HostLogin");
        if (login.GetValue("Verifier") is not null)
            throw new IOException("Use an isolated console account without an existing Host login for this test.");
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var host = new HostProcess();
        var events = Channel.CreateUnbounded<HostEvent>();
        host.Changed += change => events.Writer.TryWrite(change);
        using var client = new SessionClient { Network = NetworkMode.Tcp,
            OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256) };
        async Task<HostEvent> Next(string kind)
        {
            while (true)
            {
                var change = await events.Reader.ReadAsync(token);
                if (change.Kind == kind) return change;
                if (change.Kind is "ended" or "stopped" or "desktop-unavailable" or "denied" or "session-ended")
                    throw new IOException($"Host event {change.Kind}: {change.DesktopReason ?? change.ExitCode?.ToString()}.");
            }
        }
        login.SetValue("Verifier", verifier, RegistryValueKind.String);
        try
        {
            await host.Start(Path.GetFullPath(hostPath), "127.0.0.1", port, display: display, displayIdentity: identity);
            string pin = (await Next("listening")).ServerFingerprint ?? throw new IOException("Host pin missing.");
            if (viewerPath is not null)
            {
                var start = new ProcessStartInfo(Path.GetFullPath(viewerPath))
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add("--render-smoke");
                using var viewer = Process.Start(start) ?? throw new IOException("Could not launch the WPF Viewer.");
                var output = viewer.StandardOutput.ReadToEndAsync(token);
                var errors = viewer.StandardError.ReadToEndAsync(token);
                try
                {
                    string settings = JsonSerializer.Serialize(new
                    {
                        Host = "127.0.0.1", Port = port, Fingerprint = pin, Token = secret, SavedUserName = account,
                        Frames = 1, HardwareDecode = false, RequiredDisplayGeneration = 2
                    });
                    await viewer.StandardInput.WriteLineAsync(settings.AsMemory(), token);
                    viewer.StandardInput.Close();
                    var requested = await Next("approval-request");
                    if (requested.SessionId is null || !requested.PasswordLogin || DisplayTopologyLease.IsOnlyActiveDisplay(identity))
                        throw new IOException("WPF Viewer did not request password approval before the switch.");
                    await host.Decide(true, requested.SessionId);
                    var frameSent = await Next("virtual-display-frame-sent");
                    if (frameSent.SessionId != requested.SessionId || DisplayTopologyLease.IsOnlyActiveDisplay(identity))
                        throw new IOException("Host sent its first frame for an unexpected session or topology.");
                    await switchPrivacy();
                    await viewer.WaitForExitAsync(token);
                    string log = await output;
                    if (viewer.ExitCode != 0 || !log.Contains("PASS WPF ", StringComparison.Ordinal) ||
                        !log.Contains("WPF presented display generation ", StringComparison.Ordinal))
                        throw new IOException($"WPF Viewer did not present the updated topology: {await errors}");
                    Console.WriteLine(log);
                }
                finally { if (!viewer.HasExited) viewer.Kill(); }
                return;
            }
            var connecting = client.ConnectWithPassword("127.0.0.1", port, pin, account, secret,
                (observed, _) => Task.FromResult(observed == pin), token);
            var pendingApproval = Next("approval-request");
            if (await Task.WhenAny(connecting, pendingApproval) == connecting)
            {
                await connecting;
                throw new IOException("Host accepted the new session without local approval.");
            }
            var approval = await pendingApproval;
            if (approval.SessionId is null || !approval.PasswordLogin || DisplayTopologyLease.IsOnlyActiveDisplay(identity))
                throw new IOException("Password approval did not occur before the switch.");
            await host.Decide(true, approval.SessionId);
            await connecting;
            var initial = client.DisplayState ?? throw new IOException("Missing initial display scope.");
            CheckScope(initial);
            var firstRead = client.Video.Read(token);
            var sent = await Next("virtual-display-frame-sent");
            var first = await firstRead;
            if (sent.SessionId != approval.SessionId || first.DisplayGeneration != initial.Generation ||
                first.Data.Length == 0 || DisplayTopologyLease.IsOnlyActiveDisplay(identity))
                throw new IOException("The first video frame did not match the approved session and display.");
            Console.WriteLine("PASS production Host approval and first video frame on the selected virtual display");
            await switchPrivacy();
            DisplaySessionInfo changed;
            while (true)
            {
                var packet = await SessionControl.Read(client.Control, token);
                if (packet.Kind == "display-topology-v2" && packet.DisplayState is { Unavailable: false } state)
                {
                    changed = state;
                    break;
                }
            }
            CheckScope(changed);
            if (changed.Generation <= initial.Generation || changed.Displays.Length != 1)
                throw new IOException("Viewer did not receive a new generation containing only the virtual display.");
            await Wire.Write(client.Control, new("display-configured-v2", 1, DisplayGeneration: changed.Generation), token);
            while (true)
            {
                var frame = await client.Video.Read(token);
                if (frame.DisplayGeneration == changed.Generation && frame.KeyFrame && frame.Data.Length > 0) break;
            }
            await Wire.Write(client.Control, new("display-ready-v2", 2, DisplayGeneration: changed.Generation), token);
            Console.WriteLine("PASS authenticated client received a key frame after switching to the virtual-only topology");
        }
        catch
        {
            foreach (string line in host.Snapshot().TakeLast(18)) Console.Error.WriteLine(line);
            throw;
        }
        finally
        {
            client.Dispose();
            try { await host.Stop(); }
            finally
            {
                if (Equals(login.GetValue("Verifier"), verifier)) login.DeleteValue("Verifier");
                await host.CloseLog();
            }
        }
        void CheckScope(DisplaySessionInfo state)
        {
            if (state.Selected != display || state.Allowed is not [var allowed] || allowed != display ||
                state.Displays.Single(item => item.Id == display).Identity != identity)
                throw new IOException("Viewer approval expanded outside the leased virtual display.");
        }
    }
}
