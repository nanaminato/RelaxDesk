using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    internal Task ApplyAccessForVerification() => ApplyUnattended(() => true);

    internal async Task VerifyBootSettings(Action<bool> check, Func<Task> verify)
    {
        var previous = _trusted;
        try
        {
            SetTrusted([new string('A', 64)]);
            var row = _accessRows.Values.Single();
            check(!accessApply.IsEnabled && accessHint.Visibility == Visibility.Visible);
            row.Selected.IsChecked = true;
            UpdateAccessOptions();
            check(accessApply.IsEnabled);
            await verify();
        }
        finally { SetTrusted(previous); }
    }

    internal async Task VerifyAccessEditor(string output, Action<bool> check)
    {
        string primary = new('A', 64), another = new('C', 64);
        var old = _trusted;
        var oldPin = _sharingFingerprint;
        var original = LocalizationManager.Current.CurrentLanguageCode;
        try
        {
            // The synthetic Host generates a new ephemeral certificate on every restart.
            _sharingFingerprint = _serviceSnapshot!.Boot!.Pin;
            _trustedDetails[primary] = new(primary, "192.0.2.12", "Android");
            _trustedDetails[another] = new(another, "192.0.2.25", "Windows");
            SetTrusted([primary, another]);
            SelectSettingsCategory(SettingsCategory.Access);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check(_accessRows.Count == 2 && _accessRows[primary].Selected.IsChecked == true &&
                _accessRows[another].Selected.IsChecked == false);
            _accessRows[another].Selected.IsChecked = true;
            UpdateAccessOptions();
            _accessRows[another].Duration.SelectedIndex = 2;
            var now = DateTimeOffset.UtcNow;
            check(SelectedAccess(now) is [{ Expires: null }, { Expires: { } end }] && end == now.AddDays(1));
            _accessRows[primary].Selected.IsChecked = false;
            check(SelectedAccess(now).Single().Fingerprint == another);
            accessRestore.IsChecked = false;
            UpdateAccessOptions();
            check(!accessReconnect.IsEnabled && accessReconnect.IsChecked == false);
            _rowSignature = null;
            UpdateLockedAccessControls();
            check(SelectedAccess(now).Single().Fingerprint == primary && accessReconnect.IsChecked == true);
            Directory.CreateDirectory(output);
            foreach (var language in new[] { "zh-CN", "en", "fr", "es", "ja" })
            {
                LocalizationManager.Current.SetLanguage(language, persist: false);
                RefreshUnattended(true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                check(accessApply.IsEnabled && accessStatus.Text == Strings.Get("Ua.Ready") &&
                    accessDisable.IsVisible && !serviceSettings.LegacyAccess.IsVisible);
                var panel = settingsGroupAccess;
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth), (int)Math.Ceiling(panel.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var drawing = background.RenderOpen())
                    drawing.DrawRectangle((Brush)FindResource("AppBackground"), null, new Rect(panel.RenderSize));
                bitmap.Render(background);
                bitmap.Render(panel);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"access-{language}.png"));
                png.Save(file);
            }
            var snapshot = _serviceSnapshot;
            _serviceSnapshot = snapshot with { UpgradeRequired = true };
            RefreshUnattended(true);
            check(accessStatus.Text == Strings.Get("Ua.Upgrade") && accessApply.Content?.ToString() == Strings.Get("Ua.Update"));
            _serviceSnapshot = snapshot;
            RefreshUnattended(true);
            ObserveAccess(new("access-expired"));
            check(accessAlert.IsVisible && accessHistory.Text.Contains(Strings.Get("Ua.Ended")));
            ObserveAccess(new("access-rejected"));
            check(accessAlert.IsVisible && accessHistory.Text.Contains(Strings.Get("Ua.Rejected")));
            accessAlert.Visibility = Visibility.Collapsed;
        }
        finally
        {
            LocalizationManager.Current.SetLanguage(original, persist: false);
            _sharingFingerprint = oldPin;
            SetTrusted(old);
        }
    }
}
