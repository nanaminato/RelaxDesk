using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private SessionClient? _microphoneConnection;
    private CancellationTokenSource? _microphoneLifetime;
    private Task _microphoneOperation = Task.CompletedTask;
    private TaskCompletionSource<Packet>? _microphoneReply;
    private long _microphoneRequest;
    private long _microphoneReplySequence;
    private bool _microphoneStopQueued;
    private string _microphoneStatus = "Microphone.Unsupported";
    private string? _microphoneTerminalStatus;
    private MicrophoneCaptureWorker? _microphoneCapture;
    private MicrophoneBitrate? _microphoneBitrate;
    private long _microphoneQueueDrops;
    private double _microphoneGain = 1;
    private bool _microphoneMuted;
    private string? _microphoneDeviceId;
    private HwndSource? _microphoneNotificationSource;
    private nint _microphoneNotificationHandle;
    private uint _microphoneNotificationSession;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSUnRegisterSessionNotification(nint hwnd);

    private void RegisterMicrophoneSessionNotifications()
    {
        if (_microphoneNotificationSource is not null) return;
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.Handle == 0) return;
        if (WindowsSessionAccess.Read().SessionId is not { } sessionId || sessionId is 0 or uint.MaxValue) return;
        if (!WTSRegisterSessionNotification(source.Handle, 0)) return; // Polling still gates capture and writes.
        _microphoneNotificationSource = source;
        _microphoneNotificationHandle = source.Handle;
        _microphoneNotificationSession = sessionId;
        source.AddHook(HandleMicrophoneSessionNotification);
    }

    private void RemoveMicrophoneSessionNotifications()
    {
        if (_microphoneNotificationSource is not { } source) return;
        _microphoneNotificationSource = null;
        WTSUnRegisterSessionNotification(_microphoneNotificationHandle);
        _microphoneNotificationHandle = 0;
        _microphoneNotificationSession = 0;
        if (!source.IsDisposed) source.RemoveHook(HandleMicrophoneSessionNotification);
    }

    private nint HandleMicrophoneSessionNotification(nint hwnd, int message, nint reason, nint sessionId, ref bool handled)
    {
        const int destroy = 0x0002, sessionChange = 0x02B1, remoteControlChanged = 0x9;
        switch (message)
        {
            case destroy:
                RemoveMicrophoneSessionNotifications();
                break;
            case sessionChange when sessionId.ToInt64() == _microphoneNotificationSession &&
                                    (reason == remoteControlChanged || SessionAgentProtocol.WindowsSessionEventRevokesLease(reason.ToInt64())) &&
                                    _microphoneLifetime is { IsCancellationRequested: false } pending:
                _microphoneTerminalStatus = "Microphone.LocalDesktopUnavailable";
                QueueMicrophoneStop(_microphoneRequest);
                pending.Cancel();
                break;
        }
        return 0;
    }

    private void RefreshMicrophoneMenu() => _sessionToolbar?.SetMicrophoneSupport(_sessionSupportsMicrophone,
        _microphoneMuted && _microphoneStatus == "Microphone.Active" ? "Microphone.Muted" : _microphoneStatus,
        ToggleMicrophone, _microphoneLifetime is not null, _microphoneGain, _microphoneMuted, AdjustMicrophone,
        _microphoneDeviceId, SelectMicrophoneDevice, _microphoneCapture,
        _microphoneConnection?.MicrophoneUnavailable is not null);

    private void SelectMicrophoneDevice(string? deviceId)
    {
        _microphoneDeviceId = deviceId;
        _microphoneCapture?.SelectDevice(deviceId);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    private void AdjustMicrophone(double gain, bool muted)
    {
        _microphoneGain = gain;
        _microphoneMuted = muted;
        _microphoneCapture?.SetGain(gain, muted);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    private void ToggleMicrophone()
    {
        if (_microphoneLifetime is { } pending)
        {
            if (_sessionSupportsMicrophone) QueueMicrophoneStop(_microphoneRequest);
            pending.Cancel();
            return;
        }
        if (_microphoneConnection is not { } connection || _session is not { } owner ||
            (!connection.SupportsMicrophone && connection.MicrophoneUnavailable is null)) return;
        _microphoneOperation = StartMicrophone(connection, owner);
    }

    private async Task StartMicrophone(SessionClient connection, CancellationTokenSource owner)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _microphoneLifetime = lifetime;
        long request = checked(++_microphoneRequest);
        var reply = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        _microphoneReply = reply;
        Interlocked.Exchange(ref _microphoneReplySequence, request);
        _microphoneStopQueued = false;
        _microphoneTerminalStatus = null;
        string command = connection.SupportsMicrophone ? MicrophoneControl.Start : MicrophoneControl.QueryStatus;
        bool queued = false;
        string result = connection.SupportsMicrophone ? "Microphone.Off" : _microphoneStatus;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            queued = _outgoing.TryWrite(new(command, request));
            if (!queued) throw new IOException("Microphone request could not be queued");
            _microphoneStatus = "Microphone.Starting";
            RefreshMicrophoneMenu();
            if (connection.SupportsMicrophone) RegisterMicrophoneSessionNotifications();
            var packet = await reply.Task.WaitAsync(TimeSpan.FromSeconds(30), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            switch (packet.Kind)
            {
                case MicrophoneControl.Offer when connection.SupportsMicrophone:
                    await MicrophoneCaptureWorker.RunForSession(connection, packet.Text!, _microphoneDeviceId, MicrophoneProtocol.DefaultBitrate,
                        _microphoneGain, _microphoneMuted, capture =>
                        {
                            _microphoneCapture = capture;
                            _microphoneBitrate = new();
                            _microphoneQueueDrops = 0;
                            capture.SelectDevice(_microphoneDeviceId);
                            capture.SetGain(_microphoneGain, _microphoneMuted);
                            _microphoneStatus = "Microphone.Active";
                            RefreshMicrophoneMenu();
                        }, lifetime.Token);
                    break;
                case MicrophoneControl.Status:
                    result = StatusResource(packet.Text);
                    break;
                default:
                    throw new InvalidDataException("Host offered microphone capture without negotiating support");
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            result = error switch
            {
                UnauthorizedAccessException => "Microphone.Permission",
                WindowsSessionUnavailableException => "Microphone.LocalDesktopUnavailable",
                MicrophoneDeviceUnavailableException => "Microphone.DeviceUnavailable",
                COMException { HResult: unchecked((int)0x80070005) } => "Microphone.Permission",
                TimeoutException => "Microphone.Timeout",
                _ => "Microphone.Failed"
            };
            ViewerSessionLog.Record("microphone-disabled", error);
        }
        finally
        {
            if (ReferenceEquals(_microphoneLifetime, lifetime))
            {
                RemoveMicrophoneSessionNotifications();
                _microphoneLifetime = null;
                _microphoneReply = null;
                Interlocked.Exchange(ref _microphoneReplySequence, 0);
                if (_microphoneCapture is { } capture)
                {
                    var sent = capture.GetSendStatistics();
                    ViewerSessionLog.Record($"microphone_tx frames={sent.Frames} opus_bytes={sent.OpusBytes} queue_drops={sent.QueueDrops} stale_drops={sent.StaleDrops}");
                }
                _microphoneCapture = null;
                _microphoneBitrate = null;
                if (ReferenceEquals(_session, owner) && !owner.IsCancellationRequested)
                {
                    if (queued && connection.SupportsMicrophone) QueueMicrophoneStop(request);
                    _microphoneStatus = _microphoneTerminalStatus ?? result;
                    RefreshMicrophoneMenu();
                }
            }
        }
    }

    private async Task EndMicrophone()
    {
        _microphoneConnection = null;
        _microphoneLifetime?.Cancel();
        await _microphoneOperation;
        _microphoneOperation = Task.CompletedTask;
        _sessionSupportsMicrophone = false;
        _microphoneStatus = "Microphone.Unsupported";
    }

    private void QueueMicrophoneStop(long request)
    {
        if (!_microphoneStopQueued && _session is { IsCancellationRequested: false })
            _microphoneStopQueued = _outgoing.TryWrite(new(MicrophoneControl.Stop, request));
    }

    private void ObserveMicrophoneQuality(double roundTripMilliseconds)
    {
        if (_microphoneCapture is not { } capture || _microphoneBitrate is not { } bitrate) return;
        int previous = bitrate.Current;
        long queueDrops = capture.GetSendStatistics().QueueDrops;
        int next = bitrate.Observe(roundTripMilliseconds, senderBacklog: queueDrops > _microphoneQueueDrops);
        _microphoneQueueDrops = queueDrops;
        if (next != previous) capture.SetBitrate(next);
    }

    private void HandleMicrophoneReply(Packet packet)
    {
        if (_microphoneReply is not { } reply) return;
        if (MicrophoneControl.IsOffer(packet, _microphoneRequest) || MicrophoneControl.IsStatus(packet, _microphoneRequest))
        {
            if (!reply.TrySetResult(packet) && packet.Kind == MicrophoneControl.Status)
            {
                _microphoneTerminalStatus ??= StatusResource(packet.Text);
                _microphoneLifetime?.Cancel();
            }
        }
    }

    private static string StatusResource(string? status) => status switch
    {
        "stopped" => "Microphone.Off",
        "denied" => "Microphone.Denied",
        "busy" => "Microphone.Busy",
        "timed-out" => "Microphone.Timeout",
        "driver-missing" => "Microphone.DriverMissing",
        "driver-failed" => "Microphone.DriverFailed",
        "driver-not-started" => "Microphone.DriverNotStarted",
        "driver-conflict" => "Microphone.DriverConflict",
        "driver-status-unavailable" => "Microphone.DriverStatusUnavailable",
        "host-platform-unsupported" => "Host.Microphone.PlatformUnsupported",
        "isolation-unavailable" => "Microphone.IsolationUnavailable",
        "host-desktop-unavailable" => "Microphone.HostDesktopUnavailable",
        _ => "Microphone.Unsupported"
    };
}
