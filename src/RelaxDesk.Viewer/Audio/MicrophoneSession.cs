using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    SessionClient? microphoneConnection;
    CancellationTokenSource? microphoneLifetime;
    Task microphoneOperation = Task.CompletedTask;
    TaskCompletionSource<Packet>? microphoneReply;
    long microphoneRequest;
    long microphoneReplySequence;
    bool microphoneStopQueued;
    string microphoneStatus = "Microphone.Unsupported";
    string? microphoneTerminalStatus;
    MicrophoneCaptureWorker? microphoneCapture;
    MicrophoneBitrate? microphoneBitrate;
    long microphoneQueueDrops;
    double microphoneGain = 1;
    bool microphoneMuted;
    string? microphoneDeviceId;
    HwndSource? microphoneNotificationSource;
    nint microphoneNotificationHandle;
    uint microphoneNotificationSession;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSUnRegisterSessionNotification(nint hwnd);

    void RegisterMicrophoneSessionNotifications()
    {
        if (microphoneNotificationSource is not null) return;
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.Handle == 0) return;
        if (WindowsSessionAccess.Read().SessionId is not { } sessionId || sessionId is 0 or uint.MaxValue) return;
        if (!WTSRegisterSessionNotification(source.Handle, 0)) return; // Polling still gates capture and writes.
        microphoneNotificationSource = source;
        microphoneNotificationHandle = source.Handle;
        microphoneNotificationSession = sessionId;
        source.AddHook(HandleMicrophoneSessionNotification);
    }

    void RemoveMicrophoneSessionNotifications()
    {
        if (microphoneNotificationSource is not { } source) return;
        microphoneNotificationSource = null;
        WTSUnRegisterSessionNotification(microphoneNotificationHandle);
        microphoneNotificationHandle = 0;
        microphoneNotificationSession = 0;
        if (!source.IsDisposed) source.RemoveHook(HandleMicrophoneSessionNotification);
    }

    nint HandleMicrophoneSessionNotification(nint hwnd, int message, nint reason, nint sessionId, ref bool handled)
    {
        const int Destroy = 0x0002, SessionChange = 0x02B1, RemoteControlChanged = 0x9;
        if (message == Destroy) RemoveMicrophoneSessionNotifications();
        else if (message == SessionChange && sessionId.ToInt64() == microphoneNotificationSession &&
            (reason == RemoteControlChanged || SessionAgentProtocol.WindowsSessionEventRevokesLease(reason.ToInt64())) &&
            microphoneLifetime is { IsCancellationRequested: false } pending)
        {
            microphoneTerminalStatus = "Microphone.LocalDesktopUnavailable";
            QueueMicrophoneStop(microphoneRequest);
            pending.Cancel();
        }
        return 0;
    }

    void RefreshMicrophoneMenu() => sessionToolbar?.SetMicrophoneSupport(sessionSupportsMicrophone,
        microphoneMuted && microphoneStatus == "Microphone.Active" ? "Microphone.Muted" : microphoneStatus,
        ToggleMicrophone, microphoneLifetime is not null, microphoneGain, microphoneMuted, AdjustMicrophone,
        microphoneDeviceId, SelectMicrophoneDevice, microphoneCapture,
        microphoneConnection?.MicrophoneUnavailable is not null);

    void SelectMicrophoneDevice(string? deviceId)
    {
        microphoneDeviceId = deviceId;
        microphoneCapture?.SelectDevice(deviceId);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    void AdjustMicrophone(double gain, bool muted)
    {
        microphoneGain = gain;
        microphoneMuted = muted;
        microphoneCapture?.SetGain(gain, muted);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    void ToggleMicrophone()
    {
        if (microphoneLifetime is { } pending)
        {
            if (sessionSupportsMicrophone) QueueMicrophoneStop(microphoneRequest);
            pending.Cancel();
            return;
        }
        if (microphoneConnection is not { } connection || session is not { } owner ||
            (!connection.SupportsMicrophone && connection.MicrophoneUnavailable is null)) return;
        microphoneOperation = StartMicrophone(connection, owner);
    }

    async Task StartMicrophone(SessionClient connection, CancellationTokenSource owner)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        microphoneLifetime = lifetime;
        long request = checked(++microphoneRequest);
        var reply = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        microphoneReply = reply;
        Interlocked.Exchange(ref microphoneReplySequence, request);
        microphoneStopQueued = false;
        microphoneTerminalStatus = null;
        string command = connection.SupportsMicrophone ? MicrophoneControl.Start : MicrophoneControl.QueryStatus;
        bool queued = false;
        string result = connection.SupportsMicrophone ? "Microphone.Off" : microphoneStatus;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            queued = outgoing.TryWrite(new(command, request));
            if (!queued) throw new IOException("Microphone request could not be queued");
            microphoneStatus = "Microphone.Starting";
            RefreshMicrophoneMenu();
            if (connection.SupportsMicrophone) RegisterMicrophoneSessionNotifications();
            var packet = await reply.Task.WaitAsync(TimeSpan.FromSeconds(30), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (packet.Kind == MicrophoneControl.Offer && connection.SupportsMicrophone)
                await MicrophoneCaptureWorker.RunForSession(connection, packet.Text!, microphoneDeviceId, MicrophoneProtocol.DefaultBitrate,
                    microphoneGain, microphoneMuted, capture =>
                    {
                        microphoneCapture = capture;
                        microphoneBitrate = new();
                        microphoneQueueDrops = 0;
                        capture.SelectDevice(microphoneDeviceId);
                        capture.SetGain(microphoneGain, microphoneMuted);
                        microphoneStatus = "Microphone.Active";
                        RefreshMicrophoneMenu();
                    }, lifetime.Token);
            else if (packet.Kind == MicrophoneControl.Status) result = StatusResource(packet.Text);
            else throw new InvalidDataException("Host offered microphone capture without negotiating support");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            result = error switch
            {
                UnauthorizedAccessException => "Microphone.Permission",
                WindowsSessionUnavailableException => "Microphone.LocalDesktopUnavailable",
                MicrophoneDeviceUnavailableException => "Microphone.DeviceUnavailable",
                System.Runtime.InteropServices.COMException { HResult: unchecked((int)0x80070005) } => "Microphone.Permission",
                TimeoutException => "Microphone.Timeout",
                _ => "Microphone.Failed"
            };
            ViewerSessionLog.Record("microphone-disabled", error);
        }
        finally
        {
            if (ReferenceEquals(microphoneLifetime, lifetime))
            {
                RemoveMicrophoneSessionNotifications();
                microphoneLifetime = null;
                microphoneReply = null;
                Interlocked.Exchange(ref microphoneReplySequence, 0);
                if (microphoneCapture is { } capture)
                {
                    var sent = capture.GetSendStatistics();
                    ViewerSessionLog.Record($"microphone_tx frames={sent.Frames} opus_bytes={sent.OpusBytes} queue_drops={sent.QueueDrops} stale_drops={sent.StaleDrops}");
                }
                microphoneCapture = null;
                microphoneBitrate = null;
                if (ReferenceEquals(session, owner) && !owner.IsCancellationRequested)
                {
                    if (queued && connection.SupportsMicrophone) QueueMicrophoneStop(request);
                    microphoneStatus = microphoneTerminalStatus ?? result;
                    RefreshMicrophoneMenu();
                }
            }
        }
    }

    async Task EndMicrophone()
    {
        microphoneConnection = null;
        microphoneLifetime?.Cancel();
        await microphoneOperation;
        microphoneOperation = Task.CompletedTask;
        sessionSupportsMicrophone = false;
        microphoneStatus = "Microphone.Unsupported";
    }

    void QueueMicrophoneStop(long request)
    {
        if (!microphoneStopQueued && session is { IsCancellationRequested: false })
            microphoneStopQueued = outgoing.TryWrite(new(MicrophoneControl.Stop, request));
    }

    void ObserveMicrophoneQuality(double roundTripMilliseconds)
    {
        if (microphoneCapture is not { } capture || microphoneBitrate is not { } bitrate) return;
        int previous = bitrate.Current;
        long queueDrops = capture.GetSendStatistics().QueueDrops;
        int next = bitrate.Observe(roundTripMilliseconds, senderBacklog: queueDrops > microphoneQueueDrops);
        microphoneQueueDrops = queueDrops;
        if (next != previous) capture.SetBitrate(next);
    }

    void HandleMicrophoneReply(Packet packet)
    {
        if (microphoneReply is not { } reply) return;
        if (MicrophoneControl.IsOffer(packet, microphoneRequest) || MicrophoneControl.IsStatus(packet, microphoneRequest))
        {
            if (!reply.TrySetResult(packet) && packet.Kind == MicrophoneControl.Status)
            {
                microphoneTerminalStatus ??= StatusResource(packet.Text);
                microphoneLifetime?.Cancel();
            }
        }
    }

    static string StatusResource(string? status) => status switch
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
