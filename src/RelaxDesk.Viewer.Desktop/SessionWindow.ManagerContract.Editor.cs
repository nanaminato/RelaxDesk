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
        foreach (bool reduce in new[] { true, false })
        {
            var saved = VideoExperiencePresets.Apply(new() { AutomaticResolutionReduction = reduce },
                VideoExperiencePreset.TextClarity);
            ViewerPreferences? selected = null;
            editor._changeQuality = (next, _) => selected = next;
            editor.PopulateQuality(DesktopVideoOptions.Settings(saved), saved, saved, scaling: true, standard: true);
            var presets = (MenuItem)editor._qualityMenu.Items.Last()!;
            ((MenuItem)presets.Items[(int)VideoExperiencePreset.Office]!).RaiseEvent(new(MenuItem.ClickEvent));
            editor._qualityMenu.Items.Clear();
            editor._changeQuality = null;
            if (selected?.ExperiencePreset != VideoExperiencePreset.Office ||
                selected.AutomaticResolutionReduction != reduce || selected.Zoom != (reduce ? 0 : 100))
                throw new IOException("Office did not respect adaptive resolution and viewport settings");
            editor.ApplyZoom(selected.Zoom);
            var office = Core.Display.VideoViewport.Calculate(2560, 1440, reduce ? 1920 : 2560, reduce ? 1080 : 1440, editor._view);
            if (office.DestinationWidth != 2560 || office.DestinationHeight != 1440)
                throw new IOException("Office left the remote desktop smaller than the viewport");
        }
        Console.WriteLine("PASS Office preset fits adaptive frames and keeps native resolution at 100%");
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
}
