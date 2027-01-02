using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Popup _refreshPopup = new() { Placement = PlacementMode.Top, IsLightDismissEnabled = false };
    private NetworkRefresh? _shownRefresh;

    private void HideRefreshOffer()
    {
        _refreshPopup.IsOpen = false;
        _refreshPopup.Child = null;
        _shownRefresh = null;
    }

    private void UpdateRefreshOffer(DesktopAttempt attempt)
    {
        if (_current != attempt || !IsVisible || WindowState == WindowState.Minimized ||
            _reconnect.IsOpen || !_video.IsVisible || attempt.RefreshOffer is not { } offer)
        {
            if (_shownRefresh.HasValue) HideRefreshOffer();
            return;
        }
        ShowRefreshOffer(attempt, offer);
    }

    private void ShowRefreshOffer(DesktopAttempt attempt, NetworkRefresh offer)
    {
        _refreshPopup.MaxWidth = Math.Clamp(_canvas.Bounds.Width - 24, 280, 660);
        if (_shownRefresh == offer && _refreshPopup.IsOpen) return;
        HideRefreshOffer();
        _shownRefresh = offer;
        var dismiss = new Button { Content = "×", Padding = new(8, 4), Margin = new(6, 0, 0, 0), Focusable = false };
        AutomationProperties.SetName(dismiss, Strings.Get("Viewer.DismissRefresh"));
        var apply = new Button { Content = Strings.Get("Viewer.ApplyRefresh"), Padding = new(12, 5),
            Margin = new(10, 0, 0, 0), Focusable = false };
        DockPanel.SetDock(dismiss, Dock.Right);
        DockPanel.SetDock(apply, Dock.Right);
        var message = new TextBlock
        {
            Text = Strings.Get(offer == NetworkRefresh.Weak ? "Viewer.RefreshWeak" : "Viewer.RefreshStable"),
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush.Parse(_palette.Text)
        };
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var card = new Border
        {
            Background = Brush.Parse(_palette.Surface), BorderBrush = Brush.Parse(_palette.Border),
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(14, 10),
            Child = new DockPanel { Children = { dismiss, apply, message } }
        };
        void Resolve(bool accepted)
        {
            if (_current != attempt || _refreshPopup.Child != card || attempt.Token.IsCancellationRequested) return;
            attempt.ResolveRefresh(offer, accepted);
            HideRefreshOffer();
        }
        dismiss.Click += (_, _) => Resolve(false);
        apply.Click += (_, _) => Resolve(true);
        _refreshPopup.Child = card;
        _refreshPopup.IsOpen = true;
    }
}
