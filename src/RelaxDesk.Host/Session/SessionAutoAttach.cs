using System.Diagnostics;
using System.Text.Json;
using RelaxDesk.Core;
using RelaxDesk.Session;
using RelaxDesk.Windows;

namespace RelaxDesk.Host;

/// <summary>
/// Host-side automatic attachment for the authorized session it runs in. When
/// Windows reports the session as disconnected, the Host keeps a loopback RDP
/// connection to this same machine so the session gets a display back, then
/// re-checks admission. The RDP client runs on a private desktop so it can
/// never appear in the session's own captured image (self-mirroring).
///
/// Enabled only by an explicit per-user configuration file; Home scenarios and
/// machines without the file keep the previous behavior with no extra process.
/// One attachment at a time, with a cooldown after failure, so a retrying
/// Viewer cannot accumulate RDP clients.
/// </summary>
static class SessionAutoAttach
{
    static readonly SemaphoreSlim gate = new(1);
    static Attachment? current;
    static long cooldownUntil;
    static int exitHook;

    sealed class Attachment(LoopbackTcpRelay relay, int clientPid, nint desktop)
    {
        public bool Alive
        {
            get
            {
                if (clientPid <= 0 || !relay.IsListening) return false;
                try { using var process = Process.GetProcessById(clientPid); return !process.HasExited; }
                catch (ArgumentException) { return false; }
            }
        }

        public ValueTask DisposeAsync()
        {
            RdpSessionClient.TerminateClient(clientPid);
            RdpSessionClient.ReleaseDesktop(desktop);
            return relay.DisposeAsync();
        }
    }

    static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-host-attach.json");
    static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "rdp-attach.log");

    static bool Enabled()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return false;
            using var document = JsonDocument.Parse(File.ReadAllBytes(ConfigPath), new JsonDocumentOptions { MaxDepth = 4 });
            return document.RootElement.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true when the session is usable for media admission, attaching it
    /// first if the configuration allows that and it is currently disconnected.
    /// </summary>
    public static async Task<bool> EnsureAsync(CancellationToken ct)
    {
        var snapshot = WindowsSessionAccess.Read();
        if (snapshot.Denial is null) return true;
        if (snapshot.Denial != "session-not-active") return false;
        if (!Enabled())
        {
            HostSessionLog.Write("rdp_attach_disabled config_missing");
            return false;
        }
        if (snapshot.SessionId is not { } session || session == snapshot.ConsoleSessionId)
        {
            HostSessionLog.Write($"rdp_attach_refused session={snapshot.SessionId} console={snapshot.ConsoleSessionId}");
            return false;
        }
        await gate.WaitAsync(ct);
        try
        {
            if (current is { } existing)
            {
                if (existing.Alive && WindowsSessionAccess.Read().Denial is null) return true;
                await existing.DisposeAsync();
                current = null;
            }
            if (WindowsSessionAccess.Read().Denial is null) return true;
            if (Environment.TickCount64 < Volatile.Read(ref cooldownUntil))
            {
                HostSessionLog.Write("rdp_attach_cooldown");
                return false;
            }
            int? port = WindowsSessionTable.ReadRdpListenerPort();
            if (port is not (> 0 and <= 65535))
            {
                HostSessionLog.Write("rdp_attach_failed reason=rdp-listener-unavailable");
                return false;
            }
            HostSessionLog.Write($"rdp_attach_started session={session} rdp_port={port}");
            var relay = LoopbackTcpRelay.Start(port.Value);
            int pid = 0;
            nint desktop = 0;
            bool attached = false;
            try
            {
                var client = RdpSessionClient.LaunchHiddenLoopbackClient(relay.ListenPort, LogPath);
                pid = client.Pid;
                desktop = client.DesktopHandle;
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(25))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!RdpSessionClient.ClientRunning(pid))
                    {
                        HostSessionLog.Write("rdp_attach_client_exited");
                        break;
                    }
                    var now = WindowsSessionAccess.Read();
                    if (now.Denial is null && now.SessionId == session)
                    {
                        current = new Attachment(relay, pid, desktop);
                        attached = true;
                        InstallExitHook();
                        HostSessionLog.Write($"rdp_attach_ready session={session} relay_port={relay.ListenPort} client_pid={pid} elapsed_ms={clock.ElapsedMilliseconds}");
                        return true;
                    }
                    await Task.Delay(400, ct);
                }
                HostSessionLog.Write($"rdp_attach_timeout session={session} denial={WindowsSessionAccess.Read().Denial}");
                return false;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                HostSessionLog.Write($"rdp_attach_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                return false;
            }
            finally
            {
                if (!attached)
                {
                    RdpSessionClient.TerminateClient(pid);
                    RdpSessionClient.ReleaseDesktop(desktop);
                    await relay.DisposeAsync();
                    Volatile.Write(ref cooldownUntil, Environment.TickCount64 + 20000);
                }
            }
        }
        finally { gate.Release(); }
    }

    static void InstallExitHook()
    {
        if (Interlocked.Exchange(ref exitHook, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                if (current is { } value) _ = value.DisposeAsync();
            }
            catch (Exception) { }
        };
    }
}

