using RelaxDesk.Windows.Viewer;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Verification;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner
    {
        private void StartHeartbeats()
        {
            TimeSpan HeartbeatInterval() => ViewerHeartbeat.Interval(_connection);
            _heartbeat = new() { Interval = HeartbeatInterval() };
            _heartbeat.Tick += (_, _) =>
            {
                _heartbeat.Interval = HeartbeatInterval();
                _blurTrace?.Flush();
                if (_cancellation.IsCancellationRequested) { _heartbeat.Stop(); return; }
                var ping = new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true);
                _roundTrip.Sent(ping.Sequence);
                if (!window._outgoing.Writer.TryWrite(ping)) _cancellation.Cancel();
            };
            _heartbeat.Start();

            if (window._smoke is null && (!App.VerificationMode || window._weakProbe is not null))
            {
                _routeHeartbeat = new() { Interval = TimeSpan.FromMilliseconds(250) };
                _routeHeartbeat.Tick += OnRouteHeartbeatTick;
                _networkEvents = new ViewerNetworkSubscription(_networkProbe);
                _routeHeartbeat.Start();
            }
        }

        private void OnRouteHeartbeatTick(object? sender, EventArgs args)
        {
            if (_cancellation.IsCancellationRequested || Volatile.Read(ref _receivedFrames) == 0) return;
            var action = _networkProbe.Poll();
            if (action == NetworkProbeAction.Ping) _connection.NetworkChanged();
            if (action == NetworkProbeAction.Reconnect)
            {
                Failed("control", "control-read", new IOException("Host did not respond after the local network changed"));
                _routeHeartbeat!.Stop();
                return;
            }
            if (action != NetworkProbeAction.Ping)
            {
                bool enabled = !_videoPaused && window.IsVisible && window.WindowState != WindowState.Minimized &&
                    !_networkProbe.ChangePending && Volatile.Read(ref _firstFrameLogged) != 0;
                if (enabled)
                {
                    if (_connection.Video.TransportName == "UDP" && _keyRecovery.TryRequest(timer: true))
                        RequestKeyFrame();
                    _connection.PollVideoBootstrap();
                    if (_connection.ReadSessionPaths().Video is SessionPath.Relay or SessionPath.RelayQuic) window.RestoreRelayQuality();
                    if (window._qualityRecovery.Active) window.PumpQualityRecovery(_metrics.ReadCounters().ElapsedSeconds);
                }
                long received = Volatile.Read(ref _receivedFrames);
                long shown = Interlocked.Read(ref _gpuFrames) + Interlocked.Read(ref _cpuFrames);
                var decision = _stall.Poll(Environment.TickCount64, enabled, received, shown,
                    _writer.InputPackets, window._sequence + 1);
                if (decision == VideoStallAction.None) return;
                if (decision != VideoStallAction.Healthy)
                    ViewerSessionLog.Record($"weak_network action={decision} {_stall.Report(received, shown)} transport={_connection.Video.TransportName}",
                        correlationId: _diagnosticId);
                switch (decision)
                {
                    case VideoStallAction.Probe:
                        if (!window._outgoing.TryWrite(new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true,
                            Text: _connection.CanRebindVideo ? TcpVideoRebindProtocol.Capability : null)))
                            _stall.CancelProbe();
                        break;
                    case VideoStallAction.Refresh:
                        if (_keyRecovery.Pending && !_keyRecovery.TryRequest()) break;
                        // A full queue must not disconnect a session just for an optional refresh.
                        if (window._outgoing.TryWrite(new Packet("keyframe-v2", ++window._sequence)))
                            Interlocked.Increment(ref _keyframeRequests);
                        break;
                    case VideoStallAction.SlowReply:
                        window.ReduceVideoAfterStall(_metrics.ReadCounters().ElapsedSeconds);
                        break;
                    case VideoStallAction.Rebind:
                        if (_connection.BeginVideoRebind(window._sequence + 1) &&
                            !window._outgoing.TryWrite(new Packet("keyframe-v2", ++window._sequence, Text: TcpVideoRebindProtocol.Capability)))
                            Failed("media", "media-read", new VideoStallException());
                        break;
                    case VideoStallAction.Reconnect:
                        _routeHeartbeat!.Stop();
                        Failed("control", "control-read", new VideoStallException());
                        break;
                }
                return;
            }
            _stall.CancelProbe();
            var ping = new Packet("ping-v2", ++window._sequence, QueryVideoQueue: true);
            _networkProbe.Sent(ping.Sequence);
            _roundTrip.Sent(ping.Sequence);
            if (!window._outgoing.Writer.TryWrite(ping))
            {
                Failed("control", "control-write", new IOException("Could not queue the network recovery probe"));
                _routeHeartbeat!.Stop();
            }
        }

        private void TryInitializeGpuView()
        {
            _negotiated444 = _connection.Capabilities.Contains("h264-444") || _connection.Capabilities.Contains(MediaProtocol.Hevc444);
            bool negotiatedHybrid = _connection.Capabilities.Contains(MediaProtocol.HybridTextRefinement);
            if (window._smoke?.BitmapProbeCodec == MediaCodec.H264444)
            {
                Console.WriteLine($"bitmap_probe_444 six_threads={_connection.SupportsH264444SixThreads}");
                if (window._smoke.BitmapProbeChromaShortGop)
                    Console.WriteLine($"bitmap_probe_444_short_gop enabled={_connection.SupportsH264444ShortGop}");
            }
            if (_negotiated444 || negotiatedHybrid || !_connection.Capabilities.Contains("h264")) _preferGpu = false;
            if (!_preferGpu) return;
            try
            {
                window._nativeView = new()
                {
                    PointerRegionChanged = window.RefreshPointerPresentation,
                    LocalPointerOverlay = (x, y) => window.IsLocalPointer(x, y),
                    Input = window.Send,
                    RichInput = window._inputVersion == 2 ? window.SendRich : null,
                    PointerMove = window.SendPointerMove,
                    PreparePointerAction = window.PreparePointerModifiers,
                    LetWindowsHandleKey = window.LetWindowsHandleKey,
                    InputBacklogExceeded = () => _cancellation.Cancel(),
                    InputFocusLost = window.ReleaseHeldInputs,
                    InputCaptureLost = window.ReleaseMouseButtons,
                    RenderInvalidated = () => _repaintSignal.Set()
                };
                window.videoPanel.Children.Add(window._nativeView);
                window._nativeView.SetViewport(window.CurrentViewport);
                window.renderPanel.UpdateLayout();
                window._gpuViewportActive = true;
                _hwnd = window._nativeView.Handle;
                if (_hwnd == 0) throw new InvalidOperationException("Render child HWND not available");
                window.image.Visibility = Visibility.Collapsed;
            }
            catch (Exception e)
            {
                if (window._smoke is null) ViewerSessionLog.Record("gpu-recovery stage=gpu-child-init", e);
                _preferGpu = false;
                window._gpuViewportActive = false;
                if (window._nativeView is not null)
                {
                    window.videoPanel.Children.Remove(window._nativeView);
                    try { window._nativeView.Dispose(); }
                    catch (Exception cleanup) { ViewerSessionLog.Record("gpu-child-cleanup", cleanup); }
                    window._nativeView = null;
                }
                window.image.Visibility = Visibility.Visible;
                LocalizedText.Bind(window.status, "Text", () => Strings.Get("Viewer.GpuUnavailable") + e.Message);
            }
        }

        private async Task CleanupAsync()
        {
            if (_routeHeartbeat is not null)
            {
                _routeHeartbeat.Stop();
                _networkEvents?.Dispose();
            }
            if (window._connectionRun is not null && _established && !lifetime.IsCancellationRequested && window.PipelineAllowsReconnect &&
                _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError))
            {
                var still = window._lockedConsoleInput || _connection.SignInGrant.HasValue ? null : _reconnectFrame ??
                    (window.image.Visibility == Visibility.Visible ? window.image.Source as BitmapSource : null);
                window.BeginReconnectView(still, signingIn: _connection.SignInGrant.HasValue);
            }
            else if (_attemptError is RemoteSessionEndedException or AuthenticationException &&
                _attemptError is not HostAdmissionException { Reason: "admission-busy-v5" })
                window._reconnectCover?.ClearFrame();

            _decoded.Complete();
            while (_decoded.TryRead(out var abandoned)) abandoned.Frame.Dispose();
            window._sessionToolbar?.SetScreenRefresh(null);
            window._sessionToolbar?.SetCaptureThumbnail(null);
            window._displayGpuRepaint = null;
            window._independentDisplayClient = null;
            _gpuMediaNotice?.Close();
            window._updateVideoPause = null;
            window.StateChanged -= BitmapWindowStateChanged;
            window.image.IsVisibleChanged -= BitmapVisibilityChanged;
            CompositionTarget.Rendering -= RenderPendingBitmap;
            _blurTrace?.Flush();
            _heartbeat?.Stop();
            _cancellation.Cancel();
            window.EndStatistics();
            window.EndVideoSettings();
            window.EndDisplaySession();
            window.EndViewport();
            window.ResetInputState();
            window.ReleaseHeldInputs();
            window._pointerPresentationChanged = null;
            window.SetPointerPresentation(false);
            window.EndRemotePointerSync();
            _cpu.Clear();
            window.image.Visibility = Visibility.Visible;
            try { await _fileRecovery; } catch (Exception) { }
            await _fileFailureWatch;
            _restoreFullScreen = window._fullScreen;
            if (_established) _retryFeatures = SessionCapabilities.All;
            long viewerFileTx = window._fileClient?.UploadedBytes ?? 0, viewerFileRx = window._fileClient?.DownloadedBytes ?? 0;
            long viewerAudioRx = window._audioSession?.PayloadBytes ?? 0;
            window._sessionPermissions?.Revoke();
            window._sessionPermissions = null;
            await window.EndRichClipboard();
            await window.EndAudio();
            await window.EndMicrophone();
            bool recoverFiles = _established && !lifetime.IsCancellationRequested && window.PipelineAllowsReconnect &&
                _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError);
            await window.EndFileSession(recoverFiles ? _connection : null);
            window._lastChannelTraffic = new(_controlTraffic?.Snapshot() ?? new(0, 0), Interlocked.Read(ref _videoReceivedBytes),
                _fileTraffic?.Snapshot() ?? new(0, 0), _clipboardTraffic?.Snapshot() ?? new(0, 0), _audioTraffic?.Snapshot() ?? new(0, 0));
            if (_established && window._smoke is null) ViewerSessionLog.Record("channel_traffic " + window._lastChannelTraffic.Report());
            if (_established && window._smoke is null && App.VerificationMode) Console.WriteLine("channel_traffic " + window._lastChannelTraffic.Report());
            window._gpuViewportActive = false;
            if (window._nativeView is not null) { window.videoPanel.Children.Remove(window._nativeView); window._nativeView.Dispose(); window._nativeView = null; }
            window._session = null;
            if (window._reconnectCover is null) window.ShowConnectedView(false);

            ReportSmokeResult(viewerFileTx, viewerFileRx, viewerAudioRx);
        }

        private void ReportSmokeResult(long viewerFileTx, long viewerFileRx, long viewerAudioRx)
        {
            string report = $"renderer={(_gpuFrames > 0 && _cpuFrames == 0 ? "d3d11" : "cpu-or-fallback")} gpu_frames={_gpuFrames} cpu_frames={_cpuFrames} full_frame_readback_bytes={_readbackBytes} received_frames={_receivedFrames} resizes={_resizeCount} renderer_generations={_rendererGenerations} keyframe_requests={_keyframeRequests} simulated_device_losses={_simulatedLosses} idle_repaints={_idleRepaints} hidden={_hiddenPresents} occluded={_occludedPresents} gpu_busy={_busyPresents} file_tx_bytes={viewerFileTx} file_rx_bytes={viewerFileRx} audio_rx_bytes={viewerAudioRx} " + window._lastChannelTraffic!.Report() + " " + _metrics.Report(_decoded.Dropped + _skipped, _decoded.Depth);
            if (window._smoke is { GatewayProbe: true, RequireUdp: true } && previousPin is null && _established &&
                !lifetime.IsCancellationRequested && _attemptError is not null && ConnectionRecovery.IsTransient(_attemptError))
                Console.WriteLine("gateway_interrupted error=" + _attemptError.GetType().Name);
            else if (window._smoke is not null && !window._smoke.ReconnectTest)
            {
                var resources = GraphicsDiagnostics.Resources();
                bool gatewayHealthy = !window._smoke.GatewayProbe || (window._gatewayStopRequested &&
                    window._lastPipelineFailure is null && _attemptError is null or OperationCanceledException);
                if (!gatewayHealthy)
                    Console.Error.WriteLine($"gateway_failure worker={window._lastPipelineFailure?.Worker} stage={window._lastPipelineFailure?.Stage} error={(window._lastPipelineFailure?.Error ?? _attemptError)?.GetType().Name}");
                bool faultsVerified = gatewayHealthy && (!window._smoke.IdleSessionTest || (_heartbeatReplies >= 4 && _pacing.Elapsed.TotalSeconds >= 25 && (_receivedFrames == 1 || window._smoke.DesktopSample))) && (!window._smoke.IdleRepaintTest || (_idleRepaints >= 2 && _resizeCount >= 2 && _receivedFrames == 1)) && (!window._smoke.SimulateDeviceLoss || (_simulatedLosses == 3 && _gpuFrames >= 30 && _cpuFrames > 0)) && (!window._smoke.SimulateGap || (_keyframeRequests > 0 && _rendererGenerations >= 2));
                bool visibilityVerified = !window._smoke.FixedMediaBudget || !window._smoke.RequireGpu || (_gpuFrames >= window._smoke.Frames * .9 && _hiddenPresents == 0 && _occludedPresents == 0);
                bool recoveryVerified = !_autoRecoveryTest || _recoveryTcpFrames >= 5 && _recoveryUdpFrames >= 5 && _heartbeatReplies >= 2 && _recoveryFrameIntervalMs is > 0;
                bool statisticsVerified = window._smoke.BitmapProbeStatistics != true || _statisticsProbe is { Updates: >= 2 };
                if (_bitmapProbe is not null)
                    Console.WriteLine($"bitmap_probe_statistics open={window._smoke.BitmapProbeStatistics} updates={_statisticsProbe?.Updates ?? 0}");
                bool settingsVerified = (!_videoSettingsTest || _videoSettingsProbePassed) && (_bitmapProbe is null || _bitmapProbe.Report(_keyframeRequests));
                if (_recoveryFrameIntervalMs is double recoveryMs)
                    Console.WriteLine(FormattableString.Invariant($"auto_recovery_first_tcp_to_first_udp_frame_ms={recoveryMs:F2}"));
                Console.WriteLine("viewer_result " + System.Text.Json.JsonSerializer.Serialize(new
                {
                    client = "wpf", pid = Environment.ProcessId, scenario = window._smoke.Renderer,
                    renderer = _gpuFrames > 0 && _cpuFrames == 0 ? "d3d11" : "cpu-or-fallback",
                    received = _receivedFrames, submitted = _gpuFrames + _cpuFrames
                }));
                if ((window._smoke.FixedMediaBudget ? _receivedFrames == window._smoke.Frames && window._smokeFrames > 0 : window._smokeFrames >= window._smoke.Frames) && (!window._smoke.RequireGpu || (_gpuFrames > 0 && _readbackBytes == 0 && _cpuFrames == 0)) && resources.Empty && faultsVerified && visibilityVerified && recoveryVerified && settingsVerified && statisticsVerified && (window._smoke.RequireUdp != true || _connection.Video?.TransportName == "UDP"))
                    Console.WriteLine("PASS WPF " + report + $" heartbeat_replies={_heartbeatReplies} recovery_tcp_frames={_recoveryTcpFrames} recovery_udp_frames={_recoveryUdpFrames} native_live_resources=0");
                else
                {
                    Environment.ExitCode = 1;
                    Console.Error.WriteLine("FAIL WPF " + report + $" resources_empty={resources.Empty}");
                }
            }
            else Debug.WriteLine("viewer " + report);
        }

        private void Failed(string worker, string stage, Exception error)
        {
            if (_cancellation.IsCancellationRequested || !_pipelineFailures.Record(worker, stage, Volatile.Read(ref _receivedFrames), error)) return;
            window._lastPipelineFailure = _pipelineFailures.First;
            if (window._smoke is null)
                ViewerSessionLog.Record($"pipeline-failure worker={worker} stage={stage} received_frames={window._lastPipelineFailure!.CompletedFrames}", window._lastPipelineFailure.Error);
            if (_bitmapProbe is not null) Console.Error.WriteLine($"Bitmap probe failed at {stage}: {error.Message}");
            _pipelineFailed.TrySetResult();
        }

        private async Task Observe(Func<Task> work, string worker, string stage)
        {
            try { await work(); }
            catch (Exception error) { Failed(worker, stage, error); throw; }
        }

        private async Task WatchFileFailureAsync()
        {
            try
            {
                var error = await _initialFileFailure.Task.WaitAsync(_cancellation.Token);
                try { await _fileRecovered.Task.WaitAsync(FileRecoveryProtocol.AttachTimeout + TimeSpan.FromSeconds(4), _cancellation.Token); }
                catch (TimeoutException) { Failed("file", "file-read", error); }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        }
    }
}
