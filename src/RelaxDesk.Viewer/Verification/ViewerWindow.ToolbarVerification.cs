using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Session;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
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
                _microphoneLifetime = pending;
                _microphoneTerminalStatus = null;
                SendMessageW(notificationWindow, sessionChange, reason, localSession + 1);
                SendMessageW(notificationWindow, sessionChange, 8, localSession); // Unlock
                if (pending.IsCancellationRequested) throw new InvalidOperationException("An unrelated session or unlock canceled the microphone");
                SendMessageW(notificationWindow, sessionChange, reason, localSession);
                if (!pending.IsCancellationRequested || _microphoneTerminalStatus != "Microphone.LocalDesktopUnavailable")
                    throw new InvalidOperationException($"Session event {reason} did not stop the microphone");
                SendMessageW(notificationWindow, sessionChange, 8, localSession);
                if (!ReferenceEquals(_microphoneLifetime, pending) || !pending.IsCancellationRequested)
                    throw new InvalidOperationException("Unlock restarted the microphone");
            }
            RemoveMicrophoneSessionNotifications();
            using var afterUnsubscribe = new CancellationTokenSource();
            _microphoneLifetime = afterUnsubscribe;
            SendMessageW(notificationWindow, sessionChange, 7, localSession);
            if (afterUnsubscribe.IsCancellationRequested) throw new InvalidOperationException("Microphone notification remained subscribed");
            Console.WriteLine("PASS microphone HWND notification cancellation and unlock behavior (synthetic notifications)");
        }
        finally
        {
            _microphoneLifetime = null;
            _microphoneTerminalStatus = null;
            RemoveMicrophoneSessionNotifications();
        }
    }
}
