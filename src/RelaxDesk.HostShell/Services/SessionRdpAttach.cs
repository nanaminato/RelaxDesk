using System.IO;
using System.Diagnostics;
using System.Text.Json;
using RelaxDesk.Core;
using RelaxDesk.Session;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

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
    static readonly SemaphoreSlim gate = new(1);
    static Attachment? current;
    static long cooldownUntil, nextPolicyCheck;
    static int suppressed;

    /// <summary>Test seams. Production defaults read and control the real session.</summary>
    internal static Func<WindowsSessionSnapshot> ReadSession { get; set; } = WindowsSessionAccess.Read;
    internal static Func<bool> PolicyEnabled { get; set; } = MachinePolicyEnabled;
    internal static Func<uint, CancellationToken, Task<bool>> Authorize { get; set; } = SessionAgentClient.AuthorizeRdpAttach;
    internal static Func<uint, CancellationToken, Task<bool>> Takeover { get; set; } = SessionAgentClient.TakeoverSession;
    internal static Func<int?> ReadRdpPort { get; set; } = WindowsSessionTable.ReadRdpListenerPort;
    internal static Func<string?> ResolveClient { get; set; } = ResolveHostClient;
    internal static Func<uint, int, string, CancellationToken, Task<Attachment?>> StartClient { get; set; } = StartProductionClient;

    internal sealed class Attachment(Func<bool> alive, Action release) : IDisposable
    {
        int disposed;

        public bool Alive
        {
            get
            {
                try { return Volatile.Read(ref disposed) == 0 && alive(); }
                catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { return false; }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { release(); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
    }

    static string SizePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-attach-size.json");
    static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "rdp-attach.log");

    static string YieldPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-yield.json");

    static bool MachinePolicyEnabled()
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

    static bool Enabled() => PolicyEnabled();

    /// <summary>True while this shell holds a loopback attachment.</summary>
    internal static bool IsAttached => Volatile.Read(ref current) is not null;

    /// <summary>Clears the explicit-stop suppression when the user starts sharing.</summary>
    internal static void Allow() => Volatile.Write(ref suppressed, 0);

    /// <summary>
    /// Stops any live attachment. <paramref name="suppress"/> is true for an
    /// explicit Stop Sharing so the coordination loop cannot immediately attach
    /// the same session again.
    /// </summary>
    internal static void Stop(bool suppress)
    {
        if (suppress) Volatile.Write(ref suppressed, 1);
        Release(suppress ? "session_attach_stopped" : "session_attach_released");
    }

    static void Release(string reason)
    {
        var existing = Interlocked.Exchange(ref current, null);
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
        Volatile.Write(ref suppressed, 0);
        Volatile.Write(ref cooldownUntil, 0);
        Interlocked.Exchange(ref nextPolicyCheck, 0);
    }

    /// <summary>
    /// Periodically re-checks the machine policy while an attachment is held so
    /// an explicit revoke tears the helper down instead of leaving the session
    /// attached indefinitely.
    /// </summary>
    internal static void Maintain()
    {
        var held = Volatile.Read(ref current);
        if (held is null) return;
        // An external mstsc took the session over; yield instead of fighting.
        if (!held.Alive)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(YieldPath)!);
                File.WriteAllText(YieldPath, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Release("session_attach_yielded");
            return;
        }
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref nextPolicyCheck)) return;
        Interlocked.Exchange(ref nextPolicyCheck, now + 10000);
        if (Volatile.Read(ref suppressed) == 0 && Enabled()) return;
        Release("session_attach_revoked");
    }

    static long nextSizeSample;

    /// <summary>
    /// Keeps the last usable desktop size so the next attach restores it
    /// instead of falling back to the RDP default.
    /// </summary>
    internal static void RecordDisplaySize()
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref nextSizeSample)) return;
        Interlocked.Exchange(ref nextSizeSample, now + 5000);
        try
        {
            using var desktop = new Desktop();
            if (desktop.Width is < 640 or > 7680 || desktop.Height is < 480 or > 4320) return;
            Directory.CreateDirectory(Path.GetDirectoryName(SizePath)!);
            File.WriteAllText(SizePath, JsonSerializer.Serialize(new { width = desktop.Width, height = desktop.Height }));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException) { }
    }

    static (int Width, int Height)? ReadDisplaySize()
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

    static long disconnectedSince;

    /// <summary>Attaches the current session when it is disconnected. Idempotent.</summary>
    internal static async Task<bool> EnsureAsync(CancellationToken ct)
    {
        var snapshot = ReadSession();
        if (snapshot.Denial is null)
        {
            Interlocked.Exchange(ref disconnectedSince, 0);
            return true;
        }
        // A locked, still-connected session (an external mstsc sitting at the
        // logon screen) can only be served after an authorized takeover. The
        // broker disconnects that client; the ordinary attach path then runs.
        bool takeover = snapshot.Denial == "session-locked" && Enabled();
        if (snapshot.Denial != "session-not-active" && !takeover)
        {
            Interlocked.Exchange(ref disconnectedSince, 0);
            return false;
        }
        if (Volatile.Read(ref suppressed) != 0)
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
        if (takeover)
        {
            try
            {
                if (!await Takeover(session, ct))
                {
                    RecordState("session_attach_takeover_denied");
                    return false;
                }
                RecordState($"session_attach_takeover_ok session={session}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Record("session_attach_takeover_failed type=" + error.GetType().Name);
                return false;
            }
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(10) && ReadSession().Denial != "session-not-active")
                await Task.Delay(250, ct);
            Interlocked.Exchange(ref disconnectedSince, 0);
        }
        else
        {
            // Do not race a user's mstsc reconnect: require the session to stay
            // disconnected for a short interval before taking it over.
            long now = Environment.TickCount64;
            long since = Interlocked.Read(ref disconnectedSince);
            if (since == 0)
            {
                Interlocked.Exchange(ref disconnectedSince, now);
                return false;
            }
            if (now - since < 2500) return false;
        }
        bool authorized;
        try { authorized = await Authorize(session, ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Record("session_attach_broker_unavailable type=" + error.GetType().Name);
            return false;
        }
        if (!authorized)
        {
            Record("session_attach_denied");
            return false;
        }
        await gate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref suppressed) != 0)
            {
                RecordState("session_attach_suppressed");
                return false;
            }
            if (current is { } existing)
            {
                if (existing.Alive && ReadSession().Denial is null) return true;
                existing.Dispose();
                current = null;
            }
            if (ReadSession().Denial is null) return true;
            if (Environment.TickCount64 < Volatile.Read(ref cooldownUntil))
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
                while (clock.Elapsed < TimeSpan.FromSeconds(25))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref suppressed) != 0)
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
                    if (now.Denial is null && now.SessionId == session)
                    {
                        current = attachment;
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
                    Volatile.Write(ref cooldownUntil, Environment.TickCount64 + 20000);
                }
            }
        }
        finally { gate.Release(); }
    }

    static Task<Attachment?> StartProductionClient(uint session, int port, string host, CancellationToken ct)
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
                () => relay.IsListening && !process.HasExited,
                () =>
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                    process.Dispose();
                    _ = relay.DisposeAsync();
                }));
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

    static string? ResolveHostClient()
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

    static void Record(string message) => Log?.Invoke(message);

    static long nextStateLog;
    static void RecordState(string message)
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref nextStateLog)) return;
        Interlocked.Exchange(ref nextStateLog, now + 10000);
        Record(message);
    }
}
