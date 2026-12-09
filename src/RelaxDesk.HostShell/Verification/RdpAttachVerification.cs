using RelaxDesk.HostShell.Connection;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.HostShell.Services;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Verification;

/// <summary>
/// Contract for the disconnect ->loopback attach ->broker-lease rebuild
/// sequence. The RDP client, broker authorization and WTS snapshot are test
/// doubles; the production coordination, Host authentication/TLS/media and the
/// real broker process are exercised. No real session or input is touched.
/// </summary>
internal static class RdpAttachVerification
{
    private sealed class FakeDesktop
    {
        public WindowsSessionSnapshot Value;
        public FakeDesktop(WindowsSessionSnapshot value) { Value = value; }
    }

    private sealed class Flag
    {
        public volatile bool Value;
        public Flag(bool value) { Value = value; }
    }

    public static void Run(Application app, string host, string service)
    {
        var window = new HostWindow(Path.GetFullPath(host)) { ShowActivated = false };
        var desktop = new WindowsSessionSnapshot(10, 0, true, "Default", "Default");
        var fake = new FakeDesktop(desktop);
        var policy = new Flag(true);
        var helperHealthy = new Flag(true);
        int attached = 0, released = 0;
        var logs = new List<string>();

        var previousRead = SessionRdpAttach.ReadSession;
        var previousPolicy = SessionRdpAttach.PolicyEnabled;
        var previousAuthorize = SessionRdpAttach.Authorize;
        var previousPort = SessionRdpAttach.ReadRdpPort;
        var previousPeer = SessionRdpAttach.ReadRdpPeer;
        var previousResolve = SessionRdpAttach.ResolveClient;
        var previousStart = SessionRdpAttach.StartClient;
        var previousLog = SessionRdpAttach.Log;
        SessionRdpAttach.ResetForTests();
        SessionRdpAttach.ReadSession = () => Volatile.Read(ref fake.Value);
        SessionRdpAttach.PolicyEnabled = () => policy.Value;
        SessionRdpAttach.Authorize = (_, _) => Task.FromResult(true);
        SessionRdpAttach.ReadRdpPort = static () => 3389;
        SessionRdpAttach.ReadRdpPeer = static (_, _) => null;
        SessionRdpAttach.ResolveClient = static () => @"C:\RelaxDesk\RelaxDesk.Host.exe";
        SessionRdpAttach.StartClient = (_, _, _, _) =>
        {
            Interlocked.Increment(ref attached);
            Volatile.Write(ref fake.Value, desktop);
            return Task.FromResult<SessionRdpAttach.Attachment?>(new SessionRdpAttach.Attachment(
                () => helperHealthy.Value,
                () =>
                {
                    Interlocked.Increment(ref released);
                    Volatile.Write(ref fake.Value, desktop with { ConnectionState = 4 });
                }));
        };
        SessionRdpAttach.Log = message =>
        {
            lock (logs) logs.Add(message);
            window.Host.RecordLifecycle(message);
        };

        window.Loaded += async (_, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            int checks = 0;
            void Check(bool condition)
            {
                if (!condition) throw new IOException($"RDP attach contract check {checks + 1} failed");
                checks++;
            }
            async Task Until(Func<bool> predicate, int seconds = 15)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                while (!predicate()) await Task.Delay(25, timeout.Token);
            }
            bool HasLog(string value) { lock (logs) return logs.Any(line => line.Contains(value, StringComparison.Ordinal)); }
            int Port()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }
            string name = "RelaxDesk.Test." + Guid.NewGuid().ToString("N");
            using var identity = WindowsIdentity.GetCurrent();
            string servicePath = Path.GetFullPath(service);
            var startInfo = new ProcessStartInfo(servicePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? servicePath : "dotnet")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (!servicePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) startInfo.ArgumentList.Add(servicePath);
            foreach (string argument in new[] { "--pipe-contract-server", name, "--owner-sid", identity.User!.Value }) startInfo.ArgumentList.Add(argument);
            using var broker = Process.Start(startInfo) ?? throw new IOException("Broker launch failed");
            Task<string>? output = null;
            try
            {
                Check(await broker.StandardOutput.ReadLineAsync(deadline.Token) == "BROKER_READY");
                output = broker.StandardOutput.ReadToEndAsync(deadline.Token);
                int port = Port();
                window.ServiceRequired = true;
                window.ReadServiceDesktop = () => Volatile.Read(ref fake.Value);
                await window.StartSharing("127.0.0.1", port, "test-hardware");
                Check(!window.Host.Running);
                await window.ConnectService(ct => SessionAgentClient.ConnectTest(name, broker.Id, ct));
                Check(window.ServiceReady && !window.Host.Running);
                await window.StartSharing("127.0.0.1", port, "test-hardware");
                await Until(() => window.Host.ListeningEndpoint?.Port == port);
                int generation = window.Host.Generation;

                // Scenario A: a Viewer is already connected when Windows reports
                // the session disconnected. The Shell must attach, the Host must
                // name the Windows disconnect, and the same Host must rebuild its
                // broker lease so a Viewer can reconnect.
                using (var first = new SessionClient())
                {
                    var connecting = first.ConnectByApproval("127.0.0.1", port, deadline.Token);
                    await Until(() => window.RequestVisible);
                    Check(!connecting.IsCompleted);
                    await window.Decide(true);
                    await connecting;
                    Check((await first.Video.Read(deadline.Token)).Data.Length > 0);

                    Volatile.Write(ref fake.Value, desktop with { ConnectionState = 4 });
                    // The real broker revokes the coordination lease on the WTS
                    // disconnect event. Reproduce that out-of-band signal so the
                    // shell exercises the same ordering as production.
                    await broker.StandardInput.WriteLineAsync("INVALIDATE " + Process.GetCurrentProcess().SessionId);
                    await broker.StandardInput.FlushAsync();
                    Packet ended;
                    do { ended = await SessionControl.Read(first.Control, deadline.Token); }
                    while (!ConnectionRecovery.IsExplicitEnd(ended));
                    Check(ended.EndReason == SessionEndReason.WindowsSessionDisconnected);

                    await Until(() => HasLog("session_attach_ready"), 15);
                    await Until(() => window.ServiceReady, 20);
                    if (attached != 1 || released != 0)
                        throw new IOException($"RDP attach expected one held client, attached={attached} released={released}");
                    Check(attached == 1 && released == 0);
                    Check(HasLog("service_lease_recovered") ||
                        Enumerable.Any<string>(window.Host.LifecycleSnapshot(), line => line.Contains("service_lease_recovered", StringComparison.Ordinal)));
                    string[] lifecycle = window.Host.LifecycleSnapshot();
                    int endedIndex = Array.FindIndex(lifecycle, line => line.Contains("service_lease_ended", StringComparison.Ordinal));
                    int attachIndex = Array.FindIndex(lifecycle, line => line.Contains("session_attach_ready", StringComparison.Ordinal));
                    int recoveredIndex = Array.FindIndex(lifecycle, line => line.Contains("service_lease_recovered", StringComparison.Ordinal));
                    Check(endedIndex >= 0 && attachIndex > endedIndex && recoveredIndex > attachIndex);
                    Check(window.Host.Generation == generation && window.Host.ListeningEndpoint?.Port == port);
                }

                using (var second = new SessionClient())
                {
                    var connecting = second.ConnectByApproval("127.0.0.1", port, deadline.Token);
                    await Until(() => window.RequestVisible);
                    await window.Decide(true);
                    await connecting;
                    Check((await second.Video.Read(deadline.Token)).Data.Length > 0);
                    await window.Host.DisconnectForExternalRdpTakeover();
                    Packet ended;
                    do { ended = await SessionControl.Read(second.Control, deadline.Token); }
                    while (!ConnectionRecovery.IsExplicitEnd(ended));
                    Check(ended.EndReason == SessionEndReason.ExternalRdpTookOver);
                }

                // Explicit Stop Sharing must release the helper and suppress any
                // further attach until the user starts sharing again.
                await window.StopSharing();
                Check(released == 1 && HasLog("session_attach_stopped"));
                Volatile.Write(ref fake.Value, desktop with { ConnectionState = 4 });
                await Task.Delay(2500, deadline.Token);
                Check(attached == 1);

                // Re-enable sharing, let the coordination lease return, then
                // revoke the machine policy while attached. The policy is
                // re-checked periodically and must release the helper; a
                // disconnected session must not be re-attached afterwards.
                Volatile.Write(ref fake.Value, desktop);
                await window.ConnectService(ct => SessionAgentClient.ConnectTest(name, broker.Id, ct));
                await Until(() => window.ServiceReady, 20);
                await window.StartSharing("127.0.0.1", port, "test-hardware");
                await Until(() => window.Host.ListeningEndpoint?.Port == port);
                Volatile.Write(ref fake.Value, desktop with { ConnectionState = 4 });
                await Until(() => attached == 2 && HasLog("session_attach_ready"), 15);
                await Until(() => window.ServiceReady, 20);
                Check(released == 1);
                helperHealthy.Value = false;
                await Until(() => released == 2 && HasLog("session_attach_helper_failed"));
                Check(!HasLog("session_attach_yielded"));
                helperHealthy.Value = true;
                await Until(() => attached == 3 && window.ServiceReady, 25);
                policy.Value = false;
                await Until(() => released == 3, 20);
                Check(HasLog("session_attach_revoked"));
                Volatile.Write(ref fake.Value, desktop with { ConnectionState = 4 });
                await Task.Delay(2500, deadline.Token);
                Check(attached == 3);

                Console.WriteLine($"PASS {checks} RDP attach coordination checks: disconnect and external takeover terminal reasons, cleanup before attach, attach before lease rebuild, stable listener, Viewer reconnect, explicit stop, and policy revocation (synthetic RDP client and WTS, console test broker)");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                foreach (string line in window.Host.Snapshot()) Console.Error.WriteLine(line);
                lock (logs) foreach (string line in logs) Console.Error.WriteLine("attach: " + line);
                Environment.ExitCode = 1;
            }
            finally
            {
                await window.DisconnectService();
                await window.StopSharing();
                if (!broker.HasExited) broker.Kill(true);
                await broker.WaitForExitAsync();
                if (output is not null) try { await output; } catch (Exception) { }
                window.Close();
            }
        };
        try { app.Run(window); }
        finally
        {
            SessionRdpAttach.ReadSession = previousRead;
            SessionRdpAttach.PolicyEnabled = previousPolicy;
            SessionRdpAttach.Authorize = previousAuthorize;
            SessionRdpAttach.ReadRdpPort = previousPort;
            SessionRdpAttach.ReadRdpPeer = previousPeer;
            SessionRdpAttach.ResolveClient = previousResolve;
            SessionRdpAttach.StartClient = previousStart;
            SessionRdpAttach.Log = previousLog;
            SessionRdpAttach.ResetForTests();
        }
    }
}
