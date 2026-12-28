using System.Text.Json;
using RelaxDesk.Core;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Host.Session;

// The UI bridge is local stdio only. Every action except STOP names the current
// session so delayed UI commands cannot affect a new connection.
internal sealed class ShellBridge : IDisposable
{
    internal readonly Core.Rendezvous.RelayControlClaims RelayClaims = new();
    private readonly CancellationTokenSource _stop;
    private readonly object _sync = new();
    private Session? _current;

    private Session? _pendingConsent;
    // The UI queues this before editing the trust file. Serializing it with
    // the commit point prevents a later confirmation from kicking another session.
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private bool _revocationOverflow;

    public bool IsDeviceRevoked(string fingerprint)
    {
        lock (_sync) return _revocationOverflow || _revoked.Contains(fingerprint);
    }

    public T? IfDeviceNotRevoked<T>(string fingerprint, Func<T?> action) where T : class
    {
        lock (_sync) return _revocationOverflow || _revoked.Contains(fingerprint) ? default : action();
    }
    public ShellBridge(CancellationTokenSource stop, bool readCommands = true)
    {
        _stop = stop;
        if (readCommands) _ = Task.Run(ReadCommands);
    }
    public static void Emit(string type, string? address = null, int port = 0, string[]? features = null, string? sessionId = null, bool fullControl = false, string? deviceFingerprint = null, string? requestId = null, string? desktopReason = null, string? serverFingerprint = null, bool passwordLogin = false, bool reconnectOnly = false, string? clientPlatform = null, string? fileName = null, long bytes = 0, long totalBytes = 0, double bytesPerSecond = 0, string? phase = null)
        => Console.WriteLine("RD_EVENT " + JsonSerializer.Serialize(new { type, address, port, features, sessionId, fullControl, deviceFingerprint, requestId, desktopReason, serverFingerprint, passwordLogin, reconnectOnly, clientPlatform, fileName, bytes, totalBytes, bytesPerSecond, phase, version = BuildIdentity.Version }));
    public Session Begin()
    {
        lock (_sync)
        {
            if (_current is not null) throw new InvalidOperationException("Session already active");
            return _current = new Session(this, _stop.Token);
        }
    }
    public Session? BeginPendingConsent()
    {
        lock (_sync)
        {
            if (_pendingConsent is not null || _current is not null) return null;
            return _pendingConsent = new Session(this, _stop.Token);
        }
    }

