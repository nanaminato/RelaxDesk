using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private Window? _connectionQrWindow;

    private void ShowConnectionQr()
    {
        if (_sharingFingerprint is null || Host.ListeningEndpoint is not { } endpoint || _connectionQrWindow is not null)
            return;

        string[] addresses = ConnectionQr.DirectAddresses(endpoint.Address, Addresses());
        var relay = _directorySettings is { } server && _publishedDeviceId is { } id
            ? new ConnectionQrRelay(server, id) : null;
        if (addresses.Length == 0 && relay is null)
        {
            FluentDialog.ShowMessage(this, Strings.Get("Host.ConnectionQrUnavailable"), Strings.Get("Host.ConnectionQr"), FluentDialogTone.Warning);
            return;
        }

        string code;
        try { code = new ConnectionQr(endpoint.Port, addresses, relay).Encode(); }
        catch (ArgumentException)
        {
            FluentDialog.ShowMessage(this, Strings.Get("Host.ConnectionQrUnavailable"), Strings.Get("Host.ConnectionQr"), FluentDialogTone.Warning);
            return;
        }

        using var png = new MemoryStream(PngByteQRCodeHelper.GetQRCode(code, QRCodeGenerator.ECCLevel.M, 6));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = png;
        bitmap.EndInit();

        var content = new StackPanel();
        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = Strings.Get("Host.ConnectionQrHint"),
            LineHeight = 20
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        content.Children.Add(hint);

        var image = new Image { Source = bitmap, Height = 280, Width = 280 };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        var qrFrame = new Border
        {
            Background = Brushes.White,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = image
        };
        qrFrame.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        content.Children.Add(qrFrame);

        string title = Strings.Get("Host.ConnectionQr");
        var dialog = FluentDialog.CreateShell(this, title, content, out var actions, width: 410, headerTone: FluentDialogTone.Info, headerTitle: title);
        var close = FluentDialog.CreateButton(Strings.Get("Common.Close"), primary: true, isDefault: true, isCancel: true);
        close.Click += (_, _) => dialog.Close();
        actions.Children.Add(close);
        _connectionQrWindow = dialog;
        dialog.Closed += (_, _) => _connectionQrWindow = null;
        dialog.ShowDialog();
    }
}
