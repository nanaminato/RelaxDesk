using RelaxDesk.Windows.Viewer;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private SessionClient? _microphoneConnection;
    private readonly ViewerMicrophone _microphone = new();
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
                                    _microphone.Lifetime is { IsCancellationRequested: false }:
                _microphone.Stop(desktopLost: true);
                break;
        }
        return 0;
    }

    private void RefreshMicrophoneMenu() => _sessionToolbar?.SetMicrophoneSupport(_sessionSupportsMicrophone,
        _microphoneMuted && _microphone.Status == "Microphone.Active" ? "Microphone.Muted" : _microphone.Status,
        ToggleMicrophone, _microphone.Lifetime is not null, _microphoneGain, _microphoneMuted, AdjustMicrophone,
        _microphoneDeviceId, SelectMicrophoneDevice, _microphone.Capture,
        _microphoneConnection?.MicrophoneUnavailable is not null);

    private void SelectMicrophoneDevice(string? deviceId)
    {
        _microphoneDeviceId = deviceId;
        _microphone.Select(deviceId);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    private void AdjustMicrophone(double gain, bool muted)
    {
        _microphoneGain = gain;
        _microphoneMuted = muted;
        _microphone.Adjust(gain, muted);
        SavePreferences();
        RefreshMicrophoneMenu();
    }

    private void ToggleMicrophone()
    {
        if (_microphoneConnection is not { } connection || _session is not { } owner) return;
        if (_microphone.Lifetime is null)
        {
            _microphone.Select(_microphoneDeviceId);
            _microphone.Adjust(_microphoneGain, _microphoneMuted);
        }
        _microphone.Toggle(connection, owner.Token, packet => _outgoing.TryWrite(packet), RefreshMicrophoneMenu,
            RegisterMicrophoneSessionNotifications, RemoveMicrophoneSessionNotifications, (message, error) =>
            {
                if (error is null) ViewerSessionLog.Record(message);
                else ViewerSessionLog.Record(message, error);
            });
    }

    private async Task EndMicrophone()
    {
        _microphoneConnection = null;
        await _microphone.End();
        _sessionSupportsMicrophone = false;
    }
}
