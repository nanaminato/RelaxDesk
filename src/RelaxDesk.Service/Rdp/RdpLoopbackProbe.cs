using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using RelaxDesk.Core.Session;
using RelaxDesk.Core.Transport;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Rdp;

namespace RelaxDesk.Service.Rdp;

/// <summary>
/// Phase-1 technical validation for independent multi-user sessions on Windows
/// Server. Re-attaches one explicitly selected, disconnected Windows session via
/// a loopback RDP connection managed by RelaxDesk, while another account keeps
/// the physical console. It proves or refutes each acceptance claim with
/// machine-readable evidence; it never changes another session's desktop.
/// </summary>
static class RdpLoopbackProbe
{
    private sealed record Options(uint Session, string? OwnerSid, string? HostExe, string Placement, int TimeoutSeconds,
        bool DryRun, bool SkipCapabilities, bool KeepAlive, string? CredentialFile, uint? ExpectedConsole);

    public static async Task<int> Run(string[] arguments)
    {
        if (TranscriptPath(arguments) is { } transcript)
        {
            try
            {
                var original = Console.Out;
                var file = new StreamWriter(new FileStream(transcript, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                var writer = new TeeWriter(original, file);
                Console.SetOut(writer);
                Console.SetError(writer);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Options options;
        try { options = Parse(arguments); }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine("probe_usage " + error.Message);
            return 2;
        }
        Console.WriteLine($"probe_environment os={Environment.OSVersion.VersionString} build={Environment.OSVersion.Version.Build} " +
            $"system={WindowsSessionTable.IsLocalSystem} session={options.Session} placement={options.Placement} dry_run={options.DryRun}");
        WindowsSessionInventory before;
        try { before = WindowsSessionTable.ReadSnapshot(); }
        catch (Exception error) { return Fail($"session-enumeration-failed type={error.GetType().Name} hresult=0x{error.HResult:X8}"); }
        Console.WriteLine("probe_sessions_before " + Flatten(before));
        Console.WriteLine(WindowsSessionTable.Describe(before));

        if (before.Find(options.Session) is not { } target)
            return Fail($"session-missing session={options.Session}");
        string? ownerSid = options.OwnerSid ?? target.UserSid;
        if (string.IsNullOrEmpty(ownerSid))
            return Fail("session-owner-unknown pass --owner-sid <SID> or run as LocalSystem");
        var policy = new RdpSessionAttachmentPolicy(true, ownerSid, options.Session);
        var decision = SessionAttachmentPlanner.Decide(policy, ownerSid, options.Session, before);
        Console.WriteLine($"probe_plan action={decision.Action} provider={decision.Provider} reason={decision.Reason}");
        if (!decision.Granted) return Fail("plan-refused reason=" + decision.Reason);
        bool direct = options.ExpectedConsole.HasValue;
        if (!direct && decision.Action == SessionAttachmentAction.Available)
        {
            Console.WriteLine("probe_result already-available reason=session-active (no attachment needed)");
            return 0;
        }
        int rdpPort = before.RdpListenerPort ?? 0;
        if (rdpPort is < 1 or > 65535) return Fail("rdp-listener-unavailable registry_port=none");
        TcpConnectionInformation[] RdpConnections() => IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpConnections().Where(connection => connection.State == TcpState.Established &&
                connection.LocalEndPoint.Port == rdpPort).ToArray();
        IPEndPoint? originalPeer = null;
        if (direct)
        {
            var connections = RdpConnections();
            if (decision.Action != SessionAttachmentAction.Available ||
                before.ConsoleSessionId != options.ExpectedConsole ||
                before.Find(before.ConsoleSessionId) is not { State: WtsConnectState.Active, UserSid: not null } console ||
                console.UserSid == ownerSid || target.UserSid != ownerSid ||
                string.IsNullOrWhiteSpace(target.ClientName) ||
                string.Equals(target.ClientName, Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
                connections.Length != 1 || IsLoopback(connections[0].RemoteEndPoint.Address))
                return Fail("direct-reconnect-baseline-requires-one-external-client-and-expected-console");
            originalPeer = connections[0].RemoteEndPoint;
            Console.WriteLine("probe_direct_baseline external_peer=" + originalPeer);
        }

        if (options.DryRun)
        {
            await RelaySelfTest();
            Console.WriteLine($"probe_rdp_endpoint loopback=127.0.0.1 port={rdpPort} connect={await TcpProbe(rdpPort)}");
            Console.WriteLine("probe_result dry-run-complete");
            return 0;
        }

        if (!WindowsSessionTable.IsLocalSystem) return Fail("probe-requires-local-system (WTSQueryUserToken/desktop launch)");
        string host = ResolveHost(options.HostExe) ?? throw new FileNotFoundException("RelaxDesk.Host.exe not found next to the probe; pass --host-exe");
        Console.WriteLine($"probe_host exe={host}");
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RelaxDesk", "rdp");
        if (direct) directory = Path.Combine(directory, "direct-" + Guid.NewGuid().ToString("N"));
        PrepareDirectory(directory, ownerSid);
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
        string clientLog = Path.Combine(directory, $"client-{stamp}.log"), capabilityPath = Path.Combine(directory, $"capabilities-{stamp}.json");

        await using var relay = LoopbackTcpRelay.Start(rdpPort);
        Console.WriteLine($"probe_relay listen=127.0.0.1:{relay.ListenPort} target=127.0.0.1:{rdpPort}");
        int helperPid = 0;
        try
        {
            string clientArguments = $"--rdp-session-client --relay-port {relay.ListenPort} --placement {options.Placement} " +
                $"--log \"{clientLog}\" --max-seconds {Math.Max(30, options.TimeoutSeconds * 4)}" +
                (options.CredentialFile is null ? "" : $" --credential-file \"{options.CredentialFile}\"");
            if (options.CredentialFile is not null) Console.WriteLine("probe_credential provisioning=windows-credential-manager (contents never logged)");
            helperPid = checked((int)InteractiveSessionLauncher.LaunchInConsoleSession(host, clientArguments, options.Session));
            Console.WriteLine($"probe_client_launched pid={helperPid} session={options.Session}");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int? lastState = null;
            TimeSpan? directReadySince = null;
            bool DirectConnected(WindowsSessionInventory inventory)
            {
                var connections = RdpConnections();
                return relay.Accepted > 0 && inventory.Find(options.Session) is { State: WtsConnectState.Active } entry &&
                    entry.UserSid == ownerSid &&
                    string.Equals(entry.ClientName, Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
                    connections.Length == 1 && IsLoopback(connections[0].RemoteEndPoint.Address) &&
                    connections[0].RemoteEndPoint.Port == relay.LastTargetSourcePort;
            }
            var deadline = TimeSpan.FromSeconds(options.TimeoutSeconds);
            while (clock.Elapsed < deadline)
            {
                WindowsSessionInventory current;
                try { current = WindowsSessionTable.ReadSnapshot(); }
                catch (Exception error) { Console.WriteLine($"probe_poll_failed type={error.GetType().Name}"); await Task.Delay(250); continue; }
                if (current.Find(options.Session) is { } entry && (int)entry.State != lastState)
                {
                    lastState = (int)entry.State;
                    Console.WriteLine($"probe_session_state elapsed_ms={clock.ElapsedMilliseconds} state={entry.State} locked={entry.Locked} protocol={entry.ProtocolType}");
                }
                if (direct)
                {
                    if (current.ConsoleSessionId != options.ExpectedConsole ||
                        current.Find(current.ConsoleSessionId)?.UserSid != before.Find(before.ConsoleSessionId)?.UserSid ||
                        current.Find(options.Session)?.UserSid != ownerSid)
                        return Fail("direct-reconnect-session-identity-changed");
                    if (!DirectConnected(current)) directReadySince = null;
                    else
                    {
                        directReadySince ??= clock.Elapsed;
                        if (clock.Elapsed - directReadySince >= TimeSpan.FromSeconds(2)) break;
                    }
                }
                else if (current.Find(options.Session)?.State == WtsConnectState.Active) break;
                if (!IsRunning(helperPid))
                {
                    Console.WriteLine("probe_client_exited_before_attach");
                    Console.WriteLine(ReadTail(clientLog));
                    return Fail("client-exited-before-attach");
                }
                await Task.Delay(250);
            }

            WindowsSessionInventory after;
            try { after = WindowsSessionTable.ReadSnapshot(); }
            catch (Exception error) { return Fail($"post-attach-enumeration-failed type={error.GetType().Name}"); }
            Console.WriteLine("probe_sessions_after " + Flatten(after));
            Console.WriteLine(WindowsSessionTable.Describe(after));
            Console.WriteLine($"probe_relay_accepted connections={relay.Accepted}");
            if (direct)
            {
                bool externalStillConnected = RdpConnections().Any(connection => connection.RemoteEndPoint.Equals(originalPeer));
                Console.WriteLine($"probe_direct_transport original_peer_still_connected={externalStillConnected}");
                if (directReadySince is null || clock.Elapsed - directReadySince < TimeSpan.FromSeconds(2) ||
                    !DirectConnected(after))
                    return Fail("direct-reconnect-not-confirmed");
            }
            if (after.Find(options.Session)?.State != WtsConnectState.Active)
            {
                Console.WriteLine(ReadTail(clientLog));
                return Fail($"attach-timeout timeout_s={options.TimeoutSeconds} state={(int?)after.Find(options.Session)?.State}");
            }
            var problems = SessionAttachmentVerifier.Compare(before, after, options.Session);
            Console.WriteLine(problems.Count == 0 ? "probe_invariants ok" :
                "probe_invariants failed " + string.Join(';', problems));
            if (problems.Count != 0)
            {
                Console.WriteLine(ReadTail(clientLog));
                return Fail("attach-invariants-failed");
            }
            Console.WriteLine("probe_attach_success session_reattached=true session_id_preserved=true console_preserved=true other_sessions_unchanged=true");
            if (direct) Console.WriteLine($"probe_result success elapsed_ms={clock.ElapsedMilliseconds} owned_transport_stable_ms=2000");

            if (!options.SkipCapabilities)
            {
                var capabilities = await RunCapabilities(host, options.Session, capabilityPath);
                if (capabilities is not null) Console.WriteLine("probe_capabilities " + capabilities);
            }
            if (options.KeepAlive)
            {
                Console.WriteLine("probe_kept_alive press Ctrl+C to detach");
                using var stop = new CancellationTokenSource();
                Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
                try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.WriteLine(ReadTail(clientLog));
            return Fail($"probe-exception type={error.GetType().Name} hresult=0x{error.HResult:X8} message={error.Message}");
        }
        finally
        {
            if (helperPid != 0) Console.WriteLine($"probe_detach terminated={SessionUserProcess.TryTerminate(helperPid, TimeSpan.FromSeconds(5))}");
            // The helper owns mstsc as a child; if the tree kill raced the log,
            // end only the exact client pid recorded in this probe's log.
            if (!direct && ClientPid(clientLog) is { } clientPid && IsRunning(clientPid))
                Console.WriteLine($"probe_client_detach pid={clientPid} terminated={SessionUserProcess.TryTerminate(clientPid, TimeSpan.FromSeconds(3))}");
            await relay.DisposeAsync();
            var restored = await WaitRestored(options.Session, before.ConsoleSessionId, TimeSpan.FromSeconds(10));
            Console.WriteLine($"probe_restored session={options.Session} state={(int?)restored?.Find(options.Session)?.State} console={restored?.ConsoleSessionId}");
            if (restored is not null && restored.Sessions.Any(entry => entry.SessionId != options.Session && before.Find(entry.SessionId) is null))
                Console.WriteLine("probe_warning session_created_after_detach");
        }
    }

    private static async Task<WindowsSessionInventory?> WaitRestored(uint session, uint console, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            try
            {
                var current = WindowsSessionTable.ReadSnapshot();
                if (current.ConsoleSessionId != console) return current;
                if (current.Find(session)?.State != WtsConnectState.Active) return current;
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { }
            await Task.Delay(250);
        }
        return null;
    }

    private static async Task<string?> RunCapabilities(string host, uint session, string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            int pid = SessionUserProcess.Start(session, host, $"--session-capability-report \"{path}\"");
            Console.WriteLine($"probe_capabilities_started pid={pid}");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(120))
            {
                if (File.Exists(path))
                {
                    await Task.Delay(200);
                    try { return Summarize(File.ReadAllText(path)); }
                    catch (IOException) { return "report-read-retry"; }
                }
                if (!IsRunning(pid)) { await Task.Delay(500); if (File.Exists(path)) continue; return "capability-process-exited-without-report"; }
                await Task.Delay(250);
            }
            return "capability-timeout";
        }
        catch (Exception error) { return $"capability-failed type={error.GetType().Name} message={error.Message}"; }
    }

    private static string Summarize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string Get(string section, string property)
        {
            if (!root.TryGetProperty(section, out var node) || !node.TryGetProperty(property, out var value)) return "n/a";
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "n/a" : value.ToString();
        }
        string capture = "n/a", diagnostics = "n/a", displays = "n/a";
        string CaptureSection(string section)
        {
            if (!root.TryGetProperty(section, out var node)) return "n/a";
            if (node.TryGetProperty("error", out var failure)) return "error=" + failure.GetString();
            return $"{Get(section, "frames")}f {Get(section, "width")}x{Get(section, "height")} p50={Get(section, "captureP50Ms")}ms";
        }
        capture = "gdi[" + CaptureSection("captureGdi") + "] dxgi[" + CaptureSection("captureDxgi") + "]";
        if (root.TryGetProperty("captureDiagnostics", out var diagnosticsNode))
            diagnostics = diagnosticsNode.ValueKind == JsonValueKind.Object && diagnosticsNode.TryGetProperty("error", out var failure)
                ? "error=" + failure.GetString() : diagnosticsNode.GetRawText();
        if (root.TryGetProperty("displays", out var displaysNode) && displaysNode.ValueKind == JsonValueKind.Array)
            displays = "count=" + displaysNode.GetArrayLength();
        return $"denial={Get("session", "Denial")} input={Get("inputToken", "ordinary")} displays={displays} capture={capture} diagnostics={Trim(diagnostics)}";
    }

    private static string Trim(string value) => value.Length <= 220 ? value : value[..220] + "…";

    private static async Task RelaySelfTest()
    {
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start(2);
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = Task.Run(async () =>
        {
            try
            {
                using var accepted = await echo.AcceptTcpClientAsync(stop.Token);
                using var stream = accepted.GetStream();
                byte[] buffer = new byte[64];
                int read = await stream.ReadAsync(buffer, stop.Token);
                if (read > 0) await stream.WriteAsync(buffer.AsMemory(0, read), stop.Token);
            }
            catch (Exception) { }
        }, CancellationToken.None);
        await using var relay = LoopbackTcpRelay.Start(echoPort);
        using var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, relay.ListenPort, stop.Token);
            using var stream = client.GetStream();
            byte[] probe = "relay"u8.ToArray();
            await stream.WriteAsync(probe, stop.Token);
            byte[] response = new byte[probe.Length];
            int read = 0;
            while (read < response.Length)
            {
                int chunk = await stream.ReadAsync(response.AsMemory(read), stop.Token);
                if (chunk == 0) break;
                read += chunk;
            }
            Console.WriteLine($"probe_relay_selftest forwarded={read == probe.Length && response.AsSpan().SequenceEqual(probe)}");
        }
        catch (Exception error) { Console.WriteLine($"probe_relay_selftest failed type={error.GetType().Name}"); }
        echo.Stop();
    }

    private static async Task<string> TcpProbe(int port)
    {
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            return "accepted";
        }
        catch (Exception error) when (error is SocketException) { return "refused(" + error.HResult.ToString("X8") + ")"; }
        catch (OperationCanceledException) { return "timeout"; }
    }

