using System.Runtime.InteropServices;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Viewer;

// UI-context owner. Only Accepts is called on the control reader.
internal sealed class ViewerMicrophone
{
    private Task _operation = Task.CompletedTask;
    private TaskCompletionSource<Packet>? _reply;
    private long _request;
    private long _replySequence;
    private bool _stopQueued;
    private MicrophoneBitrate? _bitrate;
    private long _queueDrops;
    private Func<Packet, bool>? _send;
    private CancellationToken _session;

    internal CancellationTokenSource? Lifetime { get; set; }
    internal string? TerminalStatus { get; set; }
    internal string Status { get; set; } = "Microphone.Unsupported";
    internal MicrophoneCaptureWorker? Capture { get; private set; }
    internal double Gain { get; private set; } = 1;
    internal bool Muted { get; private set; }
    internal string? DeviceId { get; private set; }

    internal void Select(string? device)
    {
        DeviceId = device;
        Capture?.SelectDevice(device);
    }

    internal void Adjust(double gain, bool muted)
    {
        Gain = gain;
        Muted = muted;
        Capture?.SetGain(gain, muted);
    }

    internal bool Accepts(Packet packet, SessionClient connection) =>
        MicrophoneControl.IsReply(packet, Interlocked.Read(ref _replySequence), connection.SupportsMicrophone,
            connection.MicrophoneUnavailable is not null);

    internal void Toggle(SessionClient connection, CancellationToken owner, Func<Packet, bool> send,
        Action changed, Action register, Action unregister, Action<string, Exception?>? log = null)
    {
        if (Lifetime is not null) { Stop(); return; }
        if (owner.IsCancellationRequested || !connection.SupportsMicrophone && connection.MicrophoneUnavailable is null) return;
        _send = connection.SupportsMicrophone ? send : null;
        _session = owner;
        _operation = StartMicrophone(connection, owner, send, changed, register, unregister, log);
    }

    internal void Stop(bool desktopLost = false)
    {
        if (Lifetime is not { IsCancellationRequested: false } pending) return;
        if (desktopLost) TerminalStatus = "Microphone.LocalDesktopUnavailable";
        QueueStop(_request);
        pending.Cancel();
    }

    internal async Task End()
    {
        Stop();
        await _operation;
        _operation = Task.CompletedTask;
        _send = null;
        Status = "Microphone.Unsupported";
    }

    private void QueueStop(long request)
    {
        if (!_stopQueued && !_session.IsCancellationRequested && _send is not null)
            _stopQueued = _send(new(MicrophoneControl.Stop, request));
    }

    private async Task StartMicrophone(SessionClient connection, CancellationToken owner,
        Func<Packet, bool> send, Action changed, Action register, Action unregister, Action<string, Exception?>? log)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner);
        Lifetime = lifetime;
        long request = checked(++_request);
        var reply = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reply = reply;
        Interlocked.Exchange(ref _replySequence, request);
        _stopQueued = false;
        TerminalStatus = null;
        string command = connection.SupportsMicrophone ? MicrophoneControl.Start : MicrophoneControl.QueryStatus;
        bool queued = false;
        string result = connection.SupportsMicrophone ? "Microphone.Off" : Status;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            queued = send(new(command, request));
            if (!queued) throw new IOException("Microphone request could not be queued");
            Status = "Microphone.Starting";
            changed();
            if (connection.SupportsMicrophone) register();
            var packet = await reply.Task.WaitAsync(TimeSpan.FromSeconds(30), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            switch (packet.Kind)
            {
                case MicrophoneControl.Offer when connection.SupportsMicrophone:
                    await MicrophoneCaptureWorker.RunForSession(connection, packet.Text!, DeviceId, MicrophoneProtocol.DefaultBitrate,
                        Gain, Muted, capture =>
                        {
                            Capture = capture;
                            _bitrate = new();
                            _queueDrops = 0;
                            capture.SelectDevice(DeviceId);
                            capture.SetGain(Gain, Muted);
                            Status = "Microphone.Active";
                            changed();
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
            log?.Invoke("microphone-disabled", error);
        }
        finally
        {
            if (ReferenceEquals(Lifetime, lifetime))
            {
                unregister();
                Lifetime = null;
                _reply = null;
                Interlocked.Exchange(ref _replySequence, 0);
                if (Capture is { } capture)
                {
                    var sent = capture.GetSendStatistics();
                    log?.Invoke($"microphone_tx frames={sent.Frames} opus_bytes={sent.OpusBytes} queue_drops={sent.QueueDrops} stale_drops={sent.StaleDrops}", null);
                }
                Capture = null;
                _bitrate = null;
                if (!owner.IsCancellationRequested)
                {
                    if (queued && connection.SupportsMicrophone) QueueStop(request);
                    Status = TerminalStatus ?? result;
                    changed();
                }
            }
        }
    }

    internal void ObserveQuality(double roundTripMilliseconds)
    {
        if (Capture is not { } capture || _bitrate is not { } bitrate) return;
        int previous = bitrate.Current;
        long queueDrops = capture.GetSendStatistics().QueueDrops;
        int next = bitrate.Observe(roundTripMilliseconds, senderBacklog: queueDrops > _queueDrops);
        _queueDrops = queueDrops;
        if (next != previous) capture.SetBitrate(next);
    }

    internal void HandleReply(Packet packet)
    {
        if (_reply is not { } reply) return;
        if (MicrophoneControl.IsOffer(packet, _request) || MicrophoneControl.IsStatus(packet, _request))
        {
            if (!reply.TrySetResult(packet) && packet.Kind == MicrophoneControl.Status)
            {
                TerminalStatus ??= StatusResource(packet.Text);
                Lifetime?.Cancel();
            }
        }
    }

    internal static string StatusResource(string? status) => status switch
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
