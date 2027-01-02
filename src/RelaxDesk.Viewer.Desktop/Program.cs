using RelaxDesk.Core.Localization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class Program : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["--version"]:
                Console.WriteLine(Core.BuildIdentity.Version);
                return 0;
            case ["--ice-runtime-check"]:
                Core.Transport.LibjuiceIceVideoPath.VerifyRuntime().GetAwaiter().GetResult();
                Console.WriteLine("PASS libjuice loopback gathering");
                return 0;
            case ["--h264-444-probe"]:
                return Windows.Media.H264444Codec.Probe(decode: true, CancellationToken.None) is null ? 1 : 0;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk.Viewer.Desktop");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "viewer-crash.log"), $"[{DateTimeOffset.Now:O}] {e.ExceptionObject}{Environment.NewLine}");
            }
            catch { }
        };
        if (args is ["--language", var code, .. var remaining])
        {
            if (!LocalizationManager.Current.SetLanguage(code, persist: false))
            {
                Console.Error.WriteLine("Unknown language code");
                return 2;
            }
            args = remaining;
        }
        if (args is ["--guest-direct-contracts"])
        {
            try
            {
                if (Environment.GetEnvironmentVariable("RELAXDESK_ICE_LIBRARY") is not null)
                    throw new InvalidOperationException("Remove the ICE override to test the packaged library");
                Windows.Verification.GuestDirectChecks.Run().GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args is ["--file-contracts"]) return DesktopFileContracts.Run().GetAwaiter().GetResult();
        if (args is ["--library-contracts"]) return DesktopLibraryContracts.Run();
        int result = AppBuilder.Configure<Program>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        return args is ["--render-smoke"] ? Environment.ExitCode : result;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is ["--weak-network", var weakHost, var weakProfile])
            {
                desktop.MainWindow = SessionWindow.WeakNetwork(desktop, weakHost, weakProfile);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (desktop.Args is ["--signin-handoff-contracts" or "--input-marker-contracts"])
            {
                desktop.MainWindow = SessionWindow.SignInContract(desktop, desktop.Args[0] == "--input-marker-contracts");
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (desktop.Args is not (["--hwnd-contracts" or "--fullscreen-ui-contracts" or "--file-ui-contracts" or "--input-ui-contracts" or "--saved-editor-contracts" or "--reconnect-gpu-contracts"] or ["--session-soak", _, _] or ["--viewer-replay", _, _] or ["--editor-snapshots", _] or ["--session-contracts" or "--session-udp-contracts" or "--session-cycles" or "--session-recovery-contracts", _]))
            {
                var request = desktop.Args is ["--render-smoke"]
                    ? System.Text.Json.JsonSerializer.Deserialize<SmokeRequest>(Console.ReadLine() ?? "") ?? throw new InvalidDataException()
                    : null;
                desktop.MainWindow = new SessionWindow(request, manager: request is null);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var video = new VideoHost();
            var window = new Window { Title = "RelaxDesk · Avalonia", Width = 960, Height = 600, Content = video };
            desktop.MainWindow = window;
            if (desktop.Args is ["--viewer-replay", var path, var hash])
            {
                window.WindowState = WindowState.FullScreen;
                var stop = new CancellationTokenSource();
                bool finished = false;
                window.Closing += (_, e) =>
                {
                    if (finished) return;
                    e.Cancel = true;
                    stop.Cancel();
                };
                window.Opened += async (_, _) =>
                {
                    int code = 0;
                    try
                    {
                        await Task.Delay(150, stop.Token);
                        var hwnd = video.Surface.Handle;
                        await Task.Factory.StartNew(() => Windows.Verification.ViewerReplay.Play(path, hash, hwnd, "avalonia", stop.Token),
                            stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine(error);
                        code = 1;
                    }
                    finally
                    {
                        finished = true;
                        stop.Dispose();
                        desktop.Shutdown(code);
                    }
                };
            }
            else
            {
                bool finished = false;
                window.Closing += (_, e) => e.Cancel = !finished;
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        if (desktop.Args is ["--session-soak", var soakHost, var seconds])
                            await DesktopSessionContracts.Soak(soakHost, window, video, int.Parse(seconds));
                        else if (desktop.Args is ["--fullscreen-ui-contracts"])
                            await SessionWindow.CheckSessionFullscreen();
                        else if (desktop.Args is ["--file-ui-contracts"])
                            await SessionWindow.CheckFileWindows();
                        else if (desktop.Args is ["--input-ui-contracts"])
                            await RemoteTextWindow.Verify(window);
                        else if (desktop.Args is ["--reconnect-gpu-contracts"])
                            await SessionWindow.CheckManager(reconnectGpu: true);
                        else if (desktop.Args is ["--session-cycles", var cycleHost])
                        {
                            window.Content = null;
                            window.Hide();
                            await DesktopSessionContracts.RunCycles(cycleHost);
                        }
                        else if (desktop.Args is ["--editor-snapshots", var directory])
                            await SessionWindow.RenderEditor(directory);
                        else if (desktop.Args is [var mode, var host])
                            await DesktopSessionContracts.Run(host, window, video.Surface, mode == "--session-udp-contracts",
                                mode == "--session-recovery-contracts");
                        else
                        {
                            if (desktop.Args is ["--saved-editor-contracts"]) await SessionWindow.CheckSavedEditor();
                            await CheckWindow(window, video);
                            Console.WriteLine("PASS Avalonia HWND, key routing, resize and destruction");
                        }
                        finished = true;
                        desktop.Shutdown(0);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine(error);
                        finished = true;
                        desktop.Shutdown(1);
                    }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint key, nint flags);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private static async Task CheckWindow(Window window, VideoHost video)
    {
        window.Activate();
        CheckMicrophoneNotifications(window);
        await MicrophoneDevices.Verify();
        SessionWindow.CheckTranslations();
        // Verify input before manager dialogs can transfer foreground ownership.
        window.Activate();
        var owner = window.TryGetPlatformHandle()!.Handle;
        await Task.Delay(350);
        for (int i = 0; GetForegroundWindow() != owner && i < 50; i++) await Task.Delay(100);
        if (GetForegroundWindow() != owner) throw new InvalidOperationException("Keyboard test window is not foreground");
        var surface = video.Surface;
        var hwnd = surface.Handle;
        if (!IsWindow(hwnd)) throw new InvalidOperationException("Missing child HWND");
        var width = Windows.Viewer.NativeVideoSurface.ClientSize(hwnd).Width;
        List<(int Key, bool Up)> keys = [];
        surface.Input = (key, up, _, _) => keys.Add((key, up));
        surface.FocusInput();
        if (!surface.OwnsKeyboard) throw new InvalidOperationException("Video surface did not acquire keyboard focus");
        SendMessageW(hwnd, 0x100, 65, 0x1e0001);
        SendMessageW(hwnd, 0x101, 65, unchecked((int)0xc01e0001));
        if (!keys.SequenceEqual([(65, false), (65, true)])) throw new InvalidOperationException($"Key events {keys.Count}");
        surface.Input = null;
        await SessionWindow.CheckManager();
        window.Width -= 120;
        await Task.Delay(250);
        if (Windows.Viewer.NativeVideoSurface.ClientSize(hwnd).Width >= width) throw new InvalidOperationException("Resize failed");
        window.Content = null;
        await Task.Delay(250);
        if (surface.Handle != 0 || IsWindow(hwnd)) throw new InvalidOperationException("Child still attached");
    }

    private static void CheckMicrophoneNotifications(Window window)
    {
        var monitor = new DesktopMicrophoneMonitor();
        var microphone = new Windows.Viewer.ViewerMicrophone();
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? throw new IOException("Missing session HWND");
        var id = (nint)(Windows.Session.WindowsSessionAccess.Read().SessionId ?? throw new IOException("Missing session"));
        const int change = 0x02B1;
        monitor.Start(window, microphone);
        try
        {
            foreach (var reason in new[] { 2, 4, 6, 7, 9, 11 })
            {
                using var pending = new CancellationTokenSource();
                microphone.Lifetime = pending;
                microphone.TerminalStatus = null;
                SendMessageW(hwnd, change, reason, id + 1);
                SendMessageW(hwnd, change, 8, id);
                if (pending.IsCancellationRequested) throw new IOException("Unrelated notification stopped the microphone");
                SendMessageW(hwnd, change, reason, id);
                SendMessageW(hwnd, change, 8, id);
                if (!pending.IsCancellationRequested || microphone.TerminalStatus != "Microphone.LocalDesktopUnavailable")
                    throw new IOException("Microphone was not revoked");
            }
        }
        finally { monitor.Stop(); }
        using var detached = new CancellationTokenSource();
        microphone.Lifetime = detached;
        SendMessageW(hwnd, change, 7, id);
        if (detached.IsCancellationRequested) throw new IOException("Stale microphone hook");
        Console.WriteLine("PASS Avalonia microphone session revocation, unlock and unsubscription without capture");
    }
}
