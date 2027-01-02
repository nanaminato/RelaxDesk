using RelaxDesk.Windows.Viewer;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner
    {
        private Task _recoveryProbe = Task.CompletedTask;
        private Task _audioRecovery = Task.CompletedTask;

        private Task RunControlWriterAsync() =>
            _writer.Run(_connection, window._outgoing, _metrics, _cancellation.Token, _controlTraffic);

        private async Task RunControlReaderAsync()
        {
            var permissionGate = _permissionGate!;
            while (true)
            {
                var packet = await (_connection.SupportsControlFallback
                    ? _connection.ReadControl(_cancellation.Token)
                    : SessionControl.Read(_controlTraffic!, _cancellation.Token));
                if (ConnectionRecovery.IsExplicitEnd(packet)) throw new RemoteSessionEndedException(packet.EndReason);

                switch (packet.Kind)
                {
                    case DisplayVideoChannel.OfferKind or DisplayVideoChannel.UnavailableKind:
                        _ = window.Dispatcher.InvokeAsync(() => window.ReceiveIndependentDisplay(_connection, packet, _cancellation.Token));
                        continue;

                    case MicrophoneControl.Offer or MicrophoneControl.Status:
                    {
                        if (!window._microphone.Accepts(packet, _connection))
                            continue;
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (ReferenceEquals(window._microphoneConnection, _connection)) window._microphone.HandleReply(packet);
                        });
                        continue;
                    }

                    case TcpVideoRebindProtocol.Offer:
                        await _connection.RebindVideo(packet, _cancellation.Token);
                        ViewerSessionLog.Record("video_rebind attached", correlationId: _diagnosticId);
                        break;

                    case "pong-v2":
                        HandlePong(packet);
                        continue;

                    case ClipboardRecoveryProtocol.OfferKind:
                        if (!_connection.AcceptClipboardRecoveryOffer(packet))
                            throw new InvalidDataException("Unexpected clipboard recovery offer");
                        if (ClipboardFormats.Granted(permissionGate).Any) _clipboardOffers?.TryWrite(packet);
                        continue;

                    case AudioRecoveryProtocol.OfferKind:
                        if (_connection.SupportsAudioRecovery && _audioRecovery.IsCompleted &&
                            AudioRecoveryProtocol.IsOffer(packet, 0) && permissionGate.Allows(SessionCapabilities.SystemAudio))
                            _audioRecovery = window.RecoverAudio(_connection, packet, permissionGate, _audioCounters, _metrics, _cancellation.Token);
                        continue;

                    case FileRecoveryProtocol.OfferKind:
                        HandleFileRecoveryOffer(packet, permissionGate);
                        continue;

                    case QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind:
                        if (!_connection.SupportsQuicRecovery || !_recoveryProbe.IsCompletedSuccessfully)
                            throw new InvalidDataException("Unexpected QUIC recovery offer");
                        _recoveryProbe = Task.Run(() => Observe(
                            () => ViewerControlWriter.Probe(_connection, packet, window._outgoing.TryWrite, _cancellation.Token),
                            "media", "quic-recovery"));
                        continue;
                }

                if (VideoSettingsProtocol.IsState(packet.Kind))
                {
                    if (window.ReceiveVideoSettings(packet, _cancellation.Token))
                        _ = window.Dispatcher.BeginInvoke((Action)RequestKeyFrame);
                    continue;
                }

                if (HandleSecondaryControlPacket(packet, permissionGate)) continue;
            }
        }

        private void HandlePong(Packet packet)
        {
            Interlocked.Increment(ref _heartbeatReplies);
            if (ViewerHeartbeat.Receive(_connection, packet, _stall, Interlocked.Read(ref _lastVideoReceived),
                _roundTrip, _metrics, out bool validPong) is { } rtt)
            {
                if (validPong) window._weakProbe?.Pong(rtt);
                if (validPong) _networkProbe.Acknowledge(packet.Sequence);
                Volatile.Write(ref _latestControlRtt, rtt);
                var counters = _metrics.ReadCounters();
                var network = _connection.ReadVideoNetworkStatistics();
                if (window._smoke?.GatewayProbe == true && network is { Quic: { } pathStats })
                    Console.WriteLine($"gateway_native utc_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} revision={_connection.VideoTransportRevision} rx={pathStats.ReceivedPackets} reordered={pathStats.ReorderedPackets} drops={pathStats.ReceiverQueueDrops} host_tx={network?.HostSend?.SentPackets} host_drops={network?.HostSend?.VideoQueueDrops}");
                var quality = new ConnectionQualitySample(counters.ElapsedSeconds, rtt, Volatile.Read(ref _receivedFrames), counters.ApplicationBytes,
                    _decoded.Dropped + Interlocked.Read(ref _skipped), _connection.VideoTransportRevision, _connection.HostVideoQueue, network?.HostSend,
                    UsesDatagramVideo: network is not null, Relay: _connection.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic);
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    if (!_videoSettingsTest && !_videoPaused) window.ObserveAutomaticVideoQuality(quality);
                    window._microphone.ObserveQuality(rtt);
                });
            }
        }

        private void HandleFileRecoveryOffer(Packet packet, AccessGate permissionGate)
        {
            if (!_connection.SupportsFileRecovery || !FileRecoveryProtocol.IsOffer(packet) ||
                Interlocked.Exchange(ref _fileOfferReceived, 1) != 0)
                throw new InvalidDataException("Unexpected file recovery offer");
            if (!permissionGate.Allows(SessionCapabilities.FileTransfer)) return;
            _fileRecovery = Observe(() => window.Dispatcher.InvokeAsync(async () =>
            {
                var replacement = await _connection.ReattachFile(packet, _cancellation.Token);
                _cancellation.Token.ThrowIfCancellationRequested();
                window._fileClient?.RetireTransportForRecovery();
                window._pendingClipboardCopy = null;
                window._activeClipboardCopy?.Cancel();
                if (window._automaticClipboardCopy is { } copy) await copy;
                window._fileClipboardTransfer = null;
                await window.EndFileSession(_connection);
                _cancellation.Token.ThrowIfCancellationRequested();
                _fileTraffic = new(replacement, sharedCounters: _fileCounters);
                await window.StartFileSession(_connection, _fileTraffic, _cancellation.Token, error => Failed("file", "file-read", error));
                _fileRecovered.TrySetResult();
            }).Task.Unwrap(), "file", "file-read");
        }

        private bool HandleSecondaryControlPacket(Packet packet, AccessGate permissionGate)
        {
            switch (packet.Kind)
            {
                case VideoEncoderStatusProtocol.Kind:
                {
                    if (!VideoEncoderStatusProtocol.Valid(packet))
                        throw new InvalidDataException("Invalid video encoder status");
                    var encoder = packet.EncoderStatus!.Value;
                    if (window._smoke?.BitmapProbeFrameRate is not null)
                        Console.WriteLine($"bitmap_probe_encoder sequence={packet.Sequence} rate_limit_fps={encoder.FrameRateLimit} software_pacing_limited={encoder.SoftwarePacingLimited} bitrate_pacing_limited={encoder.BitratePacingLimited}");
                    Interlocked.Exchange(ref _pendingEncoderStatusSequence, packet.Sequence);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            window._sessionToolbar?.SetEncoderStatus(packet.Sequence, encoder);
                    });
                    return true;
                }

                case PointerProtocol.UpdateKind:
                {
                    if (!_connection.SupportsPointerSync || !PointerProtocol.ValidPacket(packet, _connection.DisplayVersion != 0))
                    {
                        ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "reject", detail: "reason=invalid_pointer_packet");
                        throw new InvalidDataException("Unnegotiated or malformed pointer update");
                    }
                    var pointerUpdate = packet.Pointer!;
                    ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "receive", pointerUpdate);
                    byte[] rawShape = [];
                    if (pointerUpdate.Mode == RemoteCursorMode.Shape)
                    {
                        try { rawShape = PointerProtocol.ExpandShape(pointerUpdate, _connection.DisplayVersion != 0); }
                        catch (InvalidDataException error)
                        {
                            ViewerSessionLog.Cursor(_connection.DiagnosticSessionId, "fallback", pointerUpdate,
                                "reason=shape_decode effective_mode=Default", error);
                            pointerUpdate = new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: pointerUpdate.DisplayGeneration);
                        }
                    }
                    window._pointerUpdateForVerification?.Invoke(pointerUpdate);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            window.ApplySyncedPointerOnUi(pointerUpdate, rawShape);
                    }, DispatcherPriority.Send);
                    return true;
                }
            }

            if (packet == new Packet("desktop-paused-v2"))
            {
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested) return;
                    window.ReleaseHeldInputs();
                    window.ResetSyncedPointerToDefault();
                });
                return true;
            }
            if (packet == new Packet("desktop-resumed-v2")) return true;

            switch (packet.Kind)
            {
                case HostResolutionMenu.Failed:
                    if (packet.DisplayGeneration <= 0 || packet != new Packet(packet.Kind, DisplayGeneration: packet.DisplayGeneration))
                        throw new InvalidDataException("Malformed host resolution result");
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                            FluentDialog.ShowMessage(window, Strings.Get("Viewer.ResolutionFailed"),
                                Strings.Get("Viewer.HostResolution"), FluentDialogTone.Warning);
                    });
                    return true;
                case "display-state-v2" or "display-topology-v2":
                    if (window._displaySession is null || packet.DisplayState is null || packet != new Packet(packet.Kind, DisplayState: packet.DisplayState))
                        throw new InvalidDataException("Unnegotiated or malformed display update");
                    if (packet.Kind == "display-topology-v2")
                    {
                        if (_connection.DisplayVersion != DisplayProtocol.TopologyVersion)
                            throw new InvalidDataException("Unnegotiated topology update");
                        window._displaySession.ReceiveTopology(packet.DisplayState);
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                                window.ApplyDisplayTopology(packet.DisplayState, _cpu);
                        });
                    }
                    else
                    {
                        window._displaySession.Receive(packet.DisplayState);
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            if (!ReferenceEquals(window._session, _cancellation) || _cancellation.IsCancellationRequested ||
                                window._displaySession?.Generation != packet.DisplayState.Generation) return;
                            window.RefreshRemoteCursorDpi();
                            if (_connection.DisplayVersion == DisplayProtocol.TopologyVersion)
                                window.ApplyDisplayTopology(packet.DisplayState, _cpu);
                            else
                            {
                                window.RefreshDisplayMenu();
                                if (!window._outgoing.TryWrite(new("keyframe-v2", ++window._sequence))) _cancellation.Cancel();
                            }
                        });
                    }
                    return true;

                case VideoPauseProtocol.Acknowledgement when _connection.SupportsVideoPause:
                    if (!VideoPauseProtocol.ValidResponse(packet) ||
                        packet.Sequence <= _acknowledgedVideoPause || packet.Sequence > Volatile.Read(ref _videoPauseSequence))
                        throw new InvalidDataException("Invalid video pause acknowledgement");
                    _acknowledgedVideoPause = packet.Sequence;
                    if (packet.DisplayId is null && DiagnosticLogSetting.Viewer.Detailed)
                        ViewerSessionLog.Record($"video_pause acknowledged={packet.Up} revision={packet.Sequence} video_rx_bytes={Interlocked.Read(ref _videoReceivedBytes)}",
                            correlationId: _diagnosticId);
                    window._videoPauseAcknowledgedForVerification?.Invoke(packet.Up);
                    return true;

                case WallpaperThumbnailProtocol.ResponseKind when _connection.SupportsWallpaperThumbnail:
                    if (!WallpaperThumbnailProtocol.ValidResponse(packet))
                        throw new InvalidDataException("Invalid wallpaper thumbnail response");
                    if (packet.Data is { Length: > 0 } wallpaperBytes && packet.Text is { } wallpaperSha256)
                        window.WallpaperThumbnailReceived?.Invoke(wallpaperBytes, wallpaperSha256);
                    return true;

                case TextInjectionProtocol.StatusKind when _connection.SupportsTextInjectionPolicy:
                    if (!TextInjectionProtocol.ValidStatusPacket(packet, _connection.SupportsTextInjectionResults))
                        throw new InvalidDataException("Invalid text injection status");
                    string textStatus = packet.Text!;
                    _ = window.Dispatcher.BeginInvoke(() => window.ShowTextStatus(_cancellation, packet.Sequence, textStatus));
                    return true;

                case "component-unavailable-v5" when packet.Features is [var feature] && _connection.Features.Contains(feature):
                    permissionGate.RevokeFeature(feature);
                    _ = window.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(window._sessionPermissions, permissionGate)) return;
                        if (SessionCapabilities.IsClipboard(feature))
                        {
                            window.StopFileClipboard();
                            SessionCapabilities.RevokeClipboard(permissionGate);
                            window._richClipboardSession?.Stop();
                        }
                        else switch (feature)
                        {
                            case SessionCapabilities.FileTransfer:
                                window.StopFileClipboard();
                                window._fileQueue?.Interrupt();
                                break;
                            case SessionCapabilities.SystemAudio:
                                window._audioSession?.Stop();
                                window.RefreshAudioToolbar();
                                break;
                        }
                        LocalizedText.Bind(window.status, "Text", "Session.ComponentUnavailable");
                    });
                    return true;

                default:
                    throw new InvalidDataException("Unexpected control response");
            }
        }
    }
}
