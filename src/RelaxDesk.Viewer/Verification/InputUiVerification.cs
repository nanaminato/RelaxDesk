using RelaxDesk.Windows.Viewer;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.SharedUI;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Input;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyInputUi(Application app)
    {
        var window=new ViewerWindow{ShowActivated=false};int count=0;
        void Check(bool result, string? message = null){if(!result)throw new IOException(message ?? $"Viewer input contract {count+1} failed");count++;}
        window.Loaded+=async(_,_)=>
        {
            TextInputWindow? dialog=null;
            try
            {
                foreach (var mode in Enum.GetValues<WindowsShortcutMode>())
                {
                    Check(RedirectWindowsShortcuts(mode, false) == (mode == WindowsShortcutMode.Remote));
                    Check(RedirectWindowsShortcuts(mode, true) == (mode != WindowsShortcutMode.Local));
                }
                Check(new ViewerPreferences().WindowsShortcuts == WindowsShortcutMode.FullScreenOnly);
                Check(RemoteKeyboardKeys.IsWindowsShortcut(0x5B, false, false, false));
                Check(RemoteKeyboardKeys.IsWindowsShortcut(0x45, true, false, false));
                Check(RemoteKeyboardKeys.IsWindowsShortcut(0x09, false, true, false));
                Check(RemoteKeyboardKeys.IsWindowsShortcut(0x73, false, true, false));
                Check(!RemoteKeyboardKeys.IsWindowsShortcut(0x43, false, false, true));
                Check(MemoryExtensions.SequenceEqual(window.RequestedFeatures(), SessionCapabilities.All));
                using var lifetime=new CancellationTokenSource();window._session=lifetime;window._inputVersion=2;
                window.SendRawKey(65,(nint)((30L<<16)|1),false);Check(window._outgoing.Depth==0);
                window._inputAuthorized=true;
                window.SendRawKey(65,(nint)((30L<<16)|1),false);Check(window._outgoing.Depth==0);
                // Isolated non-injecting adapter fixture: authorize a submitted
                // viewport independently of the renderer tests.
                window._viewportInputReady=true;
                var windowsKey = new KeyboardHookData { VirtualKey = 0x5B, ScanCode = 0x5B, Flags = ExtendedKey };
                window.LocalKeyDownOverride = _ => true;
                Check(!window.RedirectFullscreenKey(0x100, windowsKey, canRedirect: true) &&
                    !window.RedirectFullscreenKey(0x101, windowsKey, canRedirect: true) && window._outgoing.Depth == 0);
                window.LocalKeyDownOverride = _ => false;
                Check(window.RedirectFullscreenKey(0x100, windowsKey, canRedirect: true));
                Check(window._outgoing.TryRead(out var routed) && routed?.Input is { VirtualKey: 0x5B, Up: false });
                var altScreen = window._fullScreen;
                window.ToggleFullScreen();
                Check(window._fullScreen != altScreen && window._outgoing.TryRead(out routed) &&
                    routed?.Input is { VirtualKey: 0x5B, Up: true });
                Check(window.RedirectFullscreenKey(0x100, windowsKey, canRedirect: true) &&
                    window.RedirectFullscreenKey(0x101, windowsKey, canRedirect: true) && window._outgoing.Depth == 0);
                window.ToggleFullScreen();
                window._viewportInputReady = true; // Stand in for the first presented frame after the mode switch.
                Check(window.RedirectFullscreenKey(0x100, windowsKey, canRedirect: true));
                Check(window._outgoing.TryRead(out routed) && routed?.Input is { VirtualKey: 0x5B, Up: false });
                Check(window.RedirectFullscreenKey(0x101, windowsKey, canRedirect: false));
                Check(window._outgoing.TryRead(out routed) && routed?.Input is { VirtualKey: 0x5B, Up: true } &&
                    window._outgoing.Depth == 0 && window._richHeld.Count == 0);
                window.LocalKeyDownOverride = null;
                window.SendRawKey(0x11,(nint)((29L<<16)|(1L<<24)|1),false);
                Check(window._outgoing.TryRead(out var key)&&key?.Input is{VirtualKey:0xA3,ScanCode:29,Extended:true,Up:false});
                Check(window._richHeld.Count==1);
                window.SendRawKey(0x11,(nint)((29L<<16)|(1L<<24)|(1L<<30)|65),false);
                int repeats=0;while(window._outgoing.TryRead(out var repeat)){Check(repeat!.Input!.Repeat);repeats+=repeat.Input.RepeatCount;}
                Check(repeats==65&&window._richHeld.Count==1);
                window.SendRich(new("button",Button:5));window.ReleaseMouseButtons();
                Check(window._richHeld.Count==1);Check(window._outgoing.TryRead(out var button)&&button!.Input is{Button:5,Up:false});Check(window._outgoing.TryRead(out button)&&button!.Input is{Button:5,Up:true});
                window.ReleaseHeldInputs();Check(window._richHeld.Count==0);Check(window._outgoing.TryRead(out key)&&key!.Input is{VirtualKey:0xA3,ScanCode:29,Extended:true,Up:true});
                window.SendRich(new("wheel",WheelX:-7,WheelY:19));Check(window._outgoing.TryRead(out var wheel)&&wheel!.Input is{WheelX:-7,WheelY:19});
                // Pointer modifier synchronization: pre-held Ctrl/Shift/Alt must be forwarded
                // before clicks/wheels without duplicating already-held modifiers, and temporary
                // sync (when focus cannot be owned) must release in reverse order.
                var localModifiers = new HashSet<int> { 0xA0, 0xA2 };
                window.LocalKeyDownOverride = localModifiers.Contains;
                try
                {
                    var keepCleanup = window.SynchronizePointerModifiers(keepHeld: true);
                    Check(keepCleanup is null && window._richHeld.IsKeyHeld(0xA0) && window._richHeld.IsKeyHeld(0xA2));
                    Check(window._outgoing.TryRead(out key) && key!.Input is { Kind: "key", VirtualKey: 0xA0, ScanCode: 0x2A, Extended: false, Up: false });
                    Check(window._outgoing.TryRead(out key) && key!.Input is { Kind: "key", VirtualKey: 0xA2, ScanCode: 0x1D, Extended: false, Up: false });
                    // Already held modifiers must not emit duplicate key-downs.
                    Check(window.SynchronizePointerModifiers(keepHeld: true) is null && window._outgoing.Depth == 0);
                    // Adding a new modifier while unfocused wraps only the newly synced modifier.
                    localModifiers.Add(0xA5);
                    var tempCleanup = window.SynchronizePointerModifiers(keepHeld: false);
                    Check(tempCleanup is not null && window._richHeld.IsKeyHeld(0xA5));
                    Check(window._outgoing.TryRead(out key) && key!.Input is { Kind: "key", VirtualKey: 0xA5, ScanCode: 0x38, Extended: true, Up: false });
                    tempCleanup!();
                    Check(!window._richHeld.IsKeyHeld(0xA5) && window._richHeld.IsKeyHeld(0xA0) && window._richHeld.IsKeyHeld(0xA2));
                    Check(window._outgoing.TryRead(out key) && key!.Input is { Kind: "key", VirtualKey: 0xA5, ScanCode: 0x38, Extended: true, Up: true });
                    window.ReleaseHeldInputs();
                    while (window._outgoing.TryRead(out _)) { }
                    // Legacy input version temporary modifier sync & release.
                    window._inputVersion = 0;
                    localModifiers.Clear();
                    localModifiers.Add(0xA1);
                    localModifiers.Add(0xA4);
                    var legacyCleanup = window.SynchronizePointerModifiers(keepHeld: false);
                    Check(legacyCleanup is not null && window._heldInputs.Contains(0xA1) && window._heldInputs.Contains(0xA4));
                    Check(window._outgoing.TryRead(out key) && key!.Kind == "input" && key.Code == 0xA1 && !key.Up);
                    Check(window._outgoing.TryRead(out key) && key!.Kind == "input" && key.Code == 0xA4 && !key.Up);
                    legacyCleanup!();
                    Check(!window._heldInputs.Contains(0xA1) && !window._heldInputs.Contains(0xA4));
                    Check(window._outgoing.TryRead(out key) && key!.Kind == "input" && key.Code == 0xA4 && key.Up);
                    Check(window._outgoing.TryRead(out key) && key!.Kind == "input" && key.Code == 0xA1 && key.Up);
                    window._inputVersion = InputProtocol.Version;
                }
                finally { window.LocalKeyDownOverride = null; }
                window.Send(0,false,17,21);window.Send(0,false,29,32);window.Send(256,false);window.Send(0,false,44,55);
                Check(window._outgoing.Depth==3);Check(window._outgoing.TryRead(out var move)&&move!.Input is{Kind:"move",X:29,Y:32});Check(window._outgoing.TryRead(out button)&&button!.Input is{Button:1,Up:false});Check(window._outgoing.TryRead(out move)&&move!.Input is{Kind:"move",X:44,Y:55});
                window.ResetInputState();Check(!window._inputAuthorized&&window._inputVersion==0&&window._richHeld.Count==0);
                window.Send(65,false);Check(window._outgoing.Depth==0);
                window._inputAuthorized=true;window.Send(65,false);Check(window._outgoing.TryRead(out key)&&key!.Kind=="input"&&key.Code==65);window.ReleaseHeldInputs();while(window._outgoing.TryRead(out _)){}
                window._inputVersion=2;
                var texts=new List<string>();dialog=new TextInputWindow(window,text=>{texts.Add(text);return true;});dialog.Show();
                Check(!dialog.Submit.IsEnabled);
                Check(dialog.SendClipboard.Visibility == Visibility.Collapsed, "No write action without negotiated receipts");
                dialog.Editor.Text="draft";Check(dialog.Submit.IsEnabled&&texts.Count==0);
                var composition=new TextComposition(InputManager.Current,dialog.Editor,"candidate");
                dialog.Editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,composition){RoutedEvent=TextCompositionManager.PreviewTextInputStartEvent});
                Check(dialog.Composing&&!dialog.Submit.IsEnabled);
                dialog.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(texts.Count==0);
                dialog.Editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,composition){RoutedEvent=TextCompositionManager.PreviewTextInputUpdateEvent});Check(dialog.Composing);
                dialog.Editor.Text="中文 日本語 😀\r\n";
                dialog.Editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,new TextComposition(InputManager.Current,dialog.Editor,"中文")){RoutedEvent=TextCompositionManager.PreviewTextInputEvent});
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!dialog.Composing&&dialog.Submit.IsEnabled&&texts.Count==0);
                dialog.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(texts.Count==1&&texts[0]=="中文 日本語 😀\r\n"&&dialog.Editor.Text.Length==0);
                dialog.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(texts.Count==1);
                dialog.Editor.Text="unsent";dialog.Close();Check(dialog.Editor.Text.Length==0&&texts.Count==1);dialog=null;
                foreach (var result in new[] { ClipboardWriteResult.Written, ClipboardWriteResult.Rejected, ClipboardWriteResult.Unknown })
                {
                    var reply = new TaskCompletionSource<ClipboardWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    int requests = 0;
                    dialog = new TextInputWindow(window, (_, _) => true, sendClipboard: value =>
                    {
                        Check(value == "snapshot" && ++requests == 1);
                        return reply.Task;
                    });
                    dialog.Show();
                    dialog.Editor.Text = "snapshot";
                    dialog.SendClipboard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    dialog.Editor.Text = "new draft";
                    Check(!dialog.SendClipboard.IsEnabled &&
                        LocalizedText.KeyOf(dialog.ClipboardHint, TextBlock.TextProperty) == "Ui.TextInputWindow.ClipboardSending");
                    reply.SetResult(result);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(dialog.SendClipboard.IsEnabled && dialog.Editor.Text == "new draft" && requests == 1);
                    Check(LocalizedText.KeyOf(dialog.ClipboardHint, TextBlock.TextProperty) == "Ui.TextInputWindow." +
                        (result == ClipboardWriteResult.Written ? "ClipboardSent" :
                         result == ClipboardWriteResult.Rejected ? "ClipboardRejected" : "ClipboardUnknown"));
                    dialog.Close();
                }
                window._supportsTextInjectionPolicy = true;
                window.OpenTextInput();
                dialog = window._textInput!;
                string? Hint() => LocalizedText.KeyOf(dialog.hint, TextBlock.TextProperty);
                long SubmitText()
                {
                    dialog.Editor.Text = "sample";
                    dialog.Submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return window._sequence;
                }
                long first = SubmitText();
                window.ShowTextStatus(lifetime, first, TextInjectionProtocol.StatusUnicodeFallback);
                Check(Hint() == "Ui.TextInputWindow.StatusUnicodeFallback");
                long second = SubmitText();
                window.ShowTextStatus(lifetime, first, TextInjectionProtocol.StatusRejected);
                using (var old = new CancellationTokenSource())
                    window.ShowTextStatus(old, second, TextInjectionProtocol.StatusRejected);
                Check(Hint() == "Ui.TextInputWindow.StatusUnknown");
                window.ShowTextStatus(lifetime, second, TextInjectionProtocol.StatusScancode);
                window.ShowTextStatus(lifetime, second, TextInjectionProtocol.StatusPartial);
                Check(Hint() == "Ui.TextInputWindow.StatusScancode");
                long closedSequence = SubmitText();
                dialog.Close();
                window.OpenTextInput();
                dialog = window._textInput!;
                string initialHint = dialog.hint.Text;
                window.ShowTextStatus(lifetime, closedSequence, TextInjectionProtocol.StatusRejected);
                Check(initialHint.Length > 0 && dialog.hint.Text == initialHint);
                dialog.Close();
                dialog = null;
                while (window._outgoing.TryRead(out _)) { }
                window.OpenTextInput();Check(window._textInput is not null);window._textInput!.Editor.Text="do not replay";
                window.ResetInputState();Check(window._textInput is null&&!window._inputAuthorized);
                Check(KeyboardFocusVerification.RejectsBackgroundPointer(window));
                var probe = new DesktopInputProbe(new(false, false, 0x2000)) { Owner = window };
                try
                {
                    probe.Show();
                    var source = PresentationSource.FromVisual(probe) ?? throw new IOException("Input target did not create an HWND");
                    probe.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F7) { RoutedEvent = PreviewKeyDownEvent });
                    probe.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F8) { RoutedEvent = PreviewKeyDownEvent });
                    probe.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F8) { RoutedEvent = PreviewKeyUpEvent });
                    probe.Target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = PreviewMouseLeftButtonDownEvent });
                    probe.Target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = PreviewMouseLeftButtonUpEvent });
                    Check(probe.Result == new DesktopInputProbeResult(false, 0x2000, 1, 1, 1, 1));
                }
                finally { probe.Close(); }
                var latencyTarget = new InputLatencyTarget { Owner = window, ShowActivated = false };
                try
                {
                    latencyTarget.Show();
                    var source = PresentationSource.FromVisual(latencyTarget) ?? throw new IOException("Latency target did not create an HWND");
                    void Press(Key key) => latencyTarget.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
                    { RoutedEvent = PreviewKeyDownEvent });
                    void Click() => latencyTarget.Marker.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = PreviewMouseLeftButtonDownEvent });
                    bool IsMarker(byte luminance)
                    {
                        latencyTarget.UpdateLayout();
                        var sample = new DrawingVisual();
                        using (var drawing = sample.RenderOpen())
                            drawing.DrawRectangle(new VisualBrush(latencyTarget.Marker), null, new Rect(0, 0, 1, 1));
                        var pixels = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
                        pixels.Render(sample);
                        var bgra = new byte[4];
                        pixels.CopyPixels(bgra, 4, 0);
                        return bgra.AsSpan().SequenceEqual(new byte[] { luminance, luminance, luminance, 255 });
                    }
                    Check(IsMarker(0));
                    Press(Key.F6);
                    Check(IsMarker(0));
                    Press(Key.F8);
                    Check(IsMarker(255) && latencyTarget.Responses == 1);
                    Press(Key.F8);
                    Check(IsMarker(255) && latencyTarget.Responses == 1);
                    Press(Key.F7);
                    Check(IsMarker(0));
                    Click();
                    Check(IsMarker(255) && latencyTarget.Responses == 2);
                }
                finally { latencyTarget.Close(); }
                foreach (int version in new[] { 0, InputProtocol.Version })
                {
                    using var overflowLifetime = new CancellationTokenSource();
                    window._session = overflowLifetime;
                    window._inputAuthorized = true;
                    window._inputVersion = version;
                    long dropsBefore = window._droppedPointerMoves;
                    for (int i = 0; i < 256; i++) window.Send(65, false);
                    Check(window._outgoing.Depth == 256 && !overflowLifetime.IsCancellationRequested);
                    window.SendPointerMove(90, 91);
                    Check(window._outgoing.Depth == 256 && !overflowLifetime.IsCancellationRequested && window._droppedPointerMoves == dropsBefore + 1);
                    Check(window._outgoing.TryRead(out key) && (version == 0
                        ? key is { Kind:"input", Code:65 } : key?.Input is { Kind:"key", VirtualKey:65 }));
                    window.Send(65, true);
                    Check(window._outgoing.Depth == 256 && !overflowLifetime.IsCancellationRequested);
                    window.Send(0, false, 17, 21);
                    Check(overflowLifetime.IsCancellationRequested && window._droppedPointerMoves == dropsBefore + 1);
                    Check(window._outgoing.TryRead(out key));
                    window.Send(256, false);
                    Check(window._outgoing.Depth == 255);
                    while (window._outgoing.TryRead(out _)) { }
                    window._session = null;
                }
                window._session = lifetime;
                window._inputAuthorized = true;
                window._inputVersion = InputProtocol.Version;
                window.ShowConnectedView(true);
                window.UpdateLayout();
                window._viewportInputReady = true;
                window._preferences = window._preferences with { WindowsShortcuts = WindowsShortcutMode.Local };
                var bitmapSource = PresentationSource.FromVisual(window.image) ?? throw new IOException("Bitmap view has no presentation source");
                foreach (var (preview, bubble) in new[] { (PreviewKeyDownEvent, KeyDownEvent), (PreviewKeyUpEvent, KeyUpEvent) })
                {
                    var localKey = new KeyEventArgs(Keyboard.PrimaryDevice, bitmapSource, 0, Key.LWin) { RoutedEvent = preview };
                    window.image.RaiseEvent(localKey);
                    Check(!localKey.Handled);
                    localKey.RoutedEvent = bubble;
                    window.image.RaiseEvent(localKey);
                    Check(!localKey.Handled && window._outgoing.Depth == 0,
                        "Bitmap key bubbling forwarded a Windows key assigned to the local desktop");
                }
                var screenPoint = window.videoPanel.PointToScreen(new Point(20, 10));
                Check(!window.IsLocalPointer(screenPoint.X, screenPoint.Y));
                var toolbar = window._sessionToolbar!;
                toolbar.OpenSessionMenu();
                Check(toolbar.ShortcutMenu.IsOpen);
                toolbar.ShortcutMenu.IsOpen = false;
                window.ShowConnectedView(false);
                Console.WriteLine($"PASS {count} WPF input adapter/committed-text contracts: authorization gate, raw metadata/repeats, balanced held release, mouse barriers, legacy fallback, staged composition/no preedit/no double send, teardown and overflow; standalone motion drops without cancelling and a rejected click position prevents button submission; owned windows/non-injecting queue only, no foreground/physical IME acceptance");
                window._session=null;window.Close();app.Shutdown();
            }
            catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;dialog?.Close();window._session=null;window.Close();app.Shutdown(1);}
        };
        app.Run(window);
    }
}