    public Session PromoteConsent(Session scope)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(scope, _pendingConsent) || _current is not null)
                throw new InvalidOperationException("Consent cannot be promoted.");
            _pendingConsent = null;
            return _current = scope;
        }
    }

    private async Task ReadCommands()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                string? line = await Console.In.ReadLineAsync(_stop.Token);
                if (line is null or "STOP")
                {
                    HostSessionLog.Write($"host_cancel source={(line is null ? "shell_stdin_eof" : "shell_stop_command")}");
                    _stop.Cancel();
                    return;
                }
                if (line.Length > 160) continue;
                string[] parts = line.Split(' ');
                if (parts[0] == "RELAY_BIND")
                {
                    RelayClaims.Register(parts);
                    continue;
                }
                if (parts.Length == 3 && parts[0] == "FILE_UPLOAD_CANCEL")
                {
                    lock (_sync)
                    {
                        var scope = _current?.Id == parts[1] ? _current : null;
                        scope?.TryCancelUpload(parts[2]);
                    }
                    continue;
                }
                if (parts.Length == 4 && parts[0] == "FILE_CONFLICT")
                {
                    lock (_sync)
                    {
                        var scope = _current?.Id == parts[1] ? _current : null;
                        if (scope is null) continue;
                        UploadConflictResolution resolution = parts[3] switch
                        {
                            "OVERWRITE" => UploadConflictResolution.Overwrite,
                            "RENAME" => UploadConflictResolution.Rename,
                            _ => UploadConflictResolution.Reject
                        };
                        scope.TryResolveUploadConflict(parts[2], resolution);
                    }
                    continue;
                }
                if (parts.Length != 2) continue;
                lock (_sync)
                {
                    if (parts[0] == "REVOKE" && DeviceTrustStore.IsFingerprint(parts[1]))
                    {
                        if (_revoked.Count >= 128) _revocationOverflow = true;
                        else _revoked.Add(parts[1]);
                        if (_current?.Device == parts[1])
                        {
                            HostSessionLog.Write("session_cancel source=device_revoked");
                            _current.Lifetime.Cancel();
                        }
                        continue;
                    }
                    var scope = _current?.Id == parts[1] ? _current : _pendingConsent;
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
                                if (parts[0] is "APPROVE_NEW" or "APPROVE_REMEMBER") _revoked.Remove(device);
                                else if (_revoked.Contains(device) || _revocationOverflow) decision = ConsentDecision.Deny;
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
    public void Dispose() { lock (_sync) { _current?.Dispose(); _pendingConsent?.Dispose(); } }

    internal sealed class Session : IDisposable
    {
        private readonly ShellBridge _owner;
        internal readonly ConsentRequest Consent = new();
        internal readonly CancellationTokenSource Lifetime;
        internal bool Requested;
        internal bool Remember;
        internal string? Device;
        internal Func<CancellationToken, Task<System.IO.Pipes.NamedPipeClientStream?>>? OpenRelayProxy;
        internal void BindRelay(string? association, System.Net.Sockets.TcpClient client)
        {
            if (association is not null)
                OpenRelayProxy = ct => _owner.RelayClaims.ClaimApproved(association, client, ct);
        }
        private readonly Dictionary<string, TaskCompletionSource<UploadConflictResolution>> _uploadConflicts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ClipboardPasteProgress> _activeUploads = new(StringComparer.Ordinal);
        private bool _disposed;
        private int _windowsDisconnected;
        internal bool WindowsDisconnected => Volatile.Read(ref _windowsDisconnected) != 0;
        internal void MarkWindowsDisconnected() => Volatile.Write(ref _windowsDisconnected, 1);
        private int _externalRdpTakeover;
        internal bool ExternalRdpTakeover => Volatile.Read(ref _externalRdpTakeover) != 0;
        internal void MarkExternalRdpTakeover() => Volatile.Write(ref _externalRdpTakeover, 1);
        public string Id => Consent.Id;
        public CancellationToken Token => Lifetime.Token;
        internal Session(ShellBridge owner, CancellationToken stop)
        { _owner = owner; Lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop); }
        internal bool BindTrustedDevice(string fingerprint)
        {
            lock (_owner._sync)
            {
                if (_disposed || Requested || _owner._revocationOverflow || _owner._revoked.Contains(fingerprint)) return false;
                Device = fingerprint;
                return true;
            }
        }
        public Task<ConsentDecision> Request(string endpoint, string[] features, bool fullControl, string? deviceFingerprint, CancellationToken cancellation, bool passwordLogin = false, bool reconnectOnly = false, string? clientPlatform = null)
        {
            lock (_owner._sync)
            {
                if (_disposed || Requested) throw new InvalidOperationException("Consent request is no longer available");
                Requested = true;
                Device = deviceFingerprint;
                Emit("approval-request", endpoint, features: features, sessionId: Id, fullControl: fullControl, deviceFingerprint: deviceFingerprint, passwordLogin: passwordLogin, reconnectOnly: reconnectOnly, clientPlatform: clientPlatform);
                HostSessionLog.Write("admission_step=approval-request-emitted");
                return Consent.Decision.WaitAsync(cancellation);
            }
        }
        public async Task<UploadConflictResolution> RequestUploadConflictAsync(string fileName, CancellationToken cancellation)
        {
            string requestId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<UploadConflictResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_owner._sync)
            {
                if (_disposed || _uploadConflicts.Count >= 16) return UploadConflictResolution.Reject;
                _uploadConflicts[requestId] = tcs;
                Emit("file-conflict", sessionId: Id, requestId: requestId, fileName: fileName);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            try { return await tcs.Task.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) { return UploadConflictResolution.Reject; }
            finally
            {
                lock (_owner._sync) _uploadConflicts.Remove(requestId);
            }
        }

        internal void TryResolveUploadConflict(string requestId, UploadConflictResolution resolution)
        {
            if (_uploadConflicts.Remove(requestId, out var tcs))
                tcs.TrySetResult(resolution);
        }

        public void TrackUploadProgress(ClipboardPasteProgress progress)
        {
            string requestId = Guid.NewGuid().ToString("N");
            lock (_owner._sync)
            {
                if (_disposed || _activeUploads.Count >= 8) return;
                _activeUploads[requestId] = progress;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    ClipboardPasteProgress.Snapshot? last = null;
                    while (!Lifetime.IsCancellationRequested)
                    {
                        var snapshot = progress.Current;
                        if (snapshot != last)
                        {
                            last = snapshot;
                            string phase = snapshot.State switch
                            {
                                ClipboardPasteProgress.Phase.Transferring when snapshot.Cancelling => "cancelling",
                                ClipboardPasteProgress.Phase.Transferring => "transferring",
                                ClipboardPasteProgress.Phase.Verifying => "verifying",
                                ClipboardPasteProgress.Phase.Ready => "ready",
                                ClipboardPasteProgress.Phase.Paused => "paused",
                                ClipboardPasteProgress.Phase.Cancelled => "cancelled",
                                _ => "failed"
                            };
                            Emit("file-upload-progress", sessionId: Id, requestId: requestId, fileName: progress.Name,
                                bytes: snapshot.Bytes, totalBytes: progress.TotalBytes, bytesPerSecond: snapshot.BytesPerSecond, phase: phase);
                            if (snapshot.State is ClipboardPasteProgress.Phase.Ready or ClipboardPasteProgress.Phase.Cancelled or ClipboardPasteProgress.Phase.Failed or ClipboardPasteProgress.Phase.Paused)
                                break;
                        }
                        await Task.Delay(120, Lifetime.Token);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    lock (_owner._sync) _activeUploads.Remove(requestId);
                }
            });
        }

        internal void TryCancelUpload(string requestId)
        {
            if (_activeUploads.TryGetValue(requestId, out var progress))
                progress.Cancel();
        }

        public void Dispose()
        {
            lock (_owner._sync)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var pending in _uploadConflicts.Values)
                    pending.TrySetResult(UploadConflictResolution.Reject);
                _uploadConflicts.Clear();
                foreach (var upload in _activeUploads.Values)
                    upload.Cancel();
                _activeUploads.Clear();
                if (ReferenceEquals(_owner._current, this)) _owner._current = null;
                if (ReferenceEquals(_owner._pendingConsent, this)) _owner._pendingConsent = null;
                Consent.Dispose(); Lifetime.Cancel(); Lifetime.Dispose();
            }
        }
    }
}
