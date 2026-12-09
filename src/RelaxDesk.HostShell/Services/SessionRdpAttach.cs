using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RelaxDesk.Core.Transport;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Session.Rdp;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Services;

/// <summary>
/// Attaches the shell's own disconnected session through a loopback RDP client
/// before the coordination lease is evaluated. The client is the installed Host
/// executable running as a helper process in this session, on a private desktop,
/// so it never appears in the captured desktop image.
///
/// Authorization is the machine-scope "unattended lock-screen access" record
/// written by the elevated service setup. The installed LocalSystem broker
/// re-checks the authenticated session, console ownership and that same record
/// before this class starts a client, so no user-writable file can authorize an
/// attach.
///
/// One attachment at a time, with a cooldown so a retry cannot accumulate
/// clients. Explicit stop suppresses re-attachment until sharing starts again;
/// revoking the machine policy releases a live attachment on the next check.
/// </summary>
internal static class SessionRdpAttach
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static Attachment? _current;
    private static long _cooldownUntil, _nextPolicyCheck, _ownershipLostAt;
    private static int _suppressed;

    /// <summary>Test seams. Production defaults read and control the real session.</summary>
    internal static Func<WindowsSessionSnapshot> ReadSession { get; set; } = WindowsSessionAccess.Read;
    internal static Func<bool> PolicyEnabled { get; set; } = MachinePolicyEnabled;
    internal static Func<uint, CancellationToken, Task<bool>> Authorize { get; set; } = SessionAgentClient.AuthorizeRdpAttach;
    internal static Func<int?> ReadRdpPort { get; set; } = WindowsSessionTable.ReadRdpListenerPort;
    internal static Func<uint, int?, System.Net.IPEndPoint?> ReadRdpPeer { get; set; } = WindowsSessionTable.ReadRdpPeer;
    internal static Func<string?> ResolveClient { get; set; } = ResolveHostClient;
    internal static Func<uint, int, string, CancellationToken, Task<Attachment?>> StartClient { get; set; } = StartProductionClient;

    internal sealed class Attachment(Func<bool> alive, Action release, Func<bool>? ownsSession = null, Action? stopAccepting = null) : IDisposable
    {
        private int _disposed;

        public bool Alive
        {
            get
            {
                try { return Volatile.Read(ref _disposed) == 0 && alive(); }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { return false; }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { release(); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }

        public bool OwnsSession => Alive && (ownsSession?.Invoke() ?? true);
        public void StopAccepting() => stopAccepting?.Invoke();
    }

    private static string SizePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-attach-size.json");

    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "rdp-attach.log");

    private static string YieldPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-yield.json");

    private static bool MachinePolicyEnabled()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.User is { } owner && ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(owner.Value);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    private static bool Enabled() => PolicyEnabled();

    /// <summary>True while this shell holds a loopback attachment.</summary>
    internal static bool IsAttached => Volatile.Read(ref _current) is not null;

    /// <summary>Clears the explicit-stop suppression when the user starts sharing.</summary>
    internal static void Allow() => Volatile.Write(ref _suppressed, 0);

    /// <summary>
    /// Stops any live attachment. <paramref name="suppress"/> is true for an
    /// explicit Stop Sharing so the coordination loop cannot immediately attach
    /// the same session again.
    /// </summary>
    internal static void Stop(bool suppress)
    {
        if (suppress) Volatile.Write(ref _suppressed, 1);
        Release(suppress ? "session_attach_stopped" : "session_attach_released");
    }

    private static void Release(string reason)
    {
        var existing = Interlocked.Exchange(ref _current, null);
        Interlocked.Exchange(ref _ownershipLostAt, 0);
        if (existing is null) return;
        existing.Dispose();
        Record(reason);
    }

    /// <summary>Releases a live helper after the machine policy was revoked.</summary>
    internal static void Revoke() => Release("session_attach_revoked");

    /// <summary>Clears held state between contracts without touching production policy.</summary>
    internal static void ResetForTests()
    {
        Release("session_attach_reset");
        Volatile.Write(ref _suppressed, 0);
        Volatile.Write(ref _cooldownUntil, 0);
        Interlocked.Exchange(ref _nextPolicyCheck, 0);
    }

    /// <summary>
    /// Periodically re-checks the machine policy while an attachment is held so
    /// an explicit revoke tears the helper down instead of leaving the session
    /// attached indefinitely.
    /// </summary>
    internal static bool Maintain()
    {
        var held = Volatile.Read(ref _current);
        if (held is null) return false;
        if (!held.OwnsSession)
        {
            var snapshot = ReadSession();
            bool external = snapshot.SessionId is { } session && session != snapshot.ConsoleSessionId &&
                snapshot.ConnectionState == 0 && ReadRdpPeer(session, null) is { } peer &&
                !WindowsSessionTable.IsLoopbackPeer(peer);
            long nowLost = Environment.TickCount64;
            if (!external)
            {
                // An external reconnect can briefly leave no attributable TCP row.
                long since = Interlocked.Read(ref _ownershipLostAt);
                if (since == 0) Interlocked.CompareExchange(ref _ownershipLostAt, nowLost, 0);
                if (since == 0 || nowLost - since < 1500) return false;
                Volatile.Write(ref _cooldownUntil, nowLost + 10000);
                Release(held.Alive ? "session_attach_transport_lost" : "session_attach_helper_failed");
                return false;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(YieldPath)!);
                File.WriteAllText(YieldPath, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Volatile.Write(ref _cooldownUntil, Environment.TickCount64 + 120000);
            Release("session_attach_yielded");
            return true;
        }
        Interlocked.Exchange(ref _ownershipLostAt, 0);
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _nextPolicyCheck)) return false;
        Interlocked.Exchange(ref _nextPolicyCheck, now + 10000);
        if (Volatile.Read(ref _suppressed) == 0 && Enabled()) return false;
        Release("session_attach_revoked");
        return false;
    }

    private static long _nextSizeSample;

    /// <summary>
    /// Keeps the last usable desktop size so the next attach restores it
    /// instead of falling back to the RDP default.
    /// </summary>
    internal static void RecordDisplaySize()
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _nextSizeSample)) return;
        Interlocked.Exchange(ref _nextSizeSample, now + 5000);
        try
        {
            using var desktop = new Desktop();
            if (desktop.Width is < 640 or > 7680 || desktop.Height is < 480 or > 4320) return;
            Directory.CreateDirectory(Path.GetDirectoryName(SizePath)!);
            File.WriteAllText(SizePath, JsonSerializer.Serialize(new { width = desktop.Width, height = desktop.Height }));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException) { }
    }

    private static (int Width, int Height)? ReadDisplaySize()
    {
        try
        {
            if (!File.Exists(SizePath)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(SizePath));
            if (!document.RootElement.TryGetProperty("width", out var width) || !width.TryGetInt32(out int w) ||
                !document.RootElement.TryGetProperty("height", out var height) || !height.TryGetInt32(out int h)) return null;
            return w is >= 640 and <= 7680 && h is >= 480 and <= 4320 ? (w, h) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static long _disconnectedSince;

    /// <summary>Attaches the current session when it is disconnected. Idempotent.</summary>
    internal static async Task<bool> EnsureAsync(CancellationToken ct, bool direct = false)
    {
        var snapshot = ReadSession();
        if (!direct && snapshot.Denial is null)
        {
            Interlocked.Exchange(ref _disconnectedSince, 0);
            return true;
        }
        if (direct ? snapshot.ConnectionState != 0 : snapshot.Denial != "session-not-active")
        {
            Interlocked.Exchange(ref _disconnectedSince, 0);
            return false;
        }
        if (Volatile.Read(ref _suppressed) != 0)
        {
            RecordState("session_attach_suppressed");
            return false;
        }
        if (!Enabled())
        {
            RecordState("session_attach_disabled");
            return false;
        }
        if (snapshot.SessionId is not { } session || session == snapshot.ConsoleSessionId)
        {
            RecordState($"session_attach_refused session={snapshot.SessionId} console={snapshot.ConsoleSessionId}");
            return false;
        }
        var external = direct ? ReadRdpPeer(session, null) : null;
        switch (direct)
        {
            case true when (external is null || WindowsSessionTable.IsLoopbackPeer(external)):
                return false;
            case false:
            {
                if (Environment.TickCount64 < Volatile.Read(ref _cooldownUntil)) return false;
                // Wait for a transient external reconnect before starting a local client.
                long observedAt = Environment.TickCount64;
                long since = Interlocked.Read(ref _disconnectedSince);
                if (since == 0)
                {
                    Interlocked.Exchange(ref _disconnectedSince, observedAt);
                    return false;
                }
                if (observedAt - since < 2500) return false;
                try
                {
                    if (!await Authorize(session, ct))
                    {
                        Record("session_attach_denied");
                        return false;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Record("session_attach_broker_unavailable type=" + error.GetType().Name);
                    return false;
                }

                break;
            }
        }

        await Gate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _suppressed) != 0)
            {
                RecordState("session_attach_suppressed");
                return false;
            }
            if (_current is { } existing)
            {
                if (direct) return false;
                if (existing.OwnsSession && ReadSession().Denial is null) return true;
                return false; // Maintain classifies the loss before another helper may start.
            }
            var pending = ReadSession();
            if (!direct && pending.Denial is null) return true;
            if ((direct ? pending.ConnectionState != 0 || !Equals(ReadRdpPeer(session, null), external) :
                    pending.Denial != "session-not-active") || pending.SessionId != session ||
                pending.ConsoleSessionId != snapshot.ConsoleSessionId) return false;
            if (!direct && Environment.TickCount64 < Volatile.Read(ref _cooldownUntil))
            {
                Record("session_attach_cooldown");
                return false;
            }
            string? host = ResolveClient();
            int? port = ReadRdpPort();
            if (host is null || port is not (> 0 and <= 65535))
            {
                Record("session_attach_unavailable host=" + (host ?? "missing"));
                return false;
            }
            Attachment? attachment = null;
            bool attached = false;
            try
            {
                attachment = await StartClient(session, port.Value, host, ct);
                if (attachment is null)
                {
                    Record($"session_attach_unavailable session={session} reason=client-start");
                    return false;
                }
                var clock = Stopwatch.StartNew();
                bool owned = false;
                TimeSpan? readySince = null;
                while (clock.Elapsed < TimeSpan.FromSeconds(25))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _suppressed) != 0)
                    {
                        RecordState("session_attach_suppressed");
                        break;
                    }
                    if (!attachment.Alive)
                    {
                        Record("session_attach_client_exited");
                        break;
                    }
                    var now = ReadSession();
                    if (now.SessionId != session || now.ConsoleSessionId != snapshot.ConsoleSessionId || !Enabled()) break;
                    bool owns = attachment.OwnsSession;
                    if (direct && owned && !owns && now.ConnectionState == 0 &&
                        ReadRdpPeer(session, port) is { } other && !WindowsSessionTable.IsLoopbackPeer(other)) break;
                    owned |= owns;
                    if (now.Denial is null && owns) readySince ??= clock.Elapsed;
                    else readySince = null;
                    if (readySince is { } since && clock.Elapsed - since >= TimeSpan.FromMilliseconds(800))
                    {
                        attachment.StopAccepting();
                        // A newly owned attachment supersedes an earlier external yield.
                        if (direct)
                        {
                            try { File.Delete(YieldPath); }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                            { Record("session_attach_yield_clear_failed type=" + error.GetType().Name); }
                        }
                        Volatile.Write(ref _cooldownUntil, 0);
                        _current = attachment;
                        attached = true;
                        Record($"session_attach_ready session={session} elapsed_ms={clock.ElapsedMilliseconds}");
                        return true;
                    }
                    await Task.Delay(400, ct);
                }
                Record($"session_attach_timeout session={session} denial={ReadSession().Denial}");
                return false;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Record($"session_attach_failed type={error.GetType().Name}");
                return false;
            }
            finally
            {
                if (!attached)
                {
                    attachment?.Dispose();
                    Volatile.Write(ref _cooldownUntil, Environment.TickCount64 + (direct ? 20000 : 10000));
                }
            }
        }
        finally { Gate.Release(); }
    }

    private static Task<Attachment?> StartProductionClient(uint session, int port, string host, CancellationToken ct)
    {
        var relay = LoopbackTcpRelay.Start(port);
        Process? client = null;
        try
        {
            var start = new ProcessStartInfo(host)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(host)!
            };
            foreach (string argument in new[]
            {
                "--rdp-session-client", "--relay-port", relay.ListenPort.ToString(),
                "--placement", "hidden", "--log", LogPath, "--max-seconds", "86400"
            }) start.ArgumentList.Add(argument);
            if (ReadDisplaySize() is { } size)
            {
                start.ArgumentList.Add("--width");
                start.ArgumentList.Add(size.Width.ToString());
                start.ArgumentList.Add("--height");
                start.ArgumentList.Add(size.Height.ToString());
            }
            client = Process.Start(start) ?? throw new IOException("Session attach helper did not start");
            var process = client;
            Record($"session_attach_started session={session} rdp_port={port} client_pid={process.Id}");
            return Task.FromResult<Attachment?>(new Attachment(
                () => !process.HasExited,
                () =>
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                    process.Dispose();
                    _ = relay.DisposeAsync();
                },
                () => relay.LastTargetSourcePort is > 0 and var sourcePort &&
                    ReadRdpPeer(session, port) is { } peer && WindowsSessionTable.IsLoopbackPeer(peer) &&
                    peer.Port == sourcePort, relay.StopAccepting));
        }
        catch
        {
            try { if (client is { HasExited: false }) client.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            client?.Dispose();
            _ = relay.DisposeAsync();
            throw;
        }
    }

    private static string? ResolveHostClient()
    {
        string baseDirectory = AppContext.BaseDirectory;
        foreach (string candidate in new[]
        {
            Path.Combine(baseDirectory, "..", "Host", "RelaxDesk.Host.exe"),
            Path.Combine(baseDirectory, "RelaxDesk.Host.exe")
        })
        {
            string full = Path.GetFullPath(candidate);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    internal static Action<string>? Log { get; set; }

    private static void Record(string message) => Log?.Invoke(message);

    private static long _nextStateLog;

    private static void RecordState(string message)
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _nextStateLog)) return;
        Interlocked.Exchange(ref _nextStateLog, now + 10000);
        Record(message);
    }
}
