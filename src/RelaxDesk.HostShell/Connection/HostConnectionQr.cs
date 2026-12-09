using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;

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
            MessageBox.Show(this, Strings.Get("Host.ConnectionQrUnavailable"), Strings.Get("Host.ConnectionQr"));
            return;
        }

        string code;
        try { code = new ConnectionQr(endpoint.Port, addresses, relay).Encode(); }
        catch (ArgumentException)
        {
            MessageBox.Show(this, Strings.Get("Host.ConnectionQrUnavailable"), Strings.Get("Host.ConnectionQr"));
            return;
        }

        using var png = new MemoryStream(PngByteQRCodeHelper.GetQRCode(code, QRCodeGenerator.ECCLevel.M, 6));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = png;
        bitmap.EndInit();

        var content = new StackPanel { Margin = new(20) };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = Strings.Get("Host.ConnectionQrHint") };
        content.Children.Add(hint);
        var image = new Image { Source = bitmap, Height = 310, Width = 310, Margin = new(0, 12, 0, 0) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        content.Children.Add(image);
        var dialog = new Window
        {
            Owner = this,
            Title = Strings.Get("Host.ConnectionQr"),
            Width = 375,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = content
        };
        _connectionQrWindow = dialog;
        dialog.Closed += (_, _) => _connectionQrWindow = null;
        dialog.ShowDialog();
    }
}
