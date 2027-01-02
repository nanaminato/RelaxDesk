using RelaxDesk.Viewer.Connection;
using RelaxDesk.SharedUI;
using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

public sealed partial class ComputerManagerWindow : Window
{
    private async Task Edit(SavedComputer? device)
    {
        if (_collection is null) return;
        ViewerCredential? credential = device is null ? null :
            await ReadCredential(device);
        var defaults = device?.Preferences ?? await Task.Run(_library.DefaultPreferences);
        if (_shutdown) return;
        var directories = ComputerLibrary.DirectoryChoices(_collection);
        if (new ViewerWindow(null, managed: true).EditComputer(this, device, credential, defaults,
                directories, server => Write(() => _library.RememberDirectory(server)), ManageRelayServers) is not { } result) return;
        string oldAddress = device?.TrustKey ?? "";
        await Write(() => _library.Save(result.Device, result.Password, result.Remember));
        if (result.TrustReset is not null || device is not null && oldAddress != result.Device.TrustKey)
            ApprovedDirectPathCache.Desktop.Forget(result.Device.Id);
        if (result.TrustReset is { } reset)
            PasswordLoginSettings.SaveServerPin(reset, null);
        if (device is not null && oldAddress != result.Device.TrustKey)
        {
            await _thumbnails.Delete(device.Id);
            _cards[device.Id].Thumbnail = null;
        }
        if (result.Connect) _ = Perform(() => Connect(result.Device.Id, result.Password));
        _ = Perform(Refresh);
    }

    private async Task<ViewerCredential?> ReadCredential(SavedComputer device)
    {
        try { return await Task.Run(() => _library.ReadCredential(device) ?? _library.ReadLegacyCredential(device)); }
        catch (Exception error) when (ComputerLibrary.StorageError(error))
        {
            ViewerSessionLog.Record("device-credential-load", error);
            LocalizedText.Bind(notice, "Text", "Ui.SavedCredentials.Text099");
            return null;
        }
    }

    private async Task Connect(Guid id, string? providedPassword = null)
    {
        if (_collection?.Entries.FirstOrDefault(entry => entry.Id == id) is not { } device) return;
        ViewerCredential? remember = null;
        await _sessions.Open(device, async cancellation =>
        {
            if (providedPassword?.Length > 0) return new ViewerCredential(device.UserName, providedPassword);
            var saved = await ReadCredential(device);
            if (saved is not null || cancellation.IsCancellationRequested || _shutdown) return saved;
            var prompt = await RequestCredential(device, cancellation);
            if (prompt is { Remember: true }) remember = prompt.Value.Credential;
            return prompt?.Credential;
        }, () => _ = Perform(() => Connect(id)), () => _ = Perform(() => Edit(_collection?.Entries.FirstOrDefault(entry => entry.Id == id))),
            message => notice.Text = message, frame => _ = SaveThumbnail(device, frame), () =>
            {
                if (remember is not { } credential) return;
                remember = null;
                _ = Perform(() => Write(() => _library.Save(device with { UserName = credential.UserName },
                    credential.Password, remember: true, expected: device)));
            }, _cards.TryGetValue(device.Id, out var card) ? card.Thumbnail : null,
            _collection?.EffectiveThumbnailMode ?? ThumbnailSourceMode.Off,
            _thumbnails.ReadWallpaperHash(device.Id),
            (jpeg, sha256) => _ = SaveWallpaperThumbnail(device, jpeg, sha256));
    }

