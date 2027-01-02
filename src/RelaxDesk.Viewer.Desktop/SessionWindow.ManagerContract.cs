using Avalonia.Input;
using RelaxDesk.Windows.Clipboard;
using Phase = RelaxDesk.Windows.Clipboard.ClipboardPasteProgress.Phase;
using RelaxDesk.Core.Localization;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    internal static async Task CheckSessionFullscreen()
    {
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Fullscreen-");
        var window = new SessionWindow(null, new DesktopLibrary(root.FullName));
        try
        {
            window.Show();
            await Task.Delay(180);
            var original = window.Bounds.Size;
            window.SetToolbar(true);
            var handle = window.TryGetPlatformHandle()!.Handle;
            void CheckFull()
            {
                var screen = window.Screens.ScreenFromWindow(window)!.Bounds;
                var client = new PixelRect(window.PointToScreen(default), PixelSize.FromSize(window.Bounds.Size, window.RenderScaling));
                if (client != screen) throw new IOException($"Fullscreen client {client} does not cover monitor {screen}");
                if (window.WindowState != WindowState.FullScreen || !window._floating.IsOpen ||
                    window._toolbarSlot.Child != null)
                    throw new IOException($"Expected overlay fullscreen, got {window.WindowState}, popup={window._floating.IsOpen}");
            }
            async Task Restore()
            {
                window.WindowState = WindowState.Normal;
                await Task.Delay(250);
                if (window.WindowState != WindowState.Normal || window._floating.IsOpen ||
                    window.Bounds.Size != original)
                    throw new IOException($"Window restore failed: {original} -> {window.Bounds.Size}, {window.WindowState}");
            }
            SendWindowCommand(handle, 0x0112, 0xF030, 0);
            await Task.Delay(350);
            CheckFull();
            await Restore();
            // WM_NCLBUTTONDBLCLK on HTCAPTION.
            SendWindowCommand(handle, 0x00A3, 2, 0);
            await Task.Delay(350);
            CheckFull();
            await Restore();
            window.WindowState = WindowState.Maximized;
            await Task.Delay(450);
            CheckFull();
            window.WindowState = WindowState.Minimized;
            await Task.Delay(250);
            SendWindowCommand(handle, 0x0112, 0xF120, 0);
            await Task.Delay(400);
            CheckFull();
            await Restore();
            window.SetToolbar(false);
            window.WindowState = WindowState.Maximized;
            await Task.Delay(250);
            if (window.WindowState != WindowState.Maximized) throw new IOException("Editor fullscreen interception");
            Console.WriteLine("PASS session maximize, fullscreen overlay, minimize, restore bounds and editor isolation");
        }
        finally
        {
            window.Close();
            root.Delete(true);
        }
    }

    internal static async Task CheckFileWindows()
    {
        var root = Directory.CreateTempSubdirectory("RelaxDesk-FileUi-");
        var owner = new SessionWindow(null, new DesktopLibrary(root.FullName));
        try
        {
            owner.Show();
            await Task.Delay(140);
            await LimitNotice.Verify(owner);
            await PasteWindow.Verify(owner);
        }
        finally
        {
            owner.Close();
            root.Delete(true);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendWindowCommand(nint hwnd, uint message, nint command, nint data);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetMenuState(nint menu, uint id, uint flags);

    private sealed partial class LimitNotice
    {
        internal static async Task Verify(SessionWindow owner)
        {
            owner.ShowClipboardLimit(129, 128);
            var first = owner._limitNotice ?? throw new IOException("Missing file limit notice");
            await Task.Delay(120);
            if (first.Owner != owner || first.IsActive || first.ShowActivated || first.ShowInTaskbar ||
                first._body.Text != Strings.Format("Viewer.ClipboardFileLimitExceededHint", 129, 128) ||
                first._body.Bounds.Height <= 0 || !first._timeout.IsEnabled)
                throw new IOException("Invalid clipboard file limit message");
            const int max = Core.Clipboard.ClipboardFiles.MaximumEntries;
            owner.ShowClipboardLimit(max + 1, max);
            var next = owner._limitNotice ?? throw new IOException("Missing replacement notice");
            if (first.IsVisible || first._timeout.IsEnabled || next == first ||
                next._body.Text != Strings.Format("Viewer.ClipboardFileLimitExceededMaxHint", max + 1, max))
                throw new IOException("Clipboard maximum or replacement incorrect");
            next._close.RaiseEvent(new(Button.ClickEvent));
            if (owner._limitNotice is not null || next._timeout.IsEnabled) throw new IOException("Notice close failed");
            owner.ShowClipboardLimit(130, 128);
            var last = owner._limitNotice ?? throw new IOException("Missing timed notice");
            await Task.Delay(5300);
            if (owner._limitNotice is not null || last.IsVisible || last._timeout.IsEnabled)
                throw new IOException("File limit notice failed to expire");
            Console.WriteLine("PASS clipboard limit hints, replacement, activation, close and five-second timeout");
        }
    }

    private sealed partial class PasteWindow
    {
        internal static async Task Verify(SessionWindow owner)
        {
            using var stop = new CancellationTokenSource();
            var sending = new ClipboardPasteProgress("sample.bin", 10485760);
            sending.Report(5242880, 1048576);
            var window = new PasteWindow(owner, sending, true, stop.Token);
            window.Show(owner);
            await Task.Delay(160);
            if (window.Owner != owner || window.ShowActivated || window.IsActive || window.ShowInTaskbar ||
                window.Title != LabelFor("Sending") || window._bar.Value != 50 || window._percent.Text != "50%" ||
                window._detail.Text?.Contains("00:00:05") != true || window._cancel.Bounds.Height <= 0)
                throw new IOException("Paste window layout, activation or progress");
            window._cancel.RaiseEvent(new(Button.ClickEvent));
            if (!sending.Current.Cancelling || window._cancel.IsEnabled || window._detail.Text != LabelFor("Cancelling"))
                throw new IOException("Paste cancellation not propagated");
            sending.Finish(Phase.Cancelled);
            window.Refresh();
            if (window._detail.Text != LabelFor("Cancelled")) throw new IOException("Missing cancelled state");
            var receiving = new ClipboardPasteProgress("empty.bin", 0);
            var incoming = new PasteWindow(owner, receiving, false, stop.Token);
            incoming.Show(owner);
            receiving.Finish(Phase.Verifying);
            incoming.Refresh();
            if (incoming.Title != LabelFor("Receiving") || !incoming._bar.IsIndeterminate || incoming._cancel.IsEnabled)
                throw new IOException("Paste verification state");
            receiving.Finish(Phase.Ready);
            incoming.Refresh();
            if (incoming._percent.Text != "100%" || incoming._detail.Text != LabelFor("Ready"))
                throw new IOException("Paste completion state");
            await Task.Delay(1650);
            if (window.IsVisible || incoming.IsVisible || window._timer.IsEnabled || incoming._timer.IsEnabled)
                throw new IOException("Finished paste windows retained");
            var interrupted = new PasteWindow(owner, new ClipboardPasteProgress("pending", 1), true, stop.Token);
            interrupted.Show(owner);
            stop.Cancel();
            await Task.Delay(250);
            if (interrupted.IsVisible || interrupted._timer.IsEnabled) throw new IOException("Disconnected paste retained");
            Console.WriteLine("PASS paste progress, no activation, cancel, verify, completion and disconnect");
        }
    }

    internal static async Task CheckSavedEditor()
    {
        var file = DesktopLibrary.WpfFile;
        var drafts = DesktopLibrary.WpfDrafts();
        if (drafts.Length == 0) throw new IOException("Empty WPF library");
        var before = await File.ReadAllBytesAsync(file);
        var records = new SavedComputerStore(file).ReadOnlySnapshot()!;
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Profile-");
        try
        {
            var library = new DesktopLibrary(root.FullName);
            foreach (var (source, draft) in records.Entries.Zip(drafts))
            {
                var editor = new SessionWindow(null, library) { _editing = true };
                try
                {
                    var count = library.Load().Length;
                    editor._port.Text = "49321";
                    editor.FillDraft(draft);
                    if (editor._port.Text != (source.Endpoint?.Port ?? 48200).ToString())
                        throw new IOException("Editor retained a previous port");
                    if (editor._selectedLogin is not null || library.Load().Length != count || draft.CredentialId.HasValue ||
                        draft.VerifiedHostFingerprint is not null || draft.Id == source.Id)
                        throw new IOException("Unexpected draft identity or write");
                    editor.Show();
                    await Task.Delay(100);
                    await CheckNumericFields(editor);
                    editor.Width = editor.MinWidth;
                    editor.Height = editor.MinHeight;
                    await Task.Delay(180);
                    foreach (Control field in new Control[] { editor._host, editor._port, editor._relayCard,
                        editor._relaySummary, editor._clearRelay, editor._path, editor._family })
                    {
                        if (!field.IsEffectivelyVisible) continue;
                        field.BringIntoView();
                        await Task.Delay(80);
                        var point = field.TranslatePoint(default, editor);
                        if (point is null || field.Bounds.Width < 1 || point.Value.X < 0 ||
                            point.Value.X + field.Bounds.Width > editor.Bounds.Width)
                            throw new IOException($"Narrow editor clipped {field.GetType().Name}");
                    }
                    if (editor._recentDirect.IsVisible || editor._relayCard.IsVisible != (source.Relay is not null) ||
                        editor._host.Text != (source.Endpoint?.Address ?? "") ||
                        editor._password.Text != "" || !await editor.SaveEditor())
                        throw new IOException("WPF profile not restored");
                    var actual = library.Load().Single(item => item.TrustKey == source.TrustKey);
                    static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);
                    if (actual.Name != source.Name || actual.UserName != source.UserName ||
                        actual.Endpoint != source.Endpoint || actual.PathPreference != source.PathPreference ||
                        actual.AddressPreference != source.AddressPreference || actual.RequiredDirectEndpoint != source.RequiredDirectEndpoint ||
                        Json(actual.Relay) != Json(source.Relay) || Json(actual.AdditionalEndpoints) != Json(source.AdditionalEndpoints) ||
                        Json(actual.Preferences) != Json(source.Preferences with { LoginNames = [] }) || actual.CredentialId.HasValue ||
                        actual.VerifiedHostFingerprint is not null || actual.Id == source.Id)
                        throw new IOException("WPF editor changed saved values");
                    if (actual.Relay is { } relay)
                    {
                        var server = library.Directories().Single(item =>
                            item.ServerId == relay.Directory.ServerId && item.Origin == relay.Directory.Origin);
                        var changed = server with { DisplayName = "Updated directory", UseSystemProxy = !server.UseSystemProxy };
                        library.RememberDirectory(changed, server);
                        if (!await editor.SaveEditor() || editor._draftRelay?.Directory != changed ||
                            editor._relayName.Text != changed.DisplayName)
                            throw new IOException("Editor retained stale Relay settings after save");
                        library.RememberDirectory(server, changed);
                        editor.ApplyRelaySelection(relay);
                        var temporary = Guid.NewGuid().ToString("N");
                        editor._password.Text = temporary;
                        editor.ApplyRelaySelection(relay with { Directory = relay.Directory with { } });
                        if (editor._password.Text != temporary)
                            throw new IOException("Same Relay selection discarded pending credentials");
                        editor.ApplyRelaySelection(relay with { DeviceId = relay.DeviceId + "1" });
                        if (!string.IsNullOrEmpty(editor._password.Text))
                            throw new IOException("Relay selection retained another device's credentials");
                        editor.ApplyRelaySelection(relay);
                        editor._password.Text = temporary;
                        editor._clearRelay.RaiseEvent(new(Button.ClickEvent));
                        if (editor._draftRelay != null || editor._relayCard.IsVisible ||
                            !string.IsNullOrEmpty(editor._password.Text) || !editor._family.IsEnabled)
                            throw new IOException("Clearing Relay did not restore direct editing");
                    }
                    editor._password.Text = Guid.NewGuid().ToString("N");
                    editor._host.Text = actual.Endpoint?.Address == "192.0.2.12" ? "192.0.2.13" : "192.0.2.12";
                    if (!string.IsNullOrEmpty(editor._password.Text) || library.Load().Single(x => x.Id == actual.Id).Endpoint != actual.Endpoint)
                        throw new IOException("Unsaved IP edit retained a password or changed the library");
                }
                finally { editor.Close(); }
            }
            var after = await File.ReadAllBytesAsync(file);
            if (!before.SequenceEqual(after)) throw new IOException("Original library changed");
            Console.WriteLine($"PASS {records.Entries.Length} isolated WPF editor round trip, original bytes unchanged");
        }
        finally { root.Delete(true); }
    }

    private static async Task CheckNumericFields(SessionWindow editor)
    {
        for (int index = 1; index <= 2; index++)
        {
            editor._editorTabs.SelectedIndex = index;
            await Task.Delay(100);
            Control first = index == 1 ? editor._preset : editor._rate;
            if (editor.IsActive && !first.IsKeyboardFocusWithin)
                throw new InvalidOperationException("Editor tab did not focus its first preference");
            Numbers[] fields = index == 1 ? [editor._resolution, editor._fps, editor._bitrate] :
                [editor._qp, editor._gop, editor._parity];
            if (fields.Any(field => field.Bounds.Height < 24 || field.Bounds.Width < 80 ||
                field.SelectedItem is not ComboBoxItem { Content: string { Length: > 0 } }))
                throw new InvalidOperationException("Numeric preference has no visible template or selected value");
        }
        editor._editorTabs.SelectedIndex = 0;
    }

    private static async Task CheckPictureModes(SessionWindow editor)
    {
        var original = editor.ReadDraft();
        editor._editorTabs.SelectedIndex = 1;
        await Task.Delay(100);
        if (!Equals(ToolTip.GetTip(editor._gpu), Strings.Get("Viewer.GpuRenderingTip")) ||
            !Equals(ToolTip.GetTip(editor._automatic), Strings.Get("Viewer.AutomaticQualityTip")) ||
            !Equals(ToolTip.GetTip(editor._reorder), Strings.Get("Viewer.AdaptiveVideoReorderTip")) ||
            !Equals(ToolTip.GetTip(editor._parity), Strings.Get("Viewer.PredictionParityBudgetTip")))
            throw new IOException("Missing editor video or UDP guidance");
        var glyph = editor._automatic.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NormalRectangle");
        if (Math.Abs(glyph.Bounds.Width - 18) > 1 || Math.Abs(glyph.Bounds.Height - 18) > 1)
            throw new IOException($"Editor checkbox glyph size changed: {glyph.Bounds.Size}");
        for (int mode = 0; mode < 8; mode++)
        {
            editor._pictureMode.SelectedIndex = mode;
            foreach (var priority in Enum.GetValues<Core.Media.AutoCodecPriority>())
            {
                editor._priority.SelectedIndex = (int)priority;
                bool highChroma = priority == Core.Media.AutoCodecPriority.HighChromaFirst;
                if (editor._priority.IsEffectivelyVisible != (mode is 0 or 7) ||
                    editor._chroma.IsEffectivelyVisible != (mode is 5 or 6 || mode == 0 && highChroma) ||
                    editor._encoder.IsEffectivelyVisible != (mode is not (4 or 5 or 6)))
                    throw new IOException($"Incorrect picture fields for mode {mode} and {priority}");
                var profile = editor.ReadDraft();
                profile.Validate();
                editor.LoadDraft(profile);
                if (editor._pictureMode.SelectedIndex != mode || editor.ReadDraft() != profile)
                    throw new IOException($"Picture mode {mode} changed during reload");
            }
        }
        foreach (var preset in Enum.GetValues<VideoExperiencePreset>().Skip(1))
        {
            editor._pictureMode.SelectedIndex = 6;
            editor._preset.SelectedIndex = (int)preset;
            var profile = editor.ReadDraft();
            int expected = preset switch
            {
                VideoExperiencePreset.TextClarity => 5,
                VideoExperiencePreset.Office or VideoExperiencePreset.LowBandwidth => 7,
                _ => 0
            };
            if (editor._pictureMode.SelectedIndex != expected || profile.Hevc444 ||
                profile.ExperiencePreset != preset || profile.HybridTextRefinement != (expected == 7))
                throw new IOException($"Preset lost or retained previous codec: {preset}");
            editor.LoadDraft(profile);
            if (profile != editor.ReadDraft()) throw new IOException("Preset changed during reload");
        }
        editor.LoadDraft(original);
        editor._editorTabs.SelectedIndex = 0;
        Console.WriteLine("PASS eight picture modes, auto codec priorities, field visibility and five preset round trips");
    }

    private static async Task VerifyViewport(SessionWindow editor)
    {
        editor._changeZoom = editor.ApplyZoom;
        editor.SetFrameSize(3840, 2160);
        foreach (int zoom in new[] { 0, 50, 75, 100, 125, 150, 200, 300, 400 })
        {
            editor._zoomChoices[zoom].RaiseEvent(new(Button.ClickEvent));
            if (editor._view.Zoom != zoom || editor._zoomChoices[zoom].IsChecked != true)
                throw new IOException("Zoom choice unavailable");
        }
        foreach (int zoom in new[] { 25, 400, 137, 24, 401 })
        {
            editor._customZoom.Text = zoom.ToString();
            editor._applyZoom.RaiseEvent(new(Button.ClickEvent));
            if (editor._view.Zoom != (zoom is 24 or 401 ? 137 : zoom))
                throw new IOException("Wrong custom zoom boundary");
        }
        await Task.Delay(120);
        if (!editor._panX.IsVisible || !editor._panY.IsVisible ||
            editor._zoomChoices.Values.Any(item => item.IsChecked == true))
            throw new IOException("Custom zoom not reflected in controls");
        editor._panX.Value = editor._panX.Maximum;
        editor._panY.Value = editor._panY.Maximum;
        var layout = Core.Display.VideoViewport.Calculate(
            (int)Math.Round(editor._videoSlot.Bounds.Width * editor.RenderScaling),
            (int)Math.Round(editor._videoSlot.Bounds.Height * editor.RenderScaling),
            3840, 2160, editor._view);
        if (layout.SourceX + layout.SourceWidth != 3840 || layout.SourceY + layout.SourceHeight != 2160 ||
            !layout.TryNormalize(layout.DestinationWidth - 1, layout.DestinationHeight - 1, false, out int x, out int y) ||
            x != 65535 || y != 65535)
            throw new IOException("Panned viewport cannot reach final remote pixel");
        editor.ApplyZoom(0);
        if (editor._panX.IsVisible || editor._panY.IsVisible)
            throw new IOException("Fit still scrolls");
        editor.SetFrameSize(0, 0);
        editor._changeZoom = null;
        Console.WriteLine("PASS zoom presets, custom range, two-axis pan, final pixel and fit");
    }

    private static async Task VerifyResolutionDialog(SessionWindow owner)
    {
        foreach (var action in new[] { "cancel", "apply", "disconnected", "failure" })
        {
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var message = action == "failure" ? null : Strings.Format("Viewer.ConfirmResolution", "test",
                new Core.Display.DesktopSize(640, 360), new Core.Display.DesktopSize(512, 320));
            var response = ResolutionDialog(owner, message, lifetime.Token);
            await Task.Delay(100);
            var dialog = owner.OwnedWindows.Single(item => item.Title == Strings.Get("Viewer.HostResolution"));
            var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(item => item.IsEffectivelyVisible).ToArray();
            if (!buttons.Any(item => item.IsDefault && item.IsCancel) ||
                buttons.Length != (message is null ? 1 : 2) ||
                !dialog.GetVisualDescendants().OfType<TextBlock>().Any(item =>
                    item.Text == (message ?? Strings.Get("Viewer.ResolutionFailed"))))
                throw new IOException("Resolution confirmation or failure notice mismatch");
            if (action == "disconnected") lifetime.Cancel();
            else buttons.Single(item => item.IsCancel == (action != "apply")).RaiseEvent(new(Button.ClickEvent));
            if (await response != (action == "apply")) throw new IOException("Unexpected resolution approval");
        }
        Console.WriteLine("PASS resolution dialog defaults to cancel, explicit approval, disconnect and failure notice");
    }

    private static async Task VerifyLogging(SessionWindow manager, DesktopLibrary library)
    {
        void NavigateTo(Page page)
        {
            var button = manager.GetVisualDescendants().OfType<Button>().Single(item =>
                Equals(ToolTip.GetTip(item), Label(page.ToString())));
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
        await Task.Delay(120);
        NavigateTo(Page.Settings);
        await Task.Delay(120);
        var card = manager._logging.GetVisualAncestors().OfType<Border>().First(item => item.MaxWidth == 540);
        if (!manager._logging.IsEffectivelyVisible || Math.Abs(card.Bounds.Width - 540) > 1 ||
            manager._clipboardLimit.Bounds.Y <= manager._logging.Bounds.Y)
            throw new IOException("Incorrect settings layout");
        manager.Width = 540;
        await Task.Delay(180);
        if (card.Bounds.Width >= 540 || manager._logging.Bounds.Width < 250 ||
            manager._logging.Bounds.Width > card.Bounds.Width - 39)
            throw new IOException("Incorrect narrow settings layout");
        manager.Width = 1060;
        await Task.Delay(120);
        NavigateTo(Page.All);
        await using (var log = new DesktopSessionLog(library))
        {
            if (manager._logging.SelectedIndex != 0) throw new IOException("Logging enabled by default");
            log.Record(SessionEvent.Connecting);
            manager._logging.SelectedIndex = 1;
            log.Record(SessionEvent.Failed, new IOException("private-token"));
            log.Frames(10, 9, 1, 0);
            manager._logging.SelectedIndex = 2;
            log.Frames(20, 19, 2, 1);
            manager._logging.SelectedIndex = 0;
            log.Record(SessionEvent.Finished);
        }
        var lines = await File.ReadAllLinesAsync(library.LogPath);
        if (library.Logging.Enabled || lines.Length != 2 || !lines[0].Contains("error_type=IOException") ||
            lines.Any(line => line.Contains("private-token")) || !lines[1].Contains("received=20 submitted=19"))
            throw new IOException("Unexpected diagnostic data");
        Console.WriteLine("PASS isolated diagnostic levels, session counters and exception privacy");
    }

    private static async Task VerifyFailedConnection(SessionWindow manager, DesktopLibrary library)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var pin = new string('B', 64);
        var saved = library.Remember(new("127.0.0.1", port), "viewer", pin, null);
        var sample = DesktopLibraryContracts.WallpaperSample();
        library.SetWallpapers(true);
        if (!library.SaveWallpaper(saved.Id, pin, sample, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample))))
            throw new IOException("Unable to stage test preview");
        manager._managerPage = Page.All;
        manager._search.Text = "";
        manager.RefreshDevices();
        manager.OpenDevice(saved);
        async Task CancelPendingLogin(bool fromMenu = false)
        {
            var child = manager._sessions[saved.Id];
            child._network.SelectedIndex = 1;
            child._startFull.IsChecked = true;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await peer.GetStream().ReadExactlyAsync(new byte[5], timeout.Token);
            await Task.Delay(150, timeout.Token);
            var controls = child.GetVisualDescendants().ToArray();
            var cancel = controls.OfType<Button>().Single(button => button.IsEffectivelyVisible);
            var ring = controls.OfType<Avalonia.Controls.Shapes.Arc>().Single();
            var rotation = (Avalonia.Media.RotateTransform)ring.RenderTransform!;
            var text = controls.OfType<TextBlock>().Select(item => item.Text).ToArray();
            if (child.WindowState == WindowState.FullScreen || child._toolbarActive ||
                child._video.Surface.Handle != 0 || child._current?.InputReady != false ||
                !cancel.IsCancel || !Equals(cancel.Content, Strings.Get("Common.Cancel")) ||
                !text.Contains(saved.Name) || !text.Contains(saved.Endpoint!.ToString()) || !text.Contains(child._status.Text) ||
                !controls.OfType<ProgressBar>().Any(bar => bar.IsEffectivelyVisible && bar.IsIndeterminate))
                throw new IOException("Incorrect pending login card or early remote controls");
            while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
            var initial = rotation.Angle;
            await Task.Delay(120, timeout.Token);
            if (rotation.Angle == initial) throw new IOException("Connection indicator did not animate");
            if (fromMenu)
            {
                var card = manager._devices.Children.Cast<Grid>().Select(grid => (Button)grid.Children[0])
                    .Single(button => button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == saved.Name));
                var menu = (MenuFlyout)card.ContextFlyout!;
                menu.ShowAt(card);
                await Task.Delay(100, timeout.Token);
                if (menu.Items[1] is not MenuItem { IsVisible: true } stop || !Equals(stop.Header, Strings.Get("Viewer.CancelConnection")))
                    throw new IOException("Missing manager cancel action");
                ((MenuItem)menu.Items[2]!).RaiseEvent(new(MenuItem.ClickEvent));
                menu.Hide();
                await Task.Delay(120, timeout.Token);
                var editor = manager._sessions[Guid.Empty];
                if (editor.Owner != manager || editor._computerName.Text != saved.Name ||
                    editor._host.Text != saved.Endpoint!.Address || editor._port.Text != port.ToString() ||
                    !string.IsNullOrEmpty(editor._password.Text) || manager._sessions[saved.Id] != child)
                    throw new IOException("Editing a pending device replaced its session or copied a password");
                editor._computerName.Text = "Unsaved";
                editor.Close();
                if (manager._sessions.ContainsKey(Guid.Empty) || child._lifetime is null || !child.IsVisible ||
                    library.Load().Single(item => item.Id == saved.Id).Name != saved.Name)
                    throw new IOException("Cancelling the editor disturbed the pending session");
                manager.OpenDevice(saved, true);
                editor = manager._sessions[Guid.Empty];
                editor._connect.RaiseEvent(new(Button.ClickEvent));
                while (editor.IsVisible) await Task.Delay(25, timeout.Token);
                if (manager._sessions[saved.Id] != child || child._lifetime is null || listener.Pending())
                    throw new IOException("Save and connect duplicated an active session");
                Console.WriteLine("PASS concurrent device editor cancel and save/connect without replacing TLS session");
                stop.RaiseEvent(new(MenuItem.ClickEvent));
            }
            else cancel.RaiseEvent(new(Button.ClickEvent));
            while (child.IsVisible) await Task.Delay(25, timeout.Token);
            var stopped = rotation.Angle;
            await Task.Delay(120, timeout.Token);
            if (rotation.Angle != stopped || child._images.Count != 0 || manager._sessions.ContainsKey(saved.Id) || child._lifetime is not null ||
                child._current is not null || child._connectionFailed)
                throw new IOException("Cancel retained a login, animation or failure window");
            Console.WriteLine("PASS pending card, delayed fullscreen and video, cancel and animation teardown");
        }
        await CancelPendingLogin();
        manager.OpenDevice(saved);
        await CancelPendingLogin(true);
        manager.OpenDevice(saved);
        async Task Fail(string action)
        {
            var child = manager._sessions[saved.Id];
            child._network.SelectedIndex = 1;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            Image previous;
            using (var peer = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                await peer.GetStream().ReadExactlyAsync(new byte[5], timeout.Token);
                while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
                previous = child._images.Single().Target;
            }
            while (!child._connectionFailed) await Task.Delay(25, timeout.Token);
            await Task.Delay(100, timeout.Token);
            while (child._images.Count == 0) await Task.Delay(20, timeout.Token);
            if (previous.Source is not null || child._images.Single().Target.Source is null)
                throw new IOException("Failure card retained the previous preview or lost its own");
            var controls = child.GetVisualDescendants().OfType<Button>().ToArray();
            if (child._current is not null || child._lifetime is not null || child._video.Surface.Handle != 0 ||
                manager._badges.Single(pair => pair.Key.Id == saved.Id).Value.Caption.Text != Label("Failed") ||
                !child.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == child._status.Text) ||
                !new[] { "Retry", "Edit", "Close" }.All(key => controls.Any(button => Equals(button.Content, Label(key)))))
                throw new IOException("Missing failed connection feedback or retained session");
            if (action == "Retry") library.UpdateLabel(saved, "Updated fixture", false);
            if (action == "Forget") library.Forget(saved);
            controls.Single(button => Equals(button.Content, Label(action == "Forget" ? "Retry" : action)))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (child.IsVisible || child._images.Count != 0) throw new IOException("Old failure window retained");
        }
        await Fail("Retry");
        saved = library.Load().Single(item => item.Id == saved.Id);
        if (manager._sessions[saved.Id]._selectedLogin?.Name != "Updated fixture")
            throw new IOException("Retry reused stale profile");
        await Fail("Edit");
        var editor = manager._sessions[saved.Id];
        if (!editor._editing || editor.Owner != manager) throw new IOException("Missing failure editor");
        editor.Close();
        manager.OpenDevice(saved);
        await Fail("Close");
        manager.OpenDevice(saved);
        await Fail("Forget");
        if (manager._sessions.ContainsKey(saved.Id) || listener.Pending())
            throw new IOException("Retry recreated a removed profile");
        Console.WriteLine("PASS failure page, badge, fresh retry, edit, close and removal");
    }

    private static async Task VerifyManagerShutdown(SessionWindow manager, DesktopLibrary library)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var first = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        async Task<System.Net.Sockets.TcpClient> StartLogin(System.Net.Sockets.TcpListener listener)
        {
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var record = library.SaveProfile(null, new SavedComputer(Guid.NewGuid(), "Shutdown fixture",
                new("127.0.0.1", port), null, "viewer", ViewerPreferences.OfficeDefaults, null, false, DateTimeOffset.UtcNow));
            manager.OpenDevice(record);
            var child = manager._sessions[record.Id];
            child._network.SelectedIndex = 1;
            child._password.Text = Guid.NewGuid().ToString("N");
            child._connect.RaiseEvent(new(Button.ClickEvent));
            return await listener.AcceptTcpClientAsync(timeout.Token);
        }

        using var a = await StartLogin(first);
        using var b = await StartLogin(second);
        manager.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, Label("Refresh")))
            .RaiseEvent(new(Button.ClickEvent));
        using var probeA = await first.AcceptTcpClientAsync(timeout.Token);
        using var probeB = await second.AcceptTcpClientAsync(timeout.Token);
        var peers = new[] { a, b, probeA, probeB };
        foreach (var peer in peers)
        {
            var header = new byte[5];
            await peer.GetStream().ReadExactlyAsync(header, timeout.Token);
            if (header[0] != 22 || header[1] != 3)
                throw new IOException("Expected pending TLS handshakes for login and presence");
        }
        var children = manager._sessions.Values.ToArray();
        if (children.Length != 2 || children.Any(child => child._lifetime is null))
            throw new IOException("Expected two concurrent login attempts");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drained = false;
        manager.Closed += (_, _) =>
        {
            drained = manager._sessions.Count == 0 && children.All(child => !child.IsVisible &&
                child._current is null && child._lifetime is null && child._video.Surface.Handle == 0);
            closed.TrySetResult();
        };
        manager.Close();
        manager.Close();
        manager.OpenDevice(null);
        await closed.Task.WaitAsync(timeout.Token);
        if (!drained || manager.IsVisible || manager._sessions.Count != 0)
            throw new IOException("Manager closed before pending logins were released");
        foreach (var peer in peers)
        {
            try { await peer.GetStream().CopyToAsync(Stream.Null, timeout.Token); }
            catch (IOException error) when (error.InnerException is System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset }) { }
        }
        Console.WriteLine("PASS repeated manager close drains two pending TLS logins and two presence probes");
    }

    internal static async Task CheckManager(bool reconnectGpu = false)
    {
        var directory = Directory.CreateTempSubdirectory("RelaxDesk-Manager-");
        var library = new DesktopLibrary(directory.FullName);
        var manager = new SessionWindow(null, library, manager: true) { AutomaticPresence = false };
        try
        {
            manager.Show();
            if (manager.DirectoryRows(() => { }).Children.Count != 3) throw new IOException("Missing empty directory view");
            await RemoteTextWindow.Verify(manager);
            await VerifyResolutionDialog(manager);
            await VerifyLogging(manager, library);
            await RelayEditor.Verify(manager, library);
            var entry = library.Remember(new("127.0.0.1", 48200), "viewer", new string('A', 64), null);
            manager._clipboardLimit.SelectedIndex = 2;
            entry = library.Load().Single();
            if (entry.Preferences.ClipboardFileLimit != 512 || new DesktopLibrary(directory.FullName).ClipboardLimit != 512)
                throw new IOException("Clipboard limit not applied");
            library.UpdateLabel(entry, "Office", true);
            manager.RefreshDevices();
            await Task.Delay(160);
            if (manager._devices.Children.Count != 1 || manager._devices.Children[0].Bounds.Height < 130 ||
                manager.VisibleDevices("office").Count() != 1 || manager.VisibleDevices("other").Any())
                throw new InvalidOperationException("Device card or search failed");
            var cell = (Grid)manager._devices.Children[0];
            if (cell.Children[0].Bounds.Width < cell.Bounds.Width - 1) throw new InvalidOperationException("Card did not stretch");
            manager._detailId = entry.Id;
            manager.UpdateDetails();
            if (!manager._details.IsVisible) throw new InvalidOperationException("Details missing");
            static void Press(InputElement target, Key key, KeyModifiers modifiers = KeyModifiers.None)
            {
                var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, KeyModifiers = modifiers };
                target.RaiseEvent(args);
                if (!args.Handled) throw new IOException($"Manager ignored {key}");
            }
            await Task.Delay(120);
            var detailPanel = manager._details.Child;
            var detailEdit = manager._details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Label("Edit")));
            var badge = manager._badges.Single().Value;
            if (badge.Dot.Fill is null || Avalonia.Automation.AutomationProperties.GetName(badge.Tile) != "Office" ||
                Avalonia.Automation.AutomationProperties.GetHelpText(badge.Tile) != manager._detailStatus.Text ||
                manager._detailAddress.Text != entry.Address || manager._detailProfile.Text?.Contains("FPS") != true)
                throw new IOException("Missing detail or accessible device status");
            detailEdit.Focus();
            manager.UpdateBadges();
            if (!detailEdit.IsFocused || manager._details.Child != detailPanel)
                throw new IOException("Status update rebuilt the focused detail controls");
            manager._search.Text = "no-such-device";
            await Task.Delay(120);
            if (manager._devices.Children.Count != 0 || !manager._details.IsVisible ||
                manager._detailDevice?.Id != entry.Id || manager._detailName.Text != "Office")
                throw new IOException("Filtering lost the selected device");
            manager._managerPage = Page.Settings;
            manager.UpdateDetails();
            if (manager._details.IsVisible) throw new IOException("Details leaked into settings");
            manager._managerPage = Page.All;
            manager.UpdateDetails();
            Console.WriteLine("PASS card accessibility, stable detail focus, filter and settings visibility");
            manager._search.Text = "office";
            Press(manager, Key.F, KeyModifiers.Control);
            if (manager._search.SelectedText != "office") throw new IOException("Search not selected");
            Press(manager._search, Key.Escape);
            if (manager._search.Text != "" || !manager._details.IsVisible) throw new IOException("Escape skipped search");
            Press(manager._search, Key.Escape);
            if (manager._detailId is not null) throw new IOException("Escape retained details");
            await Task.Delay(100);
            var card = (Button)((Grid)manager._devices.Children[0]).Children[0];
            Press(card, Key.F10, KeyModifiers.Shift);
            await Task.Delay(150);
            var actions = (MenuFlyout)card.ContextFlyout!;
            if (!actions.IsOpen || actions.Items[1] is not MenuItem { IsVisible: false } ||
                actions.Items[0] is not MenuItem { IsFocused: true } ||
                actions.Items[2] is not MenuItem editItem || !Equals(editItem.Header, Label("Edit")))
                throw new IOException("Keyboard device menu or action order failed");
            actions.Hide();
            Console.WriteLine("PASS manager search, Escape priority and keyboard device menu");
            await Task.Delay(100);
            manager.Width = 560;
            library.ToggleList();
            manager._managerPage = Page.Favorites;
            manager.RefreshDevices();
            await Task.Delay(160);
            if (manager._details.IsVisible || !manager._list || manager._devices.Children.Count != 1 || manager._viewport.Bounds.Width < 400)
                throw new InvalidOperationException("Compact favorites failed");
            manager.OpenDevice(manager._entries.Single());
            manager.OpenDevice(manager._entries.Single());
            var session = manager._sessions.Single().Value;
            if (session._selectedLogin?.Id != entry.Id || session._user.Text != "viewer")
                throw new InvalidOperationException("Incorrect saved login");
            session.Close();
            if (manager._sessions.Count != 0 || !manager.IsVisible)
                throw new InvalidOperationException("Manager lifetime failed");
            manager.OpenDevice(null);
            var editor = manager._sessions.Single().Value;
            var managerHandle = manager.TryGetPlatformHandle()?.Handle ?? throw new IOException("Missing manager HWND");
            if (IsWindowEnabled(managerHandle) || editor.Owner != manager || editor.ShowInTaskbar || editor.WindowStartupLocation != WindowStartupLocation.CenterOwner)
                throw new IOException("Editor must open as an owned dialog");
            if (EditorClientSize(new PixelSize(1920, 1040), 1) != new Size(608, 641) ||
                EditorClientSize(new PixelSize(1366, 728), 1.5) != new Size(608, 446))
                throw new IOException("Editor does not fit the scaled work area");
            if (editor._clipboardFiles.IsEnabled || editor._clipboardFiles.IsChecked == true)
                throw new IOException("Clipboard files must start disabled");
            editor._clipboard.IsChecked = true;
            if (!editor._clipboardFiles.IsEnabled || editor._clipboardFiles.IsChecked == true)
                throw new IOException("Text sync must not opt into file sync");
            editor._clipboardFiles.IsChecked = true;
            editor._clipboard.IsChecked = false;
            if (editor._clipboardFiles.IsEnabled || editor._clipboardFiles.IsChecked == true)
                throw new IOException("Disabling clipboard retained file sync");
            var originalSize = new Size(editor.Width, editor.Height);
            var originalCaption = editor._connect.Content;
            editor.Width = editor.MinWidth;
            editor.Height = editor.MinHeight;
            editor._connect.Content = new Border { Width = 310, Height = 18 };
            await Task.Delay(200);
            var save = editor._save.TranslatePoint(default, editor);
            var connect = editor._connect.TranslatePoint(default, editor);
            if (save is null || connect is null || save.Value.X < 0 || connect.Value.X < 0 ||
                connect.Value.Y <= save.Value.Y || connect.Value.X + editor._connect.Bounds.Width > editor.Bounds.Width ||
                connect.Value.Y + editor._connect.Bounds.Height > editor.Bounds.Height)
                throw new IOException("Editor footer clipped at minimum window size");
            var viewport = editor._editorTabs.FindAncestorOfType<ScrollViewer>()!;
            async Task CheckEditorViewport(bool requireOverflow)
            {
                await Task.Delay(200);
                bool overflow = viewport.Extent.Height > viewport.Viewport.Height + 1;
                var gutter = viewport.Bounds.Width - viewport.Viewport.Width;
                if ((requireOverflow && !overflow) || Math.Abs(gutter - (overflow ? 10 : 0)) > 1)
                    throw new IOException($"Editor scroll gutter {gutter} does not match overflow {overflow}");
            }
            editor._editorTabs.SelectedIndex = 2;
            await CheckEditorViewport(true);
            var track = viewport.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Track>()
                .Single(t => t.IsEffectivelyVisible && t.FindAncestorOfType<ScrollViewer>() == viewport &&
                    t.Orientation == Avalonia.Layout.Orientation.Vertical);
            if (Math.Abs(track.Bounds.Height - viewport.Bounds.Height) > 1 || track.Thumb is not { IsEffectivelyVisible: true })
                throw new IOException("Editor scrollbar track does not span the viewport");
            viewport.ScrollToEnd();
            await Task.Delay(100);
            var last = editor._resetPin.TranslatePoint(default, viewport);
            if (last is null || last.Value.Y < 0 || last.Value.Y + editor._resetPin.Bounds.Height > viewport.Bounds.Height + 1)
                throw new IOException("Last advanced action cannot scroll above editor footer");
            editor._connect.Content = originalCaption;
            editor.Width = originalSize.Width;
            editor.Height = originalSize.Height;
            await CheckEditorViewport(false);
            editor._editorTabs.SelectedIndex = 0;
            await CheckEditorViewport(false);
            if (viewport.Offset.Y > 1) throw new IOException("Editor retained previous tab scroll offset");
            Console.WriteLine("PASS editor scrollbar gutter, last action and scroll reset across resize");
            editor._routes.IsExpanded = true;
            editor._additional.Text = string.Join(Environment.NewLine, Enumerable.Repeat("192.0.2.1", 4));
            await Task.Delay(300);
            var fourLines = editor._additional.Bounds.Height;
            editor._additional.Text = string.Join(Environment.NewLine, Enumerable.Repeat("192.0.2.1", 10));
            await Task.Delay(150);
            if (fourLines <= 0 || editor._additional.Bounds.Height > fourLines + 1 || editor._additional.Text.Split('\n').Length != 10)
                throw new IOException($"Additional address viewport {fourLines} -> {editor._additional.Bounds.Height}");
            editor._additional.Text = "";
            editor._routes.IsExpanded = false;
            var pinned = entry with { VerifiedHostFingerprint = new string('a', 64) };
            var observed = new Core.Connection.ConnectionEndpoint("2001:db8::7", 48200);
            editor.ShowRecentDirect(pinned, (id, pin) =>
                id == pinned.Id && pin == pinned.VerifiedHostFingerprint ? observed : null);
            if (!editor._recentDirect.IsVisible || editor._recentDirect.Text !=
                Strings.Format("Devices.RecentDirectAddress", observed.ToString()) ||
                !string.IsNullOrEmpty(editor._host.Text) || !string.IsNullOrEmpty(editor._additional.Text))
                throw new IOException("Incorrect direct path hint or draft mutation");
            editor.ShowRecentDirect(pinned with { VerifiedHostFingerprint = null }, (_, _) =>
                throw new IOException("Unverified profile consulted path cache"));
            if (editor._recentDirect.IsVisible || editor._recentDirect.Text is not null)
                throw new IOException("Stale direct path hint");
            Console.WriteLine("PASS identity-bound IPv6 direct path hint and unverified draft isolation");
            await CheckNumericFields(editor);
            editor.UpdateAudio(true);
            void AudioClick(int index) => ((MenuItem)editor._audioMenu.Items[index]!).RaiseEvent(new(MenuItem.ClickEvent));
            AudioClick(0);
            AudioClick(3);
            if (!editor._audioMuted || editor._volume != .5 || editor._audioMenu.Items.Count != 6 ||
                editor._audioMenu.Items[3] is not MenuItem { IsChecked: true })
                throw new IOException("Mute was lost while changing volume");
            AudioClick(0);
            if (editor._audioMuted || editor._volume != .5) throw new IOException("Unmute reset volume");
            AudioClick(1);
            if (editor._audioMuted || editor._volume != 0) throw new IOException("Zero volume forced mute");
            editor.UpdateAudio(false);
            if (editor._audioButton.IsEnabled || editor._audioMenu.Items.Count > 0)
                throw new IOException("Unavailable audio still adjustable");
            Console.WriteLine("PASS independent audio mute and volume presets");
            var microphone = new Windows.Viewer.ViewerMicrophone { Status = "Microphone.Off" };
            bool granted = true;
            editor.UpdateMicrophoneMenu(microphone, true, false, () => granted);
            Avalonia.Controls.Primitives.ToggleButton MicOption(int index) => (Avalonia.Controls.Primitives.ToggleButton)editor._micLevels.Children[index];
            if (!editor._micDevices.Button.IsVisible || editor._micLevels.Children.Count != 6 ||
                MicOption(5).IsChecked != true || editor._micLevel.IsVisible ||
                !Equals(editor._micPower.Content, Strings.Get("Microphone.Enable")))
                throw new IOException("Incorrect microphone submenu");
            MicOption(0).RaiseEvent(new(Button.ClickEvent));
            MicOption(2).RaiseEvent(new(Button.ClickEvent));
            if (microphone is not { Gain: .25, Muted: true, Capture: null } ||
                MicOption(0).IsChecked != true || MicOption(2).IsChecked != true)
                throw new IOException("Microphone preset changed mute or started capture");
            var staleLevel = MicOption(4);
            granted = false;
            staleLevel.RaiseEvent(new(Button.ClickEvent));
            editor.UpdateMicrophoneMenu(microphone, false, true, () => false);
            granted = true;
            staleLevel.RaiseEvent(new(Button.ClickEvent));
            if (microphone.Gain != .25 || editor._micLevels.Children.Count != 0 || editor._micDevices.Button.IsVisible ||
                !editor._microphoneButton.IsEnabled || !Equals(editor._micPower.Content, Strings.Get("Microphone.RefreshStatus")))
                throw new IOException("Query-only microphone retained capture controls");
            editor.RefreshMicrophone();
            if (editor._microphoneButton.IsEnabled) throw new IOException("Disconnected microphone still enabled");
            Console.WriteLine("PASS microphone submenu presets, mute, stale actions and query-only state without capture");
            await LimitNotice.Verify(editor);
            await PasteWindow.Verify(editor);
            await CheckPictureModes(editor);
            editor._preset.SelectedIndex = (int)VideoExperiencePreset.LowBandwidth;
            if (editor.ReadDraft() is not { FramesPerSecond: 15, Bitrate: 2_000_000, VideoMaximumHeight: 720 })
                throw new InvalidOperationException("Preset controls were not updated");
            editor._fps.Value = 60;
            if (editor.ReadDraft().ExperiencePreset != VideoExperiencePreset.Custom ||
                editor._preset.SelectedIndex != (int)VideoExperiencePreset.Custom)
                throw new InvalidOperationException("Custom settings were overwritten");
            async Task RejectEdit(Control expected, string error)
            {
                editor._editorTabs.SelectedIndex = 2;
                if (await editor.SaveEditor() || editor._editorTabs.SelectedIndex != 0 ||
                    editor._status.Text != error || library.Load().Length != 1)
                    throw new IOException("Invalid profile changed storage or incorrect feedback");
                await Task.Delay(100);
                if (!expected.IsKeyboardFocusWithin) throw new IOException("Incorrect editor focus: " + error);
            }
            if (!editor._save.IsDefault) throw new IOException("Save must be the default action");
            editor._computerName.Text = "   ";
            await RejectEdit(editor._computerName, Label("NameRequired"));
            editor._computerName.Text = "Test";
            await RejectEdit(editor._host, Strings.Get("Directory.ChooseConnectionMethod"));
            editor._host.Text = "127.0.0.2";
            editor._port.Text = "65536";
            await RejectEdit(editor._port, Strings.Get("Ui.ConnectionLifecycle.Text461"));
            editor._port.Text = "48200";
            editor._user.Text = "";
            editor._password.Text = "temporary-password";
            string invalidLogin = Strings.Format("Ui.ConnectionLifecycle.Text462",
                Core.Connection.PasswordVerifier.MinimumPasswordLength, Core.Connection.PasswordVerifier.MaximumPasswordLength);
            await RejectEdit(editor._user, invalidLogin);
            editor._user.Text = "viewer";
            if (!string.IsNullOrEmpty(editor._password.Text)) throw new IOException("Password survived account change");
            editor._password.Text = "short";
            await RejectEdit(editor._password, invalidLogin);
            editor._password.Text = "";
            editor._additional.Text = "127.0.0.3:65536";
            await RejectEdit(editor._additional, Label("AdditionalAddressesInvalid"));
            editor._additional.Text = "127.0.0.3:48200";
            editor._family.SelectedIndex = 1;
            editor._pictureMode.SelectedIndex = 1;
            editor._audioQuality.SelectedIndex = 4;
            editor._path.SelectedIndex = 3;
            editor._required.Text = "bad";
            await RejectEdit(editor._required, Label("RequiredEndpointInvalid"));
            editor._family.SelectedIndex = 3;
            editor._required.Text = "[::1]:48200";
            await RejectEdit(editor._required, Label("FamilyInvalid"));
            editor._family.SelectedIndex = 2;
            editor._required.Text = "127.0.0.2:48200";
            await RejectEdit(editor._required, Label("FamilyInvalid"));
            editor._family.SelectedIndex = 1;
            Console.WriteLine("PASS editor name, credentials, port, route families, validation focus and unchanged library");
            editor._required.Text = "127.0.0.2:48200";
            string pending = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            editor._password.Text = pending;
            editor._savePassword.IsChecked = true;
            if (!await editor.SaveEditor()) throw new InvalidOperationException("Profile save failed");
            var original = library.Load().Single(item => item.Name == "Test");
            if (original.Preferences.ClipboardFileLimit != 512 || original.Preferences.CodecPreference != VideoCodecPreference.Av1 ||
                original.Preferences.AudioQuality != RelaxDesk.Core.Audio.SystemAudioQuality.Lossless ||
                original.VerifiedHostFingerprint is not null || original.CredentialId.HasValue ||
                original.AdditionalEndpoints?.Length != 1 || original.RequiredDirectEndpoint != original.Endpoint ||
                (int)original.AddressPreference != 1) throw new InvalidOperationException("Incorrect profile");
            if (!string.IsNullOrEmpty(editor._password.Text) || library.PendingPassword(original, original, "viewer") != pending ||
                new DesktopLibrary(directory.FullName).HasPassword(original) ||
                library.PendingPassword(original, original, "different") is not null)
                throw new IOException("Pending login was lost or crossed accounts");
            editor.SelectDevice(original);
            if (!editor._pendingHint.IsVisible || editor._savePassword.IsChecked != true || !string.IsNullOrEmpty(editor._password.Text))
                throw new IOException("Unexpected credential field state");
            editor._savePassword.IsChecked = false;
            if (!await editor.SaveEditor() || library.HasPassword(original))
                throw new IOException("Unchecked pending password retained");
            library.StagePassword(original, pending);
            editor._user.Text = "changed";
            editor._savePassword.IsChecked = true;
            if (!await editor.SaveEditor() || library.HasPassword(original))
                throw new IOException("Pending password survived account change");
            Console.WriteLine("PASS pending editor password isolation, reopening, opt-out and account switch");
            editor._computerName.Text = "Updated";
            if (!await editor.SaveEditor()) throw new InvalidOperationException("Profile edit failed");
            try
            {
                library.SaveProfile(original, original);
                throw new InvalidOperationException("Stale edit accepted");
            }
            catch (IOException) { }
            var exported = ComputerConnectionFile.Decode(ComputerConnectionFile.From(entry, null).Encode());
            var forgottenPaths = new List<Guid>();
            var destination = new DesktopLibrary(Path.Combine(directory.FullName, "import"))
            {
                ForgetDirectPath = forgottenPaths.Add
            };
            try
            {
                destination.Import(exported, new string('B', 64));
                throw new InvalidOperationException("Unconfirmed import accepted");
            }
            catch (InvalidDataException) { }
            destination.Import(exported, entry.VerifiedHostFingerprint!);
            if (destination.Load().Single().VerifiedHostFingerprint != entry.VerifiedHostFingerprint)
                throw new InvalidOperationException("Connection file identity lost");
            await Task.Delay(100);
            var verified = destination.Load().Single();
            var replacement = destination.SaveProfile(verified, verified with { Endpoint = new("127.0.0.4", 48200) }, resetTrust: true);
            if (replacement.Id == verified.Id || replacement.VerifiedHostFingerprint is not null ||
                replacement.CredentialId is not null || destination.Load().Length != 1)
                throw new IOException("Trust reset retained the old identity");
            try
            {
                destination.SaveProfile(verified, verified, resetTrust: true);
                throw new InvalidOperationException("Stale reset accepted");
            }
            catch (IOException) { }
            var staged = destination.SaveProfile(replacement, replacement with { UserName = "viewer" });
            destination.StagePassword(staged, pending);
            var moved = destination.SaveProfile(staged, staged with { Endpoint = new("127.0.0.5", 48200) }, resetTrust: true);
            if (destination.HasPassword(moved) || destination.HasPassword(staged))
                throw new IOException("Pending credential survived target replacement");
            destination.StagePassword(moved, pending);
            destination.Forget(moved);
            if (destination.HasPassword(moved)) throw new IOException("Pending credential survived removal");
            if (!forgottenPaths.SequenceEqual(new[] { verified.Id, staged.Id, moved.Id }))
                throw new IOException("Direct path invalidation did not match committed resets and removal");
            Console.WriteLine("PASS direct path invalidation on reset and removal, stale edit isolation");
            editor.DetachEditorForSession();
            await Task.Delay(150);
            if (!IsWindowEnabled(managerHandle) || !editor.IsVisible || editor.Owner is not null || !editor.ShowInTaskbar ||
                manager._sessions.Values.Single() != editor || editor._computerName.Text != "Updated")
                throw new IOException("Editor did not detach as an independent session");
            Console.WriteLine("PASS owned editor, bounded route list and independent session window");
            await VerifyViewport(editor);
            editor.SetToolbar(true);
            await Task.Delay(100);
            var systemMenu = editor._systemMenu;
            editor._status.Text = Strings.Get("Desktop.Connected");
            if (systemMenu == 0 || GetMenuState(systemMenu, SessionCommand, 0) == uint.MaxValue ||
                editor._chrome.IsVisible || editor._status.IsVisible || editor._toolbarSlot.Bounds.Height > 0)
                throw new IOException("Windowed desktop lost the system menu or retained the toolbar");
            SendWindowCommand(editor.TryGetPlatformHandle()!.Handle, 0x0112, SessionCommand, 0);
            await Task.Delay(200);
            if (!editor._sessionMenu.IsOpen) throw new IOException("Window menu did not open the session commands");
            editor._sessionMenu.Hide();
            editor._status.Text = Strings.Get("Desktop.DisplayMissing");
            if (!editor._status.IsVisible) throw new IOException("Windowed display warning hidden");
            editor._videoSlot.Child = editor._video;
            editor._video.IsVisible = true;
            editor.WindowState = WindowState.FullScreen;
            await Task.Delay(300);
            if (!editor._floating.IsOpen || TopLevel.GetTopLevel(editor._chrome) == editor ||
                editor._video.Surface.Handle == 0 || editor._chrome.Bounds.Width != 480)
                throw new InvalidOperationException("Fullscreen toolbar is not above the native surface");
            var captions = editor._chrome.GetVisualDescendants().OfType<Button>().ToArray();
            if (captions.Length != 5 || captions.Any(button => button.Bounds.Size != new Size(38, 32)))
                throw new IOException("Unexpected session toolbar button count or size");
            var fullscreenButton = captions.Single(button =>
                Avalonia.Automation.AutomationProperties.GetName(button) == Strings.Get("Ui.SessionToolbar.Text473"));
            if (captions.Any(button => string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(button))))
                throw new IOException("Missing toolbar accessibility name");
            editor._pin.IsChecked = false;
            editor._showHud.IsChecked = true;
            if (editor._collapse.IsEnabled || editor._chrome.Height != 82)
                throw new IOException("Statistics HUD allowed the unpinned toolbar to collapse");
            editor._showHud.IsChecked = false;
            if (!editor._collapse.IsEnabled || editor._chrome.Height != 40)
                throw new IOException("Toolbar did not resume automatic collapse");
            editor._pin.IsChecked = true;
            editor._toolbarPosition = 1;
            editor.PositionToolbar();
            await Task.Delay(100);
            if (Math.Abs(editor._floating.HorizontalOffset + 480 - editor.Bounds.Width) > 1)
                throw new InvalidOperationException("Incorrect toolbar offset");
            var corner = editor._chrome.PointToScreen(new Point(editor._chrome.Bounds.Width, 0));
            var right = editor.PointToScreen(new Point(editor.Bounds.Width, 0));
            if (Math.Abs(corner.X - right.X) > 2 || Math.Abs(corner.Y - right.Y) > 2)
                throw new InvalidOperationException($"Overlay outside top edge {corner} vs {right}");
            editor._video.FocusToolbar?.Invoke();
            await Task.Delay(100);
            if (!editor._sessionMenu.IsOpen) throw new InvalidOperationException("Session menu failed");
            var menuRows = (StackPanel)((ScrollViewer)editor._sessionMenu.Content!).Content!;
            if (menuRows.Bounds.Width < 280 || editor._zoomMenu.Bounds.Height < 32 ||
                editor._zoomMenu.FontSize != 13)
                throw new IOException("Unexpected session menu dimensions or type size");
            if (menuRows.Children.OfType<Separator>().Count() != 3 ||
                editor._prepareCopy.IsVisible || editor._transfer.IsVisible ||
                menuRows.Children.IndexOf(editor._prepareCopy) >= menuRows.Children.IndexOf(editor._zoomMenu) ||
                menuRows.Children.IndexOf(editor._audioButton) >= menuRows.Children.IndexOf(editor._statistics))
                throw new IOException("Incorrect session menu groups or unavailable transfer actions");
            Press(editor._zoomMenu, Key.Right);
            await Task.Delay(150);
            if (!editor._sessionMenu.IsOpen || !editor._zoomMenu.Flyout!.IsOpen ||
                editor._customZoom.Bounds.Width < 1 || !editor._customZoom.IsEffectivelyVisible)
                throw new IOException("Zoom submenu lost its parent or custom zoom input");
            Press(editor._zoomChoices[100], Key.Left);
            await Task.Delay(120);
            if (!editor._sessionMenu.IsOpen || editor._zoomMenu.Flyout.IsOpen)
                throw new IOException("Left arrow did not return to the parent session menu");
            Press(editor._zoomMenu, Key.Right);
            await Task.Delay(120);
            if (!editor._zoomMenu.Flyout.IsOpen) throw new IOException("Cannot reopen zoom submenu");
            editor._sessionMenu.Hide();
            await Task.Delay(150);
            if (editor._zoomMenu.Flyout.IsOpen || editor._sessionMenu.IsOpen)
                throw new IOException("Zoom submenu survived session menu dismissal");
            editor._video.FocusToolbar?.Invoke();
            await Task.Delay(100);
            Console.WriteLine("PASS session groups, unavailable file actions and nested zoom controls");
            var keys = editor._remoteShortcuts.Items.OfType<MenuItem>().Select(item => item.Tag).ToArray();
            if (!keys.SequenceEqual(Enum.GetValues<Core.Input.RemoteShortcut>().Cast<object>()) ||
                editor._secureAttention.IsVisible)
                throw new IOException("Unexpected shortcut menu order or locked-console permission");
            bool remote = false;
            var route = new ShortcutRouting(() => remote);
            const int tab = 0x09;
            if (!route.IsLocal(tab, 1 << 29, false)) throw new IOException("Local Alt+Tab lost");
            remote = true;
            if (!route.IsLocal(tab, 1 << 30, false) || !route.IsLocal(tab, 0, true) ||
                route.IsLocal(tab, 1 << 29, false)) throw new IOException("Local shortcut split across desktops");
            remote = false;
            if (route.IsLocal(tab, 1 << 30, false) || route.IsLocal(tab, 1 << 29, true))
                throw new IOException("Remote shortcut split across desktops");
            Console.WriteLine("PASS shortcut menu order and local/remote repeat and release pairing");
            editor._sessionMenu.Hide();
            await editor.CheckReconnectCover(reconnectGpu);
            editor.WindowState = WindowState.Normal;
            if (Avalonia.Automation.AutomationProperties.GetName(fullscreenButton) != Strings.Get("Ui.SessionToolbar.Text116"))
                throw new IOException("Stale fullscreen command after returning to the window");
            Console.WriteLine("PASS toolbar accessible commands and HUD auto-hide interlock");
            await Task.Delay(150);
            if (editor._floating.IsOpen || TopLevel.GetTopLevel(editor._chrome) != editor)
                throw new InvalidOperationException("Toolbar not restored");
            editor.SetToolbar(false);
            if (GetMenuState(systemMenu, SessionCommand, 0) != uint.MaxValue)
                throw new IOException("Session command remained after disconnect");
            Console.WriteLine("PASS windowed session system menu, warnings, fullscreen shortcut and command removal");
            editor._videoSlot.Child = null;
            editor.Close();
            var saved = library.Load().Single(item => item.Id == original.Id);
            manager.OpenDevice(saved, edit: true);
            var canceled = manager._sessions[saved.Id];
            await Task.Delay(150);
            canceled._computerName.Text = "Discard";
            canceled.GetVisualDescendants().OfType<Button>().Single(button => button.IsCancel)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            if (!IsWindowEnabled(managerHandle) || manager._sessions.Count != 0 ||
                library.Load().Single(item => item.Id == saved.Id).Name != saved.Name)
                throw new IOException("Cancel changed the profile or left the manager disabled");
            manager.OpenDevice(saved, edit: true);
            var reopened = manager._sessions[saved.Id];
            await Task.Delay(150);
            reopened._computerName.Text = "Saved edit";
            reopened._save.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            if (!IsWindowEnabled(managerHandle) || manager._sessions.Count != 0 ||
                library.Load().Single(item => item.Id == saved.Id).Name != "Saved edit")
                throw new IOException("Save did not update the record and return to the manager");
            Console.WriteLine("PASS existing profile cancel, reopen, save and manager reactivation");
            Console.WriteLine("PASS desktop profile save, direct routes, stale edits and toolbar");
            await VerifyFailedConnection(manager, library);
            await VerifyManagerShutdown(manager, library);
            Console.WriteLine("PASS desktop manager cards, search, compact list, favorites and window lifetime");
        }
        finally
        {
            if (manager.IsVisible) manager.Close();
            directory.Delete(recursive: true);
        }
    }
}