    private static string Flatten(WindowsSessionInventory snapshot) =>
        string.Join(" ", snapshot.Sessions.OrderBy(entry => entry.SessionId).Select(entry =>
            $"[{entry.SessionId}:{(int)entry.State}:{entry.UserName ?? "none"}:lock={entry.Locked}]"));

    private static void PrepareDirectory(string directory, string userSid)
    {
        Directory.CreateDirectory(directory);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(userSid),
            FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static string? ResolveHost(string? explicitPath)
    {
        if (explicitPath is not null) return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        var candidate = Path.Combine(AppContext.BaseDirectory, "RelaxDesk.Host.exe");
        return File.Exists(candidate) ? candidate : null;
    }


    private static bool IsRunning(int pid)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static int? ClientPid(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            foreach (string line in File.ReadLines(logPath))
            {
                int index = line.IndexOf("client_started pid=", StringComparison.Ordinal);
                if (index < 0) continue;
                string value = line[(index + "client_started pid=".Length)..].Split(' ')[0];
                if (int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out int pid) && pid > 0) return pid;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string ReadTail(string path)    {
        try
        {
            if (!File.Exists(path)) return "probe_log missing path=" + path;
            string[] lines = File.ReadAllLines(path);
            return "probe_log " + string.Join(" | ", lines.TakeLast(6));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "probe_log_unreadable"; }
    }

    private static string? TranscriptPath(string[] arguments)
    {
        for (int index = 0; index + 1 < arguments.Length; index++)
            if (arguments[index] == "--transcript") return arguments[index + 1];
        return null;
    }

    private sealed class TeeWriter(TextWriter original, TextWriter file) : TextWriter
    {
        public override System.Text.Encoding Encoding => original.Encoding;
        public override void Write(char value) { original.Write(value); file.Write(value); }
        public override void Write(string? value) { original.Write(value); file.Write(value); }
        public override void WriteLine(string? value) { original.WriteLine(value); file.WriteLine(value); }
        public override void Flush() { original.Flush(); file.Flush(); }
    }

    private static int Fail(string reason)
    {
        Console.WriteLine("probe_result failed reason=" + reason);
        return 1;
    }

    private static Options Parse(string[] arguments)
    {
        uint session = 0; uint? expectedConsole = null; string? owner = null, host = null, placement = "offscreen", credentialFile = null;
        int timeout = 30; bool dry = false, skip = false, keep = false;
        for (int index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--session": session = uint.Parse(arguments[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--owner-sid": owner = arguments[++index]; break;
                case "--host-exe": host = arguments[++index]; break;
                case "--placement": placement = arguments[++index]; break;
                case "--timeout": timeout = int.Parse(arguments[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--dry-run": dry = true; break;
                case "--skip-capabilities": skip = true; break;
                case "--keep-alive": keep = true; break;
                case "--credential-file": credentialFile = arguments[++index]; break;
                case "--direct-reconnect-console": expectedConsole = uint.Parse(arguments[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--transcript": index++; break;
                default: throw new ArgumentException("Unknown option " + arguments[index]);
            }
        }
        if (session == 0) throw new ArgumentException("--session <id> is required");
        if (placement is not ("offscreen" or "hidden")) throw new ArgumentException("--placement must be offscreen or hidden");
        if (timeout is < 5 or > 300) throw new ArgumentException("--timeout must be 5..300 seconds");
        if (expectedConsole.HasValue && (string.IsNullOrWhiteSpace(owner) || keep || credentialFile is not null))
            throw new ArgumentException("Direct reconnect requires --owner-sid and a bounded run using existing Windows credentials");
        return new(session, owner, host, placement, timeout, dry, skip, keep, credentialFile, expectedConsole);
    }
}
