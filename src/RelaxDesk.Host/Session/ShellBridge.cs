using System.Text.Json;
using RelaxDesk.Core;
namespace RelaxDesk.Host;

// The UI bridge is local stdio only. Every action except STOP names the current
// session so delayed UI commands cannot affect a new connection.
internal sealed class ShellBridge : IDisposable
{
    readonly CancellationTokenSource stop;
    readonly object sync = new();
    Session? current;
    Session? pendingConsent;
    // The UI queues this before editing the trust file. Serializing it with
    // the commit point prevents a later confirmation from kicking another session.
    readonly HashSet<string> revoked = new(StringComparer.Ordinal);
    bool revocationOverflow;

    public bool IsDeviceRevoked(string fingerprint)
    {
        lock (sync) return revocationOverflow || revoked.Contains(fingerprint);
    }

    public T? IfDeviceNotRevoked<T>(string fingerprint, Func<T?> action) where T : class
    {
        lock (sync) return revocationOverflow || revoked.Contains(fingerprint) ? default : action();
    }
    public ShellBridge(CancellationTokenSource stop, bool readCommands = true)
    {
        this.stop = stop;
        if (readCommands) _ = Task.Run(ReadCommands);
    }
    public static void Emit(string type, string? address = null, int port = 0, string[]? features = null, string? sessionId = null, bool fullControl = false, string? deviceFingerprint = null, string? requestId = null, string? desktopReason = null, string? serverFingerprint = null, bool passwordLogin = false, bool reconnectOnly = false, string? clientPlatform = null)
        => Console.WriteLine("RD_EVENT " + JsonSerializer.Serialize(new { type, address, port, features, sessionId, fullControl, deviceFingerprint, requestId, desktopReason, serverFingerprint, passwordLogin, reconnectOnly, clientPlatform, version = BuildIdentity.Version }));
    public Session Begin()
    {
        lock (sync)
        {
            if (current is not null) throw new InvalidOperationException("Session already active");
            return current = new Session(this, stop.Token);
        }
    }
    public Session? BeginPendingConsent()
    {
        lock (sync)
        {
            if (pendingConsent is not null || current is not null) return null;
            return pendingConsent = new Session(this, stop.Token);
        }
    }

    public Session PromoteConsent(Session scope)
    {
        lock (sync)
        {
            if (!ReferenceEquals(scope, pendingConsent) || current is not null)
                throw new InvalidOperationException("Consent cannot be promoted.");
            pendingConsent = null;
            return current = scope;
        }
    }
    async Task ReadCommands()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                string? line = await Console.In.ReadLineAsync(stop.Token);
                if (line is null or "STOP")
                {
                    HostSessionLog.Write($"host_cancel source={(line is null ? "shell_stdin_eof" : "shell_stop_command")}");
                    stop.Cancel();
                    return;
                }
                if (line.Length > 96) continue;
                string[] parts = line.Split(' ');
                if (parts.Length != 2) continue;
                lock (sync)
                {
                    if (parts[0] == "REVOKE" && RelaxDesk.Windows.DeviceTrustStore.IsFingerprint(parts[1]))
                    {
                        if (revoked.Count >= 128) revocationOverflow = true;
                        else revoked.Add(parts[1]);
                        if (current?.Device == parts[1])
                        {
                            HostSessionLog.Write("session_cancel source=device_revoked");
                            current.Lifetime.Cancel();
                        }
                        continue;
                    }
                    var scope = current?.Id == parts[1] ? current : pendingConsent;
                    if (scope is null || parts[1] != scope.Id) continue;
                    switch (parts[0])
                    {
                        case "DISCONNECT":
                            HostSessionLog.Write("session_cancel source=shell_disconnect");
                            scope.Lifetime.Cancel();
                            break;
                        case "WINDOWS_SESSION_DISCONNECTED":
                            scope.MarkWindowsDisconnected();
                            HostSessionLog.Write("session_cancel source=shell_windows_session_disconnected");
                            scope.Lifetime.Cancel();
                            break;
                        case "EXTERNAL_RDP_TAKEOVER":
                            scope.MarkExternalRdpTakeover();
                            HostSessionLog.Write("session_cancel source=shell_external_rdp_takeover");
                            scope.Lifetime.Cancel();
                            break;
                        default:
                            if (!scope.Requested || scope.Consent.Decision.IsCompleted) break;
                            ConsentDecision? decision = parts[0] switch { "APPROVE" or "APPROVE_NEW" or "APPROVE_REMEMBER"=>ConsentDecision.Allow,"DENY"=>ConsentDecision.Deny,_=>null };
                            if (!decision.HasValue) break;
                            if (decision == ConsentDecision.Allow && scope.Device is { } device)
                            {
                                if (parts[0] is "APPROVE_NEW" or "APPROVE_REMEMBER") revoked.Remove(device);
                                else if (revoked.Contains(device) || revocationOverflow) decision = ConsentDecision.Deny;
                            }
                            scope.Remember = decision == ConsentDecision.Allow && parts[0] == "APPROVE_REMEMBER";
                            scope.Consent.TryDecide(parts[1], decision.Value);
                            break;
                    }
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
    }
    public void Dispose() { lock (sync) { current?.Dispose(); pendingConsent?.Dispose(); } }

    internal sealed class Session : IDisposable
    {
        readonly ShellBridge owner;
        internal readonly ConsentRequest Consent = new();
        internal readonly CancellationTokenSource Lifetime;
        internal bool Requested;
        internal bool Remember;
        internal string? Device;
        bool disposed;
        int windowsDisconnected;
        internal bool WindowsDisconnected => Volatile.Read(ref windowsDisconnected) != 0;
        internal void MarkWindowsDisconnected() => Volatile.Write(ref windowsDisconnected, 1);
        int externalRdpTakeover;
        internal bool ExternalRdpTakeover => Volatile.Read(ref externalRdpTakeover) != 0;
        internal void MarkExternalRdpTakeover() => Volatile.Write(ref externalRdpTakeover, 1);
        public string Id => Consent.Id;
        public CancellationToken Token => Lifetime.Token;
        internal Session(ShellBridge owner, CancellationToken stop)
        { this.owner = owner; Lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop); }
        internal bool BindTrustedDevice(string fingerprint)
        {
            lock (owner.sync)
            {
                if (disposed || Requested || owner.revocationOverflow || owner.revoked.Contains(fingerprint)) return false;
                Device = fingerprint;
                return true;
            }
        }
        public Task<ConsentDecision> Request(string endpoint, string[] features, bool fullControl, string? deviceFingerprint, CancellationToken cancellation, bool passwordLogin = false, bool reconnectOnly = false, string? clientPlatform = null)
        {
            lock (owner.sync)
            {
                if (disposed || Requested) throw new InvalidOperationException("Consent request is no longer available");
                Requested = true;
                Device = deviceFingerprint;
                Emit("approval-request", endpoint, features: features, sessionId: Id, fullControl: fullControl, deviceFingerprint: deviceFingerprint, passwordLogin: passwordLogin, reconnectOnly: reconnectOnly, clientPlatform: clientPlatform);
                HostSessionLog.Write("admission_step=approval-request-emitted");
                return Consent.Decision.WaitAsync(cancellation);
            }
        }
        public void Dispose()
        {
            lock (owner.sync)
            {
                if (disposed) return;
                disposed = true;
                if (ReferenceEquals(owner.current, this)) owner.current = null;
                if (ReferenceEquals(owner.pendingConsent, this)) owner.pendingConsent = null;
                Consent.Dispose(); Lifetime.Cancel(); Lifetime.Dispose();
            }
        }
    }
}
