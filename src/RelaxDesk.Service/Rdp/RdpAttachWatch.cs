using RelaxDesk.Core.Session;
using RelaxDesk.Core.Transport;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Rdp;

namespace RelaxDesk.Service.Rdp;

/// <summary>
/// Machine-scope watcher that keeps one explicitly enabled Windows session
/// attached through a RelaxDesk-managed loopback RDP connection. It only acts
/// when the session is disconnected, never touches the physical console and
/// never signs in, signs out or switches another account.
///
/// This is the interim runtime for the Host-side attachment: it uses the same
/// relay/client path the Host will use, so the Viewer finds the session active
/// without any manual probe or external mstsc.
/// </summary>
static class RdpAttachWatch
{
    public static async Task<int> Run(string[] arguments)
    {
        uint session = 0; string? hostExe = null; int interval = 2000;
        for (int index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--session": session = uint.Parse(arguments[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--host-exe": hostExe = arguments[++index]; break;
                case "--interval": interval = int.Parse(arguments[++index], System.Globalization.CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException("Unknown attach watcher option " + arguments[index]);
            }
        }
        if (session is 0 or uint.MaxValue) throw new ArgumentException("--session <id> is required");
        if (hostExe is null || !File.Exists(hostExe)) throw new FileNotFoundException("--host-exe must point to the running RelaxDesk.Host.exe");
        if (interval is < 500 or > 30000) throw new ArgumentException("--interval must be 500..30000 ms");
        if (!WindowsSessionTable.IsLocalSystem) { Console.Error.WriteLine("attach_watch_failed reason=requires-local-system"); return 2; }
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RelaxDesk", "rdp");
        Directory.CreateDirectory(directory);
        string enabled = Path.Combine(directory, "watch.enabled"), logPath = Path.Combine(directory, "watch.log");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
        Log(logPath, $"watch_started pid={Environment.ProcessId} session={session} host={hostExe}");
        Attachment? attachment = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!File.Exists(enabled))
                {
                    Log(logPath, "watch_disabled reason=enable-file-missing");
                    break;
                }
                WindowsSessionInventory snapshot;
                try { snapshot = WindowsSessionTable.ReadSnapshot(); }
                catch (Exception error) { Log(logPath, "watch_session_read_failed type=" + error.GetType().Name); await Task.Delay(interval, stop.Token); continue; }
                var target = snapshot.Find(session);
                if (target is null) { Log(logPath, "watch_target_missing session=" + session); break; }
                if (snapshot.ConsoleSessionId == session) { Log(logPath, "watch_refused reason=physical-console-session"); break; }
                switch (target.State)
                {
                    case WtsConnectState.Disconnected:
                    {
                        if (attachment is { } stale) { await stale.DisposeAsync(); attachment = null; }
                        Log(logPath, $"watch_attach_start session={session}");
                        try
                        {
                            attachment = await Attachment.Start(session, hostExe, logPath, TimeSpan.FromSeconds(30), stop.Token);
                            Log(logPath, $"watch_attached session={session} state={attachment.State} locked={attachment.Locked} helper_pid={attachment.HelperPid}");
                        }
                        catch (Exception error)
                        {
                            Log(logPath, $"watch_attach_failed type={error.GetType().Name} message={error.Message}");
                            await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                        }

                        break;
                    }
                    case WtsConnectState.Active:
                    {
                        switch (attachment)
                        {
                            case { } current when !current.IsAlive:
                                Log(logPath, "watch_client_lost");
                                await current.DisposeAsync();
                                attachment = null;
                                break;
                            case null:
                                Log(logPath, "watch_session_active_external");
                                break;
                        }

                        break;
                    }
                    default:
                        Log(logPath, "watch_state=" + target.State);
                        break;
                }
                await Task.Delay(interval, stop.Token);
            }
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        finally
        {
            if (attachment is { } last) await last.DisposeAsync();
            Log(logPath, "watch_stopped");
        }
    }

    private sealed class Attachment : IAsyncDisposable
    {
        private readonly LoopbackTcpRelay _relay;
        private readonly string _hostExe, _logPath;
        private readonly uint _session;
        private int _helperPid;

        private Attachment(LoopbackTcpRelay relay, string hostExe, string logPath, uint session)
        {
            _relay = relay; _hostExe = hostExe; _logPath = logPath; _session = session;
        }
        public int HelperPid => _helperPid;
        public WtsConnectState State { get; private set; }
        public bool? Locked { get; private set; }
        public bool IsAlive
        {
            get
            {
                if (_helperPid <= 0 || !_relay.IsListening) return false;
                try { using var process = System.Diagnostics.Process.GetProcessById(_helperPid); return !process.HasExited; }
                catch (ArgumentException) { return false; }
            }
        }

        public static async Task<Attachment> Start(uint session, string hostExe, string logPath, TimeSpan timeout, CancellationToken ct)
        {
            int? rdpPort = WindowsSessionTable.ReadRdpListenerPort();
            if (rdpPort is not (> 0 and <= 65535)) throw new IOException("RDP listener is not registered");
            var relay = LoopbackTcpRelay.Start(rdpPort.Value);
            var attachment = new Attachment(relay, hostExe, logPath, session);
            try
            {
                string clientArguments = $"--rdp-session-client --relay-port {relay.ListenPort} --placement hidden " +
                    $"--log \"{Path.Combine(Path.GetDirectoryName(logPath)!, "client-watch.log")}\" --max-seconds 86400";
                attachment._helperPid = checked((int)InteractiveSessionLauncher.LaunchInConsoleSession(hostExe, clientArguments, session));
                Log(logPath, $"watch_client_launched helper_pid={attachment._helperPid} relay_port={relay.ListenPort}");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.Elapsed < timeout)
                {
                    ct.ThrowIfCancellationRequested();
                    var snapshot = WindowsSessionTable.ReadSnapshot();
                    if (snapshot.Find(session) is { } entry)
                    {
                        attachment.State = entry.State;
                        attachment.Locked = entry.Locked;
                        if (entry.State == WtsConnectState.Active && entry.Locked == false) return attachment;
                    }
                    if (!attachment.IsAlive) throw new IOException("RDP client exited before the session became active");
                    await Task.Delay(300, ct);
                }
                // Keep the attachment even when the lock flag is still settling; the
                // Viewer admission decides what it can use.
                Log(logPath, $"watch_attach_timeout session={session} state={attachment.State} locked={attachment.Locked}");
                return attachment;
            }
            catch
            {
                await attachment.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_helperPid > 0) SessionUserProcess.TryTerminate(_helperPid, TimeSpan.FromSeconds(5));
            _helperPid = 0;
            await _relay.DisposeAsync();
            Log(_logPath, "watch_client_stopped session=" + _session);
        }
    }

    private static void Log(string path, string message)
    {
        string line = DateTimeOffset.UtcNow.ToString("O") + " " + message;
        try
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
            writer.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
