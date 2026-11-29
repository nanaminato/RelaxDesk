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
/// Only enabled by the explicit per-user configuration file; one attachment at
/// a time, with a cooldown so a retry cannot accumulate clients.
/// </summary>
internal static class SessionRdpAttach
{
    static readonly SemaphoreSlim gate = new(1);
    static Attachment? current;
    static long cooldownUntil;

    sealed class Attachment(LoopbackTcpRelay relay, Process client)
    {
        public bool Alive
        {
            get
            {
                try { return relay.IsListening && !client.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }

        public void Dispose()
        {
            try { if (!client.HasExited) client.Kill(entireProcessTree: true); } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            client.Dispose();
            _ = relay.DisposeAsync();
        }
    }

    /// <summary>
    /// Machine-scope policy written by an administrator. It must name this
    /// Windows user; a user-writable file cannot authorize an attach.
    /// </summary>
    static string PolicyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RelaxDesk", "rdp", "attach-policy.json");
    static string SizePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "rdp-attach-size.json");
    static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "rdp-attach.log");

    internal static bool Enabled()
    {
        try
        {
            if (!File.Exists(PolicyPath)) return false;
            using var document = JsonDocument.Parse(File.ReadAllBytes(PolicyPath), new JsonDocumentOptions { MaxDepth = 4 });
            if (!document.RootElement.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) return false;
            if (!document.RootElement.TryGetProperty("ownerSid", out var owner) || owner.GetString() is not { Length: > 0 } expected) return false;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return string.Equals(identity.User?.Value, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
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

    /// <summary>Attaches the current session when it is disconnected. Idempotent.</summary>
    internal static async Task<bool> EnsureAsync(CancellationToken ct)
    {
        var snapshot = WindowsSessionAccess.Read();
        if (snapshot.Denial is null) return true;
        if (snapshot.Denial != "session-not-active") return false;
        if (!Enabled() || snapshot.SessionId is not { } session || session == snapshot.ConsoleSessionId) return false;
        bool authorized;
        try { authorized = await SessionAgentClient.AuthorizeRdpAttach(session, ct); }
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
            if (current is { } existing)
            {
                if (existing.Alive && WindowsSessionAccess.Read().Denial is null) return true;
                existing.Dispose();
                current = null;
            }
            if (WindowsSessionAccess.Read().Denial is null) return true;
            if (Environment.TickCount64 < Volatile.Read(ref cooldownUntil))
            {
                Record("session_attach_cooldown");
                return false;
            }
            string? host = ResolveHostClient();
            int? port = WindowsSessionTable.ReadRdpListenerPort();
            if (host is null || port is not (> 0 and <= 65535))
            {
                Record("session_attach_unavailable host=" + (host ?? "missing"));
                return false;
            }
            var relay = LoopbackTcpRelay.Start(port.Value);
            Process? client = null;
            bool attached = false;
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
                Record($"session_attach_started session={session} rdp_port={port} client_pid={client.Id}");
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(25))
                {
                    ct.ThrowIfCancellationRequested();
                    if (client.HasExited) break;
                    var now = WindowsSessionAccess.Read();
                    if (now.Denial is null && now.SessionId == session)
                    {
                        current = new Attachment(relay, client);
                        attached = true;
                        Record($"session_attach_ready session={session} elapsed_ms={clock.ElapsedMilliseconds}");
                        return true;
                    }
                    await Task.Delay(400, ct);
                }
                Record($"session_attach_timeout session={session} denial={WindowsSessionAccess.Read().Denial}");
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
                    try { if (client is { HasExited: false }) client.Kill(entireProcessTree: true); } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    client?.Dispose();
                    await relay.DisposeAsync();
                    Volatile.Write(ref cooldownUntil, Environment.TickCount64 + 20000);
                }
            }
        }
        finally { gate.Release(); }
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
}

