using Avalonia.Controls;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// The directory authenticates device discovery. Its result never replaces
// independent confirmation of the Host certificate on first connection.
internal sealed class RelayEditor : StackPanel
{
    private readonly TextBox _origin = new() { PlaceholderText = "https://relay.example.org" };
    private readonly TextBox _server = new() { PlaceholderText = "Relay 服务器 ID（GUID）" };
    private readonly TextBox _device = new() { PlaceholderText = "9 位设备 ID", MaxLength = 9 };
    private readonly TextBox _invitation = new() { PlaceholderText = "激活码（仅首次激活时填写）", PasswordChar = '●', MaxLength = 32 };

    internal RelayEditor()
    {
        Spacing = 8;
        Children.Add(_origin);
        Children.Add(_server);
        Children.Add(_device);
        Children.Add(_invitation);
        Children.Add(new TextBlock { Text = "激活码将提交到所填服务器。请先核对地址和服务器 ID。",
            FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
    }

    internal void Select(DeviceRelayTarget target)
    {
        _origin.Text = target.Directory.Origin.AbsoluteUri;
        _server.Text = target.Directory.ServerId.ToString();
        _device.Text = target.DeviceId;
        _invitation.Text = "";
    }

    internal async Task<DeviceRelayTarget> Resolve(CancellationToken token)
    {
        var settings = DeviceDirectorySettings.Parse(_origin.Text ?? "", _server.Text ?? "")
            ?? throw new ArgumentException("Invalid Relay origin or server ID");
        string id = _device.Text?.Trim() ?? "";
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) throw new ArgumentException("Invalid device ID");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => WindowsDeviceKey.OpenDesktopViewer(settings) };
        var code = _invitation.Text;
        _invitation.Text = "";
        if (!string.IsNullOrWhiteSpace(code)) await client.Redeem(code, timeout.Token);
        var entry = await client.Lookup(id, timeout.Token) ?? throw new InvalidDataException("Unknown device ID");
        return new(settings, entry.DeviceId, entry.HostFingerprint);
    }
}
