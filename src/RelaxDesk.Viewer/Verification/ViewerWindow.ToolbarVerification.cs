using System.Runtime.InteropServices;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    internal void VerifyMicrophoneSessionNotifications()
    {
        const uint sessionChange = 0x02B1;
        RegisterMicrophoneSessionNotifications();
        try
        {
            if (_microphoneNotificationHandle == 0)
                throw new InvalidOperationException("The test window could not register for Windows session notifications");
            nint notificationWindow = _microphoneNotificationHandle;
            nint localSession = (nint)_microphoneNotificationSession;
            foreach (int reason in new[] { 2, 4, 6, 7, 9, 11 })
            {
                using var pending = new CancellationTokenSource();
                _microphone.Lifetime = pending;
                _microphone.TerminalStatus = null;
                SendMessageW(notificationWindow, sessionChange, reason, localSession + 1);
                SendMessageW(notificationWindow, sessionChange, 8, localSession); // Unlock
                if (pending.IsCancellationRequested) throw new InvalidOperationException("An unrelated session or unlock canceled the microphone");
                SendMessageW(notificationWindow, sessionChange, reason, localSession);
                if (!pending.IsCancellationRequested || _microphone.TerminalStatus != "Microphone.LocalDesktopUnavailable")
                    throw new InvalidOperationException($"Session event {reason} did not stop the microphone");
                SendMessageW(notificationWindow, sessionChange, 8, localSession);
                if (!ReferenceEquals(_microphone.Lifetime, pending) || !pending.IsCancellationRequested)
                    throw new InvalidOperationException("Unlock restarted the microphone");
            }
            RemoveMicrophoneSessionNotifications();
            using var afterUnsubscribe = new CancellationTokenSource();
            _microphone.Lifetime = afterUnsubscribe;
            SendMessageW(notificationWindow, sessionChange, 7, localSession);
            if (afterUnsubscribe.IsCancellationRequested) throw new InvalidOperationException("Microphone notification remained subscribed");
            Console.WriteLine("PASS microphone HWND notification cancellation and unlock behavior (synthetic notifications)");
        }
        finally
        {
            _microphone.Lifetime = null;
            _microphone.TerminalStatus = null;
            RemoveMicrophoneSessionNotifications();
        }
    }
}
