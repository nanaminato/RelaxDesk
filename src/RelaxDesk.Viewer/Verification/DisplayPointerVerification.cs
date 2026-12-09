using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyDisplayPointerInput(Application app)
    {
        const long generation = 1;
        var owner = new ViewerWindow { Topmost = true };
        using var lifetime = new CancellationTokenSource();
        owner.Loaded += async (_, _) =>
        {
            try
            {
                owner._session = lifetime;
                owner._inputVersion = InputProtocol.Version;
                owner._inputAuthorized = true;
                owner._viewportInputReady = true;
                owner._preferences = owner._preferences with { WindowsShortcuts = WindowsShortcutMode.Remote };
                owner.LocalKeyDownOverride = key => key is 0xA0 or 0xA2;

                foreach (bool independent in new[] { false, true })
                foreach (bool gpu in new[] { false, true })
                {
                    int width = independent ? 3840 : 640;
                    int height = independent ? 2160 : 360;
                    var display = new DisplayInfo("primary", new(0, 0, width, height), 0, 96, 96, true, false);
                    var extension = new DisplayInfo("extension", new(width, 0, width, height), 0, 96, 96, false, false);
                    DisplayInfo[] displays = [display, extension];
                    var info = independent
                        ? new DisplaySessionInfo(displays, ["primary", "extension"], "primary", generation)
                        : new DisplaySessionInfo(displays, ["primary", "extension", "all"], "all", generation);
                    owner._displaySession = new(info);
                    owner._displaySession.Presented(generation);
                    owner._videoSettingsSession = independent ? new(VideoSettingsProtocol.Default) : null;
                    owner._videoSettingsSession?.Presented(new(MediaCodec.H264, 1, 0, width, height, true, false,
                        0, 0, [], [], generation, VideoSettingsProtocol.Default.Generation));
                    var regions = independent ? DisplayWindowLayout.CalculateIndependent(info) : DisplayWindowLayout.Calculate(info);
                    var blank = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
                    owner.OpenDisplayWindow(regions.Single(region => region.DisplayId == extension.Id), gpu ? null : blank, independent);
                    var view = Enumerable.Single<ViewerWindow.DisplayWindow>(owner._displayWindows);
                    view.IndependentFrame = independent;
                    view.IndependentVideoGeneration = owner.CurrentIndependentVideoGeneration;
                    await Activate(view.Window);
                    Require(owner.DisplayWindowInputReady(view) && !owner.IsActive, "Only the display window must be active");
                    Drain();

                    Require(owner.PreparePointerModifiers(keepHeld: true) is null && owner._outgoing.Depth == 0,
                        "The inactive primary window must not send modifiers");
                    view.Surface.Focus();
                    view.Native?.FocusInput();
                    var win = new MSG { hwnd = view.Native?.Handle ?? view.Handle, message = 0x100, wParam = 0x5B };
                    _ = ComponentDispatcher.RaiseThreadMessage(ref win);
                    win.message = 0x101;
                    _ = ComponentDispatcher.RaiseThreadMessage(ref win);
                    Require(owner._outgoing.Depth == 0, "The display window must leave Win on the local desktop");

                    SendPointer(view);
                    var press = Drain();
                    Require(press.Length >= 4 && press[0].Input is { Kind: "move" } &&
                        press[1].Input is { Kind: "key", VirtualKey: 0xA0, Up: false } &&
                        press[2].Input is { Kind: "key", VirtualKey: 0xA2, Up: false } &&
                        (gpu ? press[3].Input is { Kind: "button", Button: 1, Up: false }
                             : press[3].Input is { Kind: "wheel", WheelX: 120 }),
                        "The display window must send Shift and Ctrl before the pointer action");
                    Require(press.All(packet => packet.DisplayGeneration == generation &&
                        packet.DisplayId == (independent ? extension.Id : null)), "Pointer and modifiers must share the display scope");

                    SendPointer(view);
                    Require(Drain().All(packet => packet.Input is not { Kind: "key" }),
                        "A second pointer action must not repeat a held modifier");
                    if (independent) await VerifyVideoChange(view);
                    await Activate(owner);
                    var releases = Drain().Where(packet => packet.Input is { Kind: "key", Up: true }).ToArray();
                    Require(releases.Length == 2 && releases.Select(packet => packet.Input!.VirtualKey).Order().SequenceEqual([0xA0, 0xA2]),
                        "Deactivation must release each forwarded modifier exactly once");
                    SendPointer(view);
                    Require(owner._outgoing.Depth == 0, "Background display input must be ignored");

                    view.Window.Close();
                    Console.WriteLine($"PASS {(independent ? "independent" : "shared")} {(gpu ? "GPU" : "bitmap")} window: local Win, pointer modifiers, focus release and background input");
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                owner.LocalKeyDownOverride = null;
                owner.CloseDisplayWindows();
                owner._session = null;
                owner.Close();
            }
        };
        app.Run(owner);

        async Task VerifyVideoChange(ViewerWindow.DisplayWindow view)
        {
            var model = owner._videoSettingsSession!;
            var hostVideo = new HostVideoSettings();
            int previous = model.Current.Generation;
            owner.SendRich(new("button", Button: 1));
            Require(Drain() is [{ Input: { Kind: "button", Button: 1, Up: false } }], "A delivered button must be held before settings change");
            Packet acknowledgement;
            if (view.Native is not null)
                acknowledgement = hostVideo.CommitFallback(hostVideo.Current, EncoderFallbackReason.HardwareFailed);
            else
            {
                var requested = model.Request(15, model.Current.Bitrate);
                long sequence = ++owner._sequence;
                model.BindRequestSequence(sequence);
                hostVideo.Request(new(VideoSettingsProtocol.RequestKind, sequence,
                    VideoVersion: VideoSettingsProtocol.Version, VideoSettings: requested));
                acknowledgement = hostVideo.Commit(hostVideo.Pending!);
            }
            owner.ReceiveVideoSettings(acknowledgement, lifetime.Token);
            Require(view.IndependentFrame && !owner.DisplayWindowInputReady(view) &&
                !owner.CanPresentIndependentFrame(view, generation, previous), "Acknowledgement must gate input and delayed frames from the previous generation");
            owner.SendPointerMove(32000, 32000);
            owner.SendRich(new("button", Button: 2));
            Require(owner._outgoing.Depth == 0, "The previous generation must not send fresh input");

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var releases = Drain();
            Require(releases.Length == 3 &&
                releases.Count(packet => packet.Input is { Kind: "key", Up: true }) == 2 &&
                releases.Count(packet => packet.Input is { Kind: "button", Button: 1, Up: true }) == 1 &&
                releases.All(packet => packet.DisplayId is null && packet.DisplayGeneration == generation) &&
                owner._richHeld.Count == 0, "Previously held inputs must release without a retired display binding");

            view.IndependentVideoGeneration = model.Current.Generation;
            view.IndependentFrame = false;
            SendPointer(view);
            Require(owner._outgoing.Depth == 0 && owner.CanPresentIndependentFrame(view, generation, model.Current.Generation),
                "Binding a new stream must wait for its first submission before enabling input");
            view.IndependentFrame = true;
            owner.RefreshIndependentDisplaySettings(previous);
            SendPointer(view);
            Require(Drain().Count(packet => packet.Input is { Kind: "key", Up: false }) == 2,
                "Input must resume in the original window after the new generation presents");
            Console.WriteLine($"PASS independent {(view.Native is null ? "bitmap settings acknowledgement" : "GPU runtime fallback")}: stale input blocked, held input released, fresh frame restores input");
        }

        static async Task Activate(Window window)
        {
            window.Activate();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(window.IsActive && ViewerWindow.GetForegroundWindow() == new WindowInteropHelper(window).Handle,
                "The owned verification window did not become foreground");
        }

        static void SendPointer(ViewerWindow.DisplayWindow view)
        {
            var center = new Point(view.Surface.ActualWidth / 2, view.Surface.ActualHeight / 2);
            if (view.Native is { } native)
            {
                var dpi = VisualTreeHelper.GetDpi(native);
                nint client = PackPoint((int)(center.X * dpi.DpiScaleX), (int)(center.Y * dpi.DpiScaleY));
                KeyboardFocusVerification.SendMessage(native.Handle, 0x201, 1, client);
                KeyboardFocusVerification.SendMessage(native.Handle, 0x202, 0, client);
                return;
            }

            var screen = view.Surface.PointToScreen(center);
            var scroll = new MSG { hwnd = view.Handle, message = 0x20E, wParam = 120 << 16, lParam = PackPoint((int)screen.X, (int)screen.Y) };
            _ = ComponentDispatcher.RaiseThreadMessage(ref scroll);
        }

        static nint PackPoint(int x, int y) => (nint)((y & 0xFFFF) << 16 | (x & 0xFFFF));
        Packet[] Drain()
        {
            var packets = new List<Packet>();
            while (owner._outgoing.TryRead(out var packet)) packets.Add(packet!);
            return packets.ToArray();
        }

        static void Require(bool result, string message)
        {
            if (!result) throw new IOException(message);
        }
    }
}