    private async Task SaveThumbnail(SavedComputer device, DecodedMedia frame)
    {
        if (_collection?.EffectiveThumbnailMode is null or ThumbnailSourceMode.Off ||
            !_cards.TryGetValue(device.Id, out var card) || card.Device.TrustKey != device.TrustKey) return;
        try
        {
            await _thumbnails.Save(device.Id, frame);
            if (_collection?.EffectiveThumbnailMode is not (null or ThumbnailSourceMode.Off) &&
                _cards.TryGetValue(device.Id, out var current) && current.Device.TrustKey == device.TrustKey)
                current.Thumbnail = _thumbnails.Load(device.Id);
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error)) { ViewerSessionLog.Record("device-thumbnail-save", error); }
    }

    private async Task SaveWallpaperThumbnail(SavedComputer device, byte[] jpeg, string sha256)
    {
        if (_collection?.EffectiveThumbnailMode != ThumbnailSourceMode.Wallpaper ||
            !_cards.TryGetValue(device.Id, out var card) || card.Device.TrustKey != device.TrustKey) return;
        try
        {
            await _thumbnails.SaveJpeg(device.Id, jpeg, sha256);
            if (_collection?.EffectiveThumbnailMode == ThumbnailSourceMode.Wallpaper &&
                _cards.TryGetValue(device.Id, out var current) && current.Device.TrustKey == device.TrustKey)
                current.Thumbnail = _thumbnails.Load(device.Id);
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error)) { ViewerSessionLog.Record("device-wallpaper-save", error); }
    }

    private async Task<(ViewerCredential Credential, bool Remember)?> RequestCredential(SavedComputer device, CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource<(ViewerCredential Credential, bool Remember)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = new StackPanel();
        var user = new TextBox { Text = device.UserName, MaxLength = PasswordVerifier.MaximumUserNameLength, Margin = new Thickness(0, 0, 0, 10) };
        var password = new PasswordBox { MaxLength = PasswordVerifier.MaximumPasswordLength };
        panel.Children.Add(LocalizedText.Bind(new Label { Target = user, Padding = new Thickness(0, 0, 0, 4) }, "Content", "Devices.User"));
        panel.Children.Add(user);
        panel.Children.Add(LocalizedText.Bind(new Label { Target = password, Padding = new Thickness(0, 0, 0, 4) }, "Content", "Devices.Password"));
        panel.Children.Add(password);
        var remember = LocalizedText.Bind(new CheckBox { Margin = new Thickness(0, 12, 0, 0) },
            "Content", "Devices.RememberPromptCredential");
        LocalizedText.Bind(remember, "ToolTip", "Viewer.RememberCredentialsTip");
        panel.Children.Add(remember);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
        panel.Children.Add(status);

        string title = Strings.Get("Devices.Password");
        var dialog = FluentDialog.CreateShell(this, title, panel, out var actions,
            width: 420, headerTone: FluentDialogTone.Security, headerTitle: title);
        (ViewerCredential Credential, bool Remember)? result = null;
        var connectBtn = FluentDialog.CreateButton(Strings.Get("Viewer.Connect"), primary: true, isDefault: true, margin: new Thickness(0, 0, 8, 0));
        var cancelBtn = FluentDialog.CreateButton(Strings.Get("Common.Cancel"), isCancel: true);
        connectBtn.Click += (_, _) =>
        {
            string name = user.Text.Trim();
            if (!PasswordVerifier.ValidUserName(name) || !PasswordVerifier.ValidPasswordLength(password.Password.Length))
            {
                LocalizedText.Bind(status, "Text", "Ui.ConnectionLifecycle.Text462", PasswordVerifier.MinimumPasswordLength, PasswordVerifier.MaximumPasswordLength);
                return;
            }
            result = (new(name, password.Password), remember.IsChecked == true);
            dialog.Close();
        };
        cancelBtn.Click += (_, _) => dialog.Close();
        actions.Children.Add(connectBtn);
        actions.Children.Add(cancelBtn);
        _prompts.Add(device.Id, dialog);
        dialog.Closed += (_, _) =>
        {
            password.Clear();
            _prompts.Remove(device.Id);
            completion.TrySetResult(result);
        };
        dialog.Loaded += (_, _) => { if (user.Text.Length == 0) user.Focus(); else password.Focus(); };
        using var registration = cancellation.Register(() => Dispatcher.BeginInvoke(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        dialog.Show();
        return await completion.Task;
    }

    private async Task Rename(SavedComputer device)
    {
        var body = new StackPanel();
        var name = new TextBox { Text = device.Name, MaxLength = 96 };
        var label = LocalizedText.Bind(new Label { Target = name, Padding = new Thickness(0, 0, 0, 6) }, "Content", "Devices.Name");
        body.Children.Add(label);
        body.Children.Add(name);

        var dialog = FluentDialog.CreateShell(this, Strings.Get("Devices.Rename"), body, out var actions,
            width: 420, headerTone: null, headerTitle: Strings.Get("Devices.Rename"));
        var save = FluentDialog.CreateButton(Strings.Get("Devices.Save"), primary: true, isDefault: true, margin: new Thickness(0, 0, 8, 0));
        var cancel = FluentDialog.CreateButton(Strings.Get("Common.Cancel"), isCancel: true);
        save.Click += (_, _) => { if (name.Text.Trim().Length > 0) dialog.DialogResult = true; };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        actions.Children.Add(save);
        actions.Children.Add(cancel);

        dialog.Loaded += (_, _) => { name.SelectAll(); name.Focus(); };
        if (dialog.ShowDialog() == true)
            await ChangeDevice(device.Id, entry => entry with { Name = name.Text.Trim() });
    }

    private static ViewerPreferences MergeSessionPreferences(ViewerPreferences saved, ViewerPreferences before, ViewerPreferences after)
    {
        bool pictureChanged = before.CodecPreference != after.CodecPreference ||
            before.RgbLossless != after.RgbLossless || before.H264444 != after.H264444;
        return VideoExperiencePresets.WithMatchingPreset(saved with
        {
            ExperiencePreset = before.ExperiencePreset != after.ExperiencePreset ? after.ExperiencePreset : saved.ExperiencePreset,
            VerticalSync = before.VerticalSync != after.VerticalSync ? after.VerticalSync : saved.VerticalSync,
            ScalingFilter = before.ScalingFilter != after.ScalingFilter ? after.ScalingFilter : saved.ScalingFilter,
            Gpu = before.Gpu != after.Gpu ? after.Gpu : saved.Gpu,
            EncoderPreference = before.EncoderPreference != after.EncoderPreference ? after.EncoderPreference : saved.EncoderPreference,
            VideoRateControl = before.VideoRateControl != after.VideoRateControl ? after.VideoRateControl : saved.VideoRateControl,
            VideoQualityQp = before.VideoQualityQp != after.VideoQualityQp ? after.VideoQualityQp : saved.VideoQualityQp,
            QsvIntraRefresh = before.QsvIntraRefresh != after.QsvIntraRefresh ? after.QsvIntraRefresh : saved.QsvIntraRefresh,
            NetworkRecommendations = before.NetworkRecommendations != after.NetworkRecommendations ? after.NetworkRecommendations : saved.NetworkRecommendations,
            VideoGopSeconds = before.VideoGopSeconds != after.VideoGopSeconds ? after.VideoGopSeconds : saved.VideoGopSeconds,
            WindowsShortcuts = before.WindowsShortcuts != after.WindowsShortcuts ? after.WindowsShortcuts : saved.WindowsShortcuts,
            DecodeMode = before.DecodeMode != after.DecodeMode ? after.DecodeMode : saved.DecodeMode,
            CodecPreference = pictureChanged ? after.CodecPreference : saved.CodecPreference,
            RgbLossless = pictureChanged ? after.RgbLossless : saved.RgbLossless,
            H264444 = pictureChanged ? after.H264444 : saved.H264444,
            FramesPerSecond = before.FramesPerSecond != after.FramesPerSecond ? after.FramesPerSecond : saved.FramesPerSecond,
            Bitrate = before.Bitrate != after.Bitrate ? after.Bitrate : saved.Bitrate,
            VideoMaximumHeight = before.VideoMaximumHeight != after.VideoMaximumHeight ? after.VideoMaximumHeight : saved.VideoMaximumHeight,
            AutomaticQualityPreference = before.AutomaticQualityPreference != after.AutomaticQualityPreference ? after.AutomaticQualityPreference : saved.AutomaticQualityPreference,
            AutomaticResolutionReduction = before.AutomaticResolutionReduction != after.AutomaticResolutionReduction ? after.AutomaticResolutionReduction : saved.AutomaticResolutionReduction,
            AutomaticVideoQuality = before.AutomaticVideoQuality != after.AutomaticVideoQuality ? after.AutomaticVideoQuality : saved.AutomaticVideoQuality,
            AdaptiveVideoReorder = before.AdaptiveVideoReorder != after.AdaptiveVideoReorder ? after.AdaptiveVideoReorder : saved.AdaptiveVideoReorder,
            HybridTextRefinement = before.HybridTextRefinement != after.HybridTextRefinement ? after.HybridTextRefinement : saved.HybridTextRefinement,
            PredictionParityBudgetPercent = before.PredictionParityBudgetPercent != after.PredictionParityBudgetPercent ? after.PredictionParityBudgetPercent : saved.PredictionParityBudgetPercent,
            ClipboardFileLimit = before.ClipboardFileLimit != after.ClipboardFileLimit ? after.ClipboardFileLimit : saved.ClipboardFileLimit,
            Zoom = before.Zoom != after.Zoom ? after.Zoom : saved.Zoom
        });
    }

    private Task ChangeDevice(Guid id, Func<SavedComputer, SavedComputer> change) => Write(() => _library.Change(current =>
        current with { Entries = current.Entries.Select(entry => entry.Id == id ? change(entry) : entry).ToArray() }));

    private async Task Delete(SavedComputer device)
    {
        if (!FluentDialog.Confirm(this, Strings.Format("Devices.DeleteConfirm", device.Name), Strings.Get("Devices.Delete"),
                confirmText: Strings.Get("Devices.Delete"), cancelText: Strings.Get("Common.Cancel"),
                tone: FluentDialogTone.Warning, destructive: true)) return;
        _sessions.Close(device.Id);
        await Write(() => _library.Delete(device.Id));
        ApprovedDirectPathCache.Desktop.Forget(device.Id);
        await _thumbnails.Delete(device.Id);
    }

}
