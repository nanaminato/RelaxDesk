using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RelaxDesk.Core.Connection;
using RelaxDesk.HostShell.Connection;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Verification;

internal static class RecoveryVerification
{
    private sealed class PauseClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static void VerifyLocalInputPause()
    {
        const int f11 = 0x7A, f12 = 0x7B;
        var clock = new PauseClock();
        using var hooks = new LocalInputHooks(TimeSpan.FromSeconds(60), () => { }, () => { }, clock);
        if (hooks.SuppressKey(f11, true, true, () => false) ||
            hooks.SuppressKey(f11, true, false, () => true) || hooks.SuppressesPhysicalInput)
            throw new IOException("Synthetic F11 or a held key armed the physical pause");
        if (!hooks.SuppressKey(f11, true, false, () => false) || !hooks.SuppressesPhysicalInput ||
            hooks.SuppressKey(f12, true, true, () => false) || !hooks.SuppressesPhysicalInput ||
            !hooks.SuppressKey(f12, true, false, () => false) || hooks.SuppressesPhysicalInput)
            throw new IOException("Physical F11/F12 did not establish and revoke the input pause");
        using var expires = new LocalInputHooks(TimeSpan.FromSeconds(60), () => { }, () => { }, clock);
        if (!expires.SuppressKey(f11, true, false, () => false)) throw new IOException("Input pause did not arm");
        clock.Milliseconds += 60_000;
        if (!expires.Expired || expires.SuppressKey(f11, true, false, () => false))
            throw new IOException("The physical pause expired but still suppressed or accepted confirmation");
        Console.WriteLine("PASS local input pause policy: injected keys, held inputs, physical confirmation, revocation and expiration (simulated events)");
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    public static void Run(Application app,string host)
    {
        var window=new HostWindow(Path.GetFullPath(host)){ShowActivated=false};
        async Task Until(Func<bool> predicate){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));while(!predicate())await Task.Delay(20,timeout.Token);}
        int Port(){var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();return port;}
        window.Loaded+=async(_,_)=>
        {
            try
            {
                VerifyLocalInputPause();
                if(window.Host.Running||window.RestartPending)throw new IOException("Default startup shared without user action");
                var desktop = new WindowsSessionSnapshot(10, 0, true, "Default", "Default", ConsoleSessionId:10);
                var current = desktop;
                window.ReadRecoveryDesktop = () => current;
                int port=Port();
                await window.StartSharing("127.0.0.1",port,"test-hardware");await Until(()=>window.Status=="等待连接");
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                for(int attempt=0;attempt<3;attempt++)
                {
                    int generation=window.Host.Generation;
                    if(attempt==0)current=desktop with {InputDesktop=null,InputDesktopOpenError=5};
                    window.Host.TerminateForVerification();
                    if(attempt==0)
                    {
                        await Until(()=>window.RestartPending);
                        await Task.Delay(1350,timeout.Token);
                        if(window.Host.Running||!window.RestartPending)throw new IOException("Restart launched on a secure desktop or dropped sharing intent");
                        current=desktop;
                    }
                    await Until(()=>window.Host.Generation>generation&&window.Status=="等待连接"&&!window.RestartPending);
                    using var viewer=new SessionClient();var connected=viewer.ConnectByApproval("127.0.0.1",port,timeout.Token);
                    await Until(()=>window.RequestVisible);if(connected.IsCompleted)throw new IOException("Recovery replayed approval");
                    await window.Decide(true);await connected;var frame=await viewer.Video.Read(timeout.Token);
                    if(frame.Data.Length==0)throw new IOException("Recovered media absent");
                    viewer.Dispose();await Until(()=>window.Status=="等待连接");
                }
                window.Host.TerminateForVerification();await window.Host.Finished;await Task.Delay(1500);
                if(window.Host.Running||window.RestartPending)throw new IOException("Recovery budget replenished");
                await window.StartSharing("127.0.0.1",port,"test-hardware");await Until(()=>window.Status=="等待连接");
                window.Host.TerminateForVerification();await Until(()=>window.RestartPending);
                if(window.DisplayConfigurationEnabled)throw new IOException("Backoff permitted scope mutation");
                bool blocked=false;try{await window.SelectFileRoot(Path.GetTempPath());}catch(InvalidOperationException){blocked=true;}
                if(!blocked)throw new IOException("Backoff permitted file scope mutation");
                if (!Equals(window.SharingAction.ToolTip, "Ctrl+Alt+Shift+Esc"))
                    throw new IOException("Stop sharing shortcut could not be registered on the verification desktop");
                SendMessageW(new WindowInteropHelper(window).Handle, HostWindow.HotKeyMessage,
                    HostWindow.StopSharingHotKeyId, 0);
                await Until(()=>!window.RestartPending);await Task.Delay(1300);
                if(window.Host.Running||window.Status!="已停止共享"||window.SharingAction.ToolTip is not null)
                    throw new IOException("Stop shortcut did not cancel recovery and release its registration");
                Console.WriteLine("PASS WPF worker recovery: three bounded child restarts, fresh TLS approval/media, budget exhaustion and shortcut cancellation. Synthetic capture, desktop snapshots and WM_HOTKEY.");
            }
            catch(Exception e){Console.Error.WriteLine(e);Environment.ExitCode=1;}
            finally{await window.StopSharing();window.Close();}
        };
        app.Run(window);
    }
}
