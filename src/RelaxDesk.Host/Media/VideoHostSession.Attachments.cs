using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Host.Verification;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private sealed partial class SessionRunner
    {
        private async Task<IncomingConnection?> PrepareDirectControlAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_attach!.Token, _session!.Token);
            var select = await Wire.Read(control, deadline.Token, 2048);
            if (select.Width is < 0 or > 1 || select != new Packet(DirectControlMigration.SelectKind, Width: select.Width))
                throw new AuthenticationException("Invalid direct control selection");
            if (select.Width == 0) return null;

            deadline.CancelAfter(DirectControlMigration.PrepareLimit + TimeSpan.FromSeconds(1));
            var ticket = new SessionTicket(DateTimeOffset.UtcNow + DirectControlMigration.PrepareLimit);
            using var slot = attachments?.Register(DirectControlMigration.BindKind, ticket);
            await Wire.Write(control, new(DirectControlMigration.TicketKind, 1, Text: ticket.Value), deadline.Token);
            var binding = BindAsync();
            bool attached = false;
            try
            {
                var prepared = await Wire.Read(control, deadline.Token, 2048);
                if (prepared.Width is < 0 or > 1 || prepared != new Packet(DirectControlMigration.PreparedKind, Width: prepared.Width))
                    throw new AuthenticationException("Invalid direct control preparation result");
                if (prepared.Width == 0) return null;
                var incoming = await binding;
                slot?.Detach();
                attached = true;
                return incoming;
            }
            finally
            {
                if (!attached)
                {
                    await deadline.CancelAsync();
                    try { (await binding).Dispose(); }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    catch (Exception error) when (ConnectionRecovery.IsTransient(error)) { }
                }
            }

            async Task<IncomingConnection> BindAsync()
            {
                var incoming = await Attach(slot, 2048, deadline.Token);
                try
                {
                    if (!DirectControlMigration.IsTicket(incoming.First, DirectControlMigration.BindKind) ||
                        !ticket.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("Direct control attachment binding rejected");
                    if (_synthetic && Environment.GetEnvironmentVariable("RELAXDESK_TEST_DROP_DIRECT_CONTROL_BIND") == "1")
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                        throw new IOException("Synthetic direct control channel closed before acknowledgement");
                    }
                    await Wire.Write(incoming.Stream, new(DirectControlMigration.BoundKind, 1), deadline.Token);
                    return incoming;
                }
                catch { incoming.Dispose(); throw; }
            }
        }

        private async Task RunAudioWorkerAsync()
        {
            Stream? current = _audioTraffic;
            OpusAudioDatagrams? path = _audioDatagrams;
            long offerSequence = 0;
            int upgrades = 0, reliableFailures = 0;
            using var fixtureLifetime = CancellationTokenSource.CreateLinkedTokenSource(_audioLifetime!.Token);
            Task fixtureCut = _audioRecovery && _audioCutFile is not null && _audioConnection?.Socket is { } socket
                ? CutFixtureAudioAsync(socket, _audioCutFile, fixtureLifetime.Token) : Task.CompletedTask;
            try
            {
                while (current is not null && _gate.Allows(SessionCapabilities.SystemAudio))
                {
                    await using var sound = new AudioStreamSession(current, true,
                        () => _synthetic ? new TestAudioEndpoint(backend == "test-audio-failure") : new WindowsAudio(true),
                        _audioLifetime.Token, HostSessionLog.Write,
                        frameDiagnostic: DiagnosticLogSetting.Host.Detailed
                            ? line => HostSessionLog.WriteSample($"{line} session_id={_diagnosticSessionId}") : null,
                        opusBitrate: SystemAudioFormat.ParseBitrate(_opusFormat), datagrams: path)
                    {
                        Bandwidth = _bandwidth,
                        SuppressCapture = () => hello.ClientPlatform == "Android" && Volatile.Read(ref _videoPauseRevision) < 0
                    };
                    Volatile.Write(ref _activeAudio, sound);
                    if (path is null && _offerAudioDatagrams)
                    {
                        using var upgradeLifetime = CancellationTokenSource.CreateLinkedTokenSource(_audioLifetime.Token);
                        var upgrading = TryUpgradeAsync(upgradeLifetime.Token);
                        if (await Task.WhenAny(sound.Completion, upgrading) == sound.Completion)
                            await upgradeLifetime.CancelAsync();
                        var upgrade = await upgrading;
                        if (upgrade.Stream is not null)
                        {
                            current = upgrade.Stream;
                            path = upgrade.Path;
                            reliableFailures = 0;
                            continue;
                        }
                    }
                    else await sound.Completion;

                    if (!_audioRecovery || !sound.TransportInterrupted || _audioLifetime.IsCancellationRequested ||
                        !_gate.Allows(SessionCapabilities.SystemAudio) || path is null && ++reliableFailures > 2) break;
                    (current, path) = await AttachAudioAsync(upgrade: false, _audioLifetime.Token);
                }
            }
            catch (Exception e) { HostSessionLog.Write($"audio_disabled stage=worker error_type={e.GetType().Name}"); }
            finally
            {
                await fixtureLifetime.CancelAsync();
                try { await fixtureCut; }
                catch (OperationCanceledException) when (fixtureLifetime.IsCancellationRequested) { }
                catch (SocketException error) { HostSessionLog.Write($"test_audio_cut_failed error_type={error.GetType().Name}"); }
                Volatile.Write(ref _activeAudio, null);
                _gate.RevokeFeature(SessionCapabilities.SystemAudio);
                current?.Dispose();
                if (!_session!.IsCancellationRequested)
                    try { await WriteControlAsync(new("component-unavailable-v5", Features: [SessionCapabilities.SystemAudio])); }
                    catch (Exception e) { HostSessionLog.Write($"audio_notification_failed error_type={e.GetType().Name}"); }
            }

            async Task<(Stream? Stream, OpusAudioDatagrams? Path)> TryUpgradeAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested && _gate.Allows(SessionCapabilities.SystemAudio))
                {
                    try
                    {
                        await Task.Delay(AudioRecoveryProtocol.UpgradeDelay(upgrades), ct);
                        var recovered = Volatile.Read(ref _activeRecovered);
                        if (recovered?.RelayRate > 0 || _audioDatagrams is null && recovered is null) continue;
                        upgrades++;
                        return await AttachAudioAsync(upgrade: true, ct, recovered);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException)
                    {
                        HostSessionLog.Write($"audio_datagram_probe_failed error_type={error.GetType().Name}");
                    }
                }
                return default;
            }

            async Task<(Stream Stream, OpusAudioDatagrams? Path)> AttachAudioAsync(bool upgrade, CancellationToken ct, RecoveredPath? recovered = null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(AudioRecoveryProtocol.AttachTimeout);
                var ticket = new SessionTicket(DateTimeOffset.UtcNow + AudioRecoveryProtocol.AttachTimeout);
                OpusAudioDatagrams? next = !upgrade ? null : recovered is not null &&
                    OpusAudioDatagrams.CanCarry(recovered.Budget, SystemAudioFormat.ParseBitrate(_opusFormat))
                    ? new(AudioCarrier(recovered.Datagrams), recovered.Budget, ticket.Value)
                    : _audioDatagrams?.CreateGeneration(ticket.Value);
                if (upgrade && next is null) throw new IOException("No negotiated audio datagram carrier");
                int carrier = !upgrade ? 0 : recovered is not null &&
                    OpusAudioDatagrams.CanCarry(recovered.Budget, SystemAudioFormat.ParseBitrate(_opusFormat)) ? 2 : 1;
                long sequence = ++offerSequence;
                using var slot = attachments?.Register(AudioRecoveryProtocol.BindKind, ticket);
                await WriteControlAsync(new(AudioRecoveryProtocol.OfferKind, sequence, Width: carrier, Text: ticket.Value));
                var incoming = await Attach(slot, 2048, deadline.Token);
                try
                {
                    if (!AudioRecoveryProtocol.IsBinding(incoming.First, sequence) ||
                        !_gate.Allows(SessionCapabilities.SystemAudio) || !ticket.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("Audio recovery binding rejected");
                    if (next is not null)
                    {
                        for (int i = 1; i <= AudioRecoveryProtocol.ProbeCount; i++)
                        {
                            using var probe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                            probe.CancelAfter(AudioRecoveryProtocol.ProbeTimeout);
                            await next.SendProbe(i, probe.Token);
                            if (await Wire.Read(incoming.Stream, probe.Token, 2048) != new Packet(AudioRecoveryProtocol.ProbeAckKind, i))
                                throw new AuthenticationException("Audio datagram probe rejected");
                            if (i != AudioRecoveryProtocol.ProbeCount)
                                await Task.Delay(AudioRecoveryProtocol.ProbeInterval, deadline.Token);
                        }
                    }
                    await Wire.Write(incoming.Stream, new(AudioRecoveryProtocol.ApprovedKind, sequence), deadline.Token);
                    slot?.Detach();
                    return (new TrafficAccountingStream(incoming.Stream, sharedCounters: _audioCounters), next);
                }
                catch
                {
                    if (slot is null) incoming.Dispose();
                    throw;
                }
            }
        }

        private static async Task CutFixtureAudioAsync(TcpClient socket, string marker, CancellationToken ct)
        {
            while (!File.Exists(marker)) await Task.Delay(100, ct);
            socket.Client.Shutdown(SocketShutdown.Both);
            HostSessionLog.Write("test_audio_transport_cut");
        }

        private async Task RunSendToAsync(CancellationToken ct)
        {
            var id = Guid.NewGuid();
            void Notify(string kind) => ShellBridge.Emit(kind, sessionId: shellSession!.Id, requestId: id.ToString("N"));
            void RequireGrant()
            {
                ct.ThrowIfCancellationRequested();
                if (!_gate.Allows(SessionCapabilities.FileTransfer) || !_gate.Allows(SessionCapabilities.ClipboardFiles))
                    throw new UnauthorizedAccessException();
            }
            try
            {
                await ExplorerSendTo.Listen(id, () => Notify("send-to-ready"), async paths =>
                {
                    RequireGrant();
                    string offer = _clipboardSources!.SendTo(paths);
                    RequireGrant();
                    await WriteControlAsync(new(SendToProtocol.OfferKind, paths.Length, Text: offer));
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                HostSessionLog.Write($"send_to_unavailable error_type={error.GetType().Name}");
            }
            finally { Notify("send-to-ended"); }
        }

        private async Task RunFileWorkerAsync()
        {
            var current = _dataTraffic!;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_fileSession!.Token);
            var sendTo = _sendTo ? RunSendToAsync(lifetime.Token) : Task.CompletedTask;
            IncomingConnection? recovered = null;
            try
            {
                var server = _remoteFiles is not null
                    ? new FileTransferServer(null, _gate, fileSources: _clipboardSources)
                    : new FileTransferServer(_fileRoot, _gate, _resumeFiles ? fileResumes : null,
                        () => !stop.IsCancellationRequested, token => _clipboardReady.Task.WaitAsync(token), _clipboardSources,
                        resumeOwner: deviceFingerprint, clipboardDownloads: _clipboardDownloads, transferBrowse: _transferBrowse,
                        downloadResumed: (offset, length) => HostSessionLog.Write($"clipboard_download_resume offset={offset} length={length}"),
                        durableUploads: _durableUploads, bandwidth: _durableUploads ? _bandwidth : null,
                        resolveUploadConflict: shellSession is null ? null : (fileName, ct) => shellSession.RequestUploadConflictAsync(fileName, ct),
                        uploadCompleted: shellSession is null ? null : fileName => ShellBridge.Emit("file-received", sessionId: shellSession.Id, fileName: fileName),
                        uploadStarted: shellSession is null ? null : progress => shellSession.TrackUploadProgress(progress));
                try { await server.Run(current, _fileSession!.Token); }
                catch (Exception error) when (_fileRecovery && FileTransferServer.IsTransportInterrupted(error) &&
                    !_fileSession!.IsCancellationRequested && _gate.Allows(SessionCapabilities.FileTransfer))
                {
                    current.Dispose();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_fileSession!.Token);
                    deadline.CancelAfter(FileRecoveryProtocol.AttachTimeout);
                    var recoveryTicket = new SessionTicket(DateTimeOffset.UtcNow + FileRecoveryProtocol.AttachTimeout);
                    using (var slot = attachments?.Register(FileRecoveryProtocol.BindKind, recoveryTicket))
                    {
                        await WriteControlAsync(new(FileRecoveryProtocol.OfferKind, 1, Text: recoveryTicket.Value));
                        recovered = await Attach(slot, 2048, deadline.Token);
                        if (!FileRecoveryProtocol.IsBinding(recovered.First) || !_gate.Allows(SessionCapabilities.FileTransfer) ||
                            !recoveryTicket.Consume(recovered.First.Text, DateTimeOffset.UtcNow))
                            throw new AuthenticationException("File recovery binding rejected");
                        await Wire.Write(recovered.Stream, new(FileRecoveryProtocol.ApprovedKind, 1), deadline.Token);
                        slot?.Detach();
                    }
                    current = new TrafficAccountingStream(recovered.Stream, sharedCounters: _fileCounters);
                    await server.Run(current, _fileSession.Token);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or AuthenticationException or
                InvalidDataException or OperationCanceledException or SocketException or System.Text.Json.JsonException)
            {
                _gate.RevokeFeature(SessionCapabilities.FileTransfer);
                if (!_session!.IsCancellationRequested)
                {
                    HostSessionLog.Write($"file_transfer_disabled stage=data-worker error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    try { await WriteControlAsync(new("component-unavailable-v5", Features: [SessionCapabilities.FileTransfer], Text: error is IOException ? "transport" : null)); }
                    catch (Exception) when (_session.IsCancellationRequested) { }
                }
            }
            finally
            {
                lifetime.Cancel();
                await sendTo;
                current.Dispose();
                recovered?.Dispose();
                if (fileResumes is not null && stop.IsCancellationRequested) await fileResumes.Clear();
            }
        }

        private IContentClipboard CreateRichClipboard()
        {
            try
            {
                IContentClipboard provider = _synthetic
                    ? new TestContentClipboard(backend == "test-clipboard-rich-failure", _fileRoot, backend == "test-clipboard-files")
                    : new WindowsTextClipboard(_fileRoot, fileSources: _clipboardSources, remoteFilePull: _remoteFiles);
                _clipboardReady.TrySetResult(provider as IFileClipboardPublisher);
                return provider;
            }
            catch { _clipboardReady.TrySetResult(null); throw; }
        }

        private async Task<Stream?> ReattachClipboardAsync(CancellationToken ct)
        {
            if (!ClipboardFormats.Granted(_gate).Any) return null;
            long attempt = checked(++_clipboardAttempt);
            var freshTicket = new SessionTicket(DateTimeOffset.UtcNow + ClipboardRecoveryProtocol.AttachTimeout);
            using var slot = (attachments ?? _displayRouter)!.Register(ClipboardRecoveryProtocol.BindKind, freshTicket);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ClipboardRecoveryProtocol.AttachTimeout);
            await WriteControlAsync(new(ClipboardRecoveryProtocol.OfferKind, attempt, Text: freshTicket.Value));
            var incoming = await slot.Read(deadline.Token);
            if (!ClipboardRecoveryProtocol.IsBinding(incoming.First, attempt) ||
                !freshTicket.Consume(incoming.First.Text, DateTimeOffset.UtcNow) || !ClipboardFormats.Granted(_gate).Any)
                throw new AuthenticationException("Clipboard recovery binding rejected");
            await Wire.Write(incoming.Stream, new(ClipboardRecoveryProtocol.ApprovedKind, attempt), deadline.Token);
            slot.Detach(); // The authenticated stream now owns the accepted socket.
            return new TrafficAccountingStream(incoming.Stream, sharedCounters: _clipboardCounters);
        }

        private async Task RouteFixtureDisplayAsync()
        {
            try
            {
                while (!_session!.IsCancellationRequested)
                {
                    var incoming = await Attach(null, 1024, _session.Token);
                    if (!IsLoopback(incoming.Socket?.Client.RemoteEndPoint) || !_displayRouter!.Route(incoming))
                        incoming.Dispose();
                }
            }
            catch (Exception error) when (_session!.IsCancellationRequested &&
                error is IOException or SocketException or OperationCanceledException) { }
        }

        private async Task RouteFixtureMicrophoneAsync()
        {
            try
            {
                while (!_session!.IsCancellationRequested)
                {
                    var incoming = await listener.AcceptTcpClientAsync(_session.Token);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    bool routed = false;
                    try
                    {
                        if (!IsLoopback(incoming.Client.RemoteEndPoint)) continue;
                        incoming.NoDelay = true;
                        routed = await _fixtureMicrophoneRouter!.RouteStream(incoming.GetStream(), MicrophoneAttachment.BindKind,
                            _certificate, deadline.Token);
                    }
                    catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException) { }
                    finally { if (!routed) incoming.Dispose(); }
                }
            }
            catch (OperationCanceledException) when (_session!.IsCancellationRequested) { }
        }

        private async Task RunMicrophoneAsync(long request, CancellationToken lifetime)
        {
            string status = "stopped";
            try
            {
                if (_microphoneDriverAvailable)
                {
                    var scope = CurrentMicrophoneTarget();
                    if (scope is null || !await microphoneDriver!.IsTrusted() ||
                        scope != CurrentMicrophoneTarget())
                        status = "denied";
                    else if (_microphoneAdmission.Offer(scope, hostApproved: true, viewerStarted: true) is { } grant)
                        await HostMicrophoneAttachment.RunToDriver(attachments!, _microphoneAdmission, grant,
                            CurrentMicrophoneTarget, (ticket, _) => WriteControlAsync(new(MicrophoneControl.Offer, request, Text: ticket)),
                            microphoneDriver, lifetime);
                    else status = "busy";
                }
                else
                {
                    var offer = _microphoneAdmission.Offer(_fixtureMicrophoneTarget!, hostApproved: true, viewerStarted: true)!;
                    bool heard = false;
                    await HostMicrophoneAttachment.Run(_fixtureMicrophoneRouter!, _microphoneAdmission, offer,
                        () => _fixtureMicrophoneTarget,
                        (ticket, _) => WriteControlAsync(new(MicrophoneControl.Offer, request, Text: ticket)),
                        async (stream, authorized, ct) =>
                        {
                            using var traffic = new TrafficAccountingStream(stream, leaveOpen: true);
                            try { await MicrophoneReceiveWorker.Run(traffic, ObserveSamples, authorized, ct); }
                            finally { Interlocked.Add(ref _microphoneReceivedBytes, traffic.ReadBytes); }

                            void ObserveSamples(ReadOnlySpan<short> samples)
                            {
                                if (!heard && samples.ContainsAnyExcept((short)0))
                                {
                                    heard = true;
                                    HostSessionLog.Write("test_microphone_signal_received");
                                }
                            }
                        }, lifetime);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (UnauthorizedAccessException) { status = "denied"; }
            catch (Exception error) when (error is IOException or AuthenticationException or InvalidDataException or
                OperationCanceledException or TimeoutException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or System.ComponentModel.Win32Exception)
            {
                status = error is TimeoutException ? "timed-out" : _microphoneDriverAvailable ? "driver-failed" : "unavailable";
                HostSessionLog.Write($"microphone_failed type={error.GetType().Name}");
            }
            if (!_session!.IsCancellationRequested)
                await WriteControlAsync(new(MicrophoneControl.Status, request, Text: status));
        }

        private async Task RequestIndependentDisplayAsync(Packet packet)
        {
            var id = packet.DisplayId;
            if (id is not { Length: > 0 and <= 32 } || packet.Sequence <= _lastDisplayRequest ||
                packet.DisplayGeneration is < 1 or > 1_000_000 ||
                packet != new Packet(DisplayVideoChannel.RequestKind, packet.Sequence, DisplayId: id,
                    DisplayGeneration: packet.DisplayGeneration))
                throw new InvalidDataException("Invalid independent display video request");
            _lastDisplayRequest = packet.Sequence;
            foreach (string completed in _displayWorkers.Where(static entry => entry.Value.IsCompletedSuccessfully)
                .Select(static entry => entry.Key).ToArray())
            {
                _displayWorkers.Remove(completed);
                _independentVideoPause.TryRemove(completed, out _);
            }

            var layout = _displays?.Switch.Snapshot;
            var originalSelection = _displays?.Active;
            var settings = _video?.Current ?? _videoPolicy.Apply(VideoSettingsProtocol.Default).Settings;
            int? maximumHeight = settings.MaximumHeight;
            var region = layout is null ? null : DisplayWindowLayout.CalculateIndependent(layout, maximumHeight)
                .FirstOrDefault(item => item.DisplayId == id);
            if (_displayRouter is null || (!_fixtureDisplays && originalSelection is null) || elevated is not null ||
                (_videoPolicy.MaximumBitrate is not null && !_sharedVideoBudget) || layout is null ||
                (!_independentOnly && layout.Selected != "all") || region is null ||
                packet.DisplayGeneration != layout.Generation || !_displays!.Switch.Ready || _desktopPause.IsPaused ||
                _displayWorkers.Count >= MaximumIndependentDisplays || _displayWorkers.ContainsKey(id))
            {
                await WriteControlAsync(new(DisplayVideoChannel.UnavailableKind, packet.Sequence, DisplayId: id,
                    DisplayGeneration: packet.DisplayGeneration));
                return;
            }
            var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(5));
            var slot = _displayRouter.RegisterDisplayVideo(ticket, layout, id);
            try
            {
                await WriteControlAsync(new(DisplayVideoChannel.OfferKind, packet.Sequence,
                    Width: region.VideoRegion.Width, Height: region.VideoRegion.Height, Text: ticket.Value,
                    DisplayId: id, DisplayGeneration: layout.Generation));
                _displayWorkers[id] = Task.Run(() => RunIndependentDisplayAsync(slot, layout, originalSelection, settings, maximumHeight, region, id));
            }
            catch { slot.Dispose(); throw; }
        }

        private async Task RunIndependentDisplayAsync(
            AttachmentRouter.Slot slot,
            DisplaySessionInfo layout,
            WindowsDisplaySelection? originalSelection,
            VideoSettings settings,
            int? maximumHeight,
            DisplayWindowRegion region,
            string id)
        {
            PipelineMetrics? metrics = null;
            long previousSendStarted = 0;
            using (slot)
            try
            {
                using var attachLimit = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
                attachLimit.CancelAfter(TimeSpan.FromSeconds(5));
                var connection = await slot.Read(attachLimit.Token);
                if (!IsCurrent()) return;
                using var scope = new DisplayVideoSession(layout, maximumHeight);
                using var stream = await scope.Open(connection.Stream, id, attachLimit.Token);
                if (_fixtureDisplays || DiagnosticLogSetting.Host.Detailed) metrics = new();
                using var streamStop = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
                using var frameWait = new VideoFrameWait(streamStop.Token);
                var peer = WatchDisplayPeerAsync(connection.Stream, streamStop);
                int gopSeconds = settings.GopSeconds(hello.VideoProfile?.GopSeconds ?? 0);
                var rateControl = hello.VideoProfile?.RateControl ?? VideoRateControlPreference.Auto;
                int qualityQp = hello.VideoProfile?.QualityQp ?? 0;
                try
                {
                    if (_fixtureDisplays)
                    {
                        await RunFixtureIndependentDisplayAsync(stream, layout, settings, region, id, gopSeconds, rateControl, qualityQp,
                            frameWait, streamStop.Token, IsCurrent, RecordSent);
                        return;
                    }
                    var selected = originalSelection!.Select(id);
                    WindowsSessionAccess.EnsureAllowed();
                    using var capture = CreateCapture(backend, selected);
                    int fps = settings.FramesPerSecond;
                    using var encoder = new DisplayCaptureEncoder(capture, region,
                        hardware: !_videoPolicy.ForceSoftwareEncoder && hello.VideoProfile?.Encoder != VideoEncoderPreference.SoftwareOnly &&
                            capture is DxgiCaptureBackend, fps, settings.Bitrate, settings.Generation, gopSeconds,
                        diagnostic: message => HostSessionLog.Write($"{message} display={id} video_generation={settings.Generation}"),
                        rateControl: rateControl, qualityQp: qualityQp,
                        qsvIntraRefresh: gopSeconds >= 30 && hello.VideoProfile?.QsvIntraRefresh == true);
                    int effectiveFps = encoder.EffectiveFramesPerSecond;
                    long lastFrameRevision = 0;
                    while (!streamStop.IsCancellationRequested && IsCurrent())
                    {
                        long revision = _independentVideoPause.GetValueOrDefault(id);
                        if (revision < 0)
                        {
                            if (frameWait.WaitForCancellation(TimeSpan.FromMilliseconds(10))) break;
                            continue;
                        }
                        long began = Stopwatch.GetTimestamp();
                        WindowsSessionAccess.EnsureAllowed();
                        var frame = encoder.Read(forceKeyFrame: revision != lastFrameRevision);
                        if (frame is not null && (revision == lastFrameRevision || frame.KeyFrame) &&
                            revision == _independentVideoPause.GetValueOrDefault(id) && !streamStop.IsCancellationRequested && IsCurrent())
                        {
                            using var writeLimit = CancellationTokenSource.CreateLinkedTokenSource(streamStop.Token);
                            writeLimit.CancelAfter(TimeSpan.FromSeconds(2));
                            long sendStarted = Stopwatch.GetTimestamp();
                            stream.Channel.Write(frame, writeLimit.Token).GetAwaiter().GetResult();
                            RecordSent(frame, sendStarted);
                            lastFrameRevision = revision;
                            _independentInputTargets[id] = (layout.Generation, selected);
                        }
                        if (effectiveFps != encoder.EffectiveFramesPerSecond)
                        {
                            effectiveFps = encoder.EffectiveFramesPerSecond;
                            HostSessionLog.WriteSample($"display_software_encode_pacing display={id} video_generation={settings.Generation} fps_limit={effectiveFps}");
                        }
                        var wait = TimeSpan.FromSeconds(1d / effectiveFps) - Stopwatch.GetElapsedTime(began);
                        if (wait > TimeSpan.Zero && frameWait.WaitForCancellation(wait)) break;
                    }
                }
                finally
                {
                    await streamStop.CancelAsync();
                    await peer;
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or
                InvalidDataException or ExternalException or ArgumentException)
            {
                HostSessionLog.Write($"display_media_ended type={error.GetType().Name}");
            }
            finally
            {
                lock (_independentInputSync)
                    if (_independentInputTargets.TryRemove(id, out _) && _independentOnly)
                        _inputDesktop?.ReleaseAll();
                if (metrics is not null)
                {
                    var snapshot = metrics.Snapshot(0, 0);
                    var rate = PipelineRate.Between(null, snapshot);
                    var timing = string.Join(' ', snapshot.Stages.Select(stage => FormattableString.Invariant(
                        $"{stage.Name}_samples={stage.Samples} {stage.Name}_p50_ms={stage.P50Milliseconds:F2} {stage.Name}_p95_ms={stage.P95Milliseconds:F2}")));
                    string report = FormattableString.Invariant(
                        $"display_media_metrics display={id} display_generation={layout.Generation} video_generation={settings.Generation} frames={snapshot.Frames} application_bytes={snapshot.ApplicationBytes} elapsed_s={snapshot.ElapsedSeconds:F3} fps={rate.FramesPerSecond:F2} application_mbps={rate.ApplicationMegabitsPerSecond:F3}");
                    if (_fixtureDisplays) HostSessionLog.Write(report + " " + timing);
                    else HostSessionLog.WriteSample(report + " " + timing);
                }
            }

            void RecordSent(MediaFrame frame, long sendStarted)
            {
                if (metrics is null) return;
                if (!_fixtureDisplays) metrics.Add("capture", frame.CaptureMicroseconds / 1000d);
                metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
                metrics.Add("send", Stopwatch.GetElapsedTime(sendStarted).TotalMilliseconds);
                if (previousSendStarted != 0)
                    metrics.Add("send_interval", Stopwatch.GetElapsedTime(previousSendStarted, sendStarted).TotalMilliseconds);
                previousSendStarted = sendStarted;
                metrics.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
            }

            bool IsCurrent()
            {
                if (_desktopPause.IsPaused || !_displays!.Switch.Ready || _displays.Switch.Generation != layout.Generation ||
                    (_video is not null && _video.Current.Generation != settings.Generation))
                    return false;
                if (_fixtureDisplays) return true;
                if (_originalDesktop is null) return false;
                var desktop = WindowsSessionAccess.Read();
                return desktop.Denial is null && desktop.SessionChangeFrom(_originalDesktop) is null;
            }
        }

        private async Task RunFixtureIndependentDisplayAsync(
            DisplayVideoSession.Attachment stream,
            DisplaySessionInfo layout,
            VideoSettings settings,
            DisplayWindowRegion region,
            string id,
            int gopSeconds,
            VideoRateControlPreference rateControl,
            int qualityQp,
            VideoFrameWait frameWait,
            CancellationToken streamToken,
            Func<bool> isCurrent,
            Action<MediaFrame, long> recordSent)
        {
            long FrameTimestamp(int index) => index * TimeSpan.TicksPerSecond / settings.FramesPerSecond;
            if (_fixtureDisplayMode == "4k-first-frame-stall" && id == "test-left" &&
                Interlocked.Exchange(ref _fixtureDisplayDrops, 1) == 0)
            {
                HostSessionLog.Write("test_display_first_frame_stalled display=test-left");
                await Task.Delay(Timeout.InfiniteTimeSpan, streamToken);
                return;
            }
            int width = region.VideoRegion.Width, height = region.VideoRegion.Height;
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + (region.DisplayId == "test-primary" ? 2 : 0)] = 220;
                pixels[i + 3] = 255;
            }
            var keys = new (EncodedVideo Frame, long EncodeMicroseconds)[_fixtureSustainedDisplay ? 2 : 1];
            using (var fixtureCodec = new H264Encoder(null, width, height, hardware: false,
                settings.FramesPerSecond, settings.Bitrate, gopSeconds, rateControl, qualityQp))
            {
                var controlRate = fixtureCodec.ReadRateControl();
                HostSessionLog.Write($"test_display_encoder display={id} bitrate={settings.Bitrate} generation={settings.Generation} fps={settings.FramesPerSecond} gop={fixtureCodec.ReadGopFrames()} rate_mode={controlRate?.Mode} mean_bitrate={controlRate?.MeanBitrate}");
                for (int index = 0; index < keys.Length; index++)
                {
                    if (index != 0)
                        for (int pixel = 1; pixel < pixels.Length; pixel += 4) pixels[pixel] = 180;
                    long encodeStarted = Stopwatch.GetTimestamp();
                    var key = fixtureCodec.EncodeBgra(pixels, FrameTimestamp(index), true);
                    if (key is not { KeyFrame: true }) throw new IOException("Fixture keyframe missing");
                    keys[index] = (key, (long)Stopwatch.GetElapsedTime(encodeStarted).TotalMicroseconds);
                }
            }
            int frameCount = _fixtureSustainedDisplay ? 12 : 1;
            for (int index = 0; index < frameCount && isCurrent() && !streamToken.IsCancellationRequested; index++)
            {
                var key = keys[index == frameCount - 1 ? keys.Length - 1 : 0];
                var frame = new MediaFrame(MediaCodec.H264, index + 1, FrameTimestamp(index), width, height, true,
                    false, 0, key.EncodeMicroseconds, [], key.Frame.Data, layout.Generation, settings.Generation);
                long sendStarted = Stopwatch.GetTimestamp();
                await stream.Channel.Write(frame, streamToken);
                recordSent(frame, sendStarted);
                _independentInputTargets[id] = (layout.Generation, null);
                var wait = TimeSpan.FromSeconds(1d / settings.FramesPerSecond) - Stopwatch.GetElapsedTime(sendStarted);
                if (index + 1 < frameCount && wait > TimeSpan.Zero && frameWait.WaitForCancellation(wait)) break;
            }
            if (_fixtureDisplayMode == "4k-recovery" && id == "test-left" &&
                Interlocked.Exchange(ref _fixtureDisplayDrops, 1) == 0)
            {
                await Task.Delay(1_500, streamToken);
                HostSessionLog.Write("test_display_stream_dropped display=test-left");
                return;
            }
            while (isCurrent() && !streamToken.IsCancellationRequested)
                await Task.Delay(50, streamToken);
        }

        private static async Task WatchDisplayPeerAsync(Stream stream, CancellationTokenSource streamStop)
        {
            try
            {
                // The attachment is send-only after binding. EOF or peer data
                // retires it even when a static desktop emits no new frame.
                _ = await stream.ReadAsync(new byte[1], streamStop.Token);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
            finally { await streamStop.CancelAsync(); }
        }
    }
}
