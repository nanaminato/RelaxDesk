using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private bool _editing;
    private readonly TextBlock _editorTitle = new() { Text = "RelaxDesk", FontSize = 22, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _editorSubtitle = new() { Text = Strings.Get("Viewer.WindowTitle"), FontSize = 11.5,
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _editorOptions = new() { Spacing = 12 };
    private readonly Button _save = new() { Content = Label("Save"), IsVisible = false };
    private readonly ComboBox _pictureMode = new()
    {
        ItemsSource = new[] { Strings.Get("Viewer.PictureStandard"), Strings.Get("Viewer.PictureHevc"),
            Strings.Get("Viewer.PictureH264"), Strings.Get("Viewer.PictureAv1"), Strings.Get("Viewer.PictureLossless") },
        SelectedIndex = 0
    };
    private readonly ComboBox _audioQuality = new()
    {
        ItemsSource = new[] { Strings.Get("Viewer.AudioQualityAutomatic"), Strings.Get("Viewer.AudioQualitySaver"),
            Strings.Get("Viewer.AudioQualityStandard"), Strings.Get("Viewer.AudioQualityHigh"), Strings.Get("Viewer.AudioQualityLossless") },
        SelectedIndex = 0
    };

    private ViewerPreferences MediaPreferences(ViewerPreferences options) => options with
    {
        CodecPreference = _pictureMode.SelectedIndex is >= 0 and < 4
            ? (VideoCodecPreference)_pictureMode.SelectedIndex : VideoCodecPreference.Auto,
        RgbLossless = _pictureMode.SelectedIndex == 4,
        AudioQuality = (SystemAudioQuality)Math.Max(0, _audioQuality.SelectedIndex)
    };

    private readonly TextBox _computerName = new() { MaxLength = 96 };
    private readonly TextBox _additional = new() { AcceptsReturn = true, MinHeight = 68, MaxLength = DirectEndpointList.MaximumTextLength };
    private readonly TextBox _required = new();
    private readonly ComboBox _family = new()
    {
        ItemsSource = Enum.GetNames<AddressFamilyPreference>().Select(Label).ToArray(), SelectedIndex = 0
    };
    private readonly ComboBox _path = new()
    {
        ItemsSource = new[] { Strings.Get("Common.Automatic"), Label("DirectOnly"), Label("RelayOnly"), Label("SpecifiedDirect") },
        SelectedIndex = 0
    };

    private Control BuildEditor(Grid address)
    {
        static StackPanel Field(Control control, string text)
        {
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = text }, control } };
        }
        address.Children.Clear();
        address.Children.Add(Field(_host, Label("HostAddress")));
        var port = Field(_port, Strings.Get("Common.Port"));
        Grid.SetColumn(port, 2);
        address.Children.Add(port);
        var password = Field(_password, Strings.Get("Viewer.Password"));
        Grid.SetColumn(password, 2);
        var credentials = new Grid { ColumnDefinitions = new("*,12,*"), Children =
            { Field(_user, Strings.Get("Viewer.UserName")), password } };
        var required = Field(_required, Label("RequiredEndpoint"));
        required.IsVisible = false;
        var help = new TextBlock { Text = Label("AddressHelp"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        _path.SelectionChanged += (_, _) =>
        {
            required.IsVisible = _path.SelectedIndex == (int)ConnectionPathPreference.SpecifiedDirect;
            _family.IsEnabled = _path.SelectedIndex != (int)ConnectionPathPreference.RelayOnly;
            help.Text = Label(_family.IsEnabled ? "AddressHelp" : "AddressRelay");
        };
        static TabItem Tab(string title, params Control[] fields)
        {
            var form = new StackPanel { Spacing = 12, Margin = new(6, 14, 12, 14) };
            foreach (var field in fields) form.Children.Add(field);
            return new TabItem { Header = new TextBlock { Text = title, FontSize = 14 }, Content = new ScrollViewer { Content = form } };
        }
        _route.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (var field in new Control[] { Field(_computerName, Label("Name")), _route, address, _relay,
            Field(_path, Label("PathPreference")), Field(_family, Label("AddressPreference")), help, required })
            _editorOptions.Children.Add(field);
        var tabs = new TabControl { Margin = new(20, 0), Items =
        {
            Tab(Label("ConnectionTab"), _editorOptions, credentials, _remember, _savePassword,
                new TextBlock { Text = Strings.Get("Desktop.TrustHint"), TextWrapping = TextWrapping.Wrap, FontSize = 12 }),
            Tab(Strings.Get("Viewer.TabDisplay"), Field(_initialQuality, Strings.Get("Viewer.ExperiencePreset")),
                Field(_pictureMode, Strings.Get("Viewer.PictureMode")),
                Field(_renderMode, Strings.Get("Viewer.GpuRendering"))),
            Tab(Strings.Get("Viewer.TabAdvanced"), Field(_network, Strings.Get("Viewer.MediaTransport")),
                Field(_audioQuality, Strings.Get("Viewer.AudioQuality")),
                Field(_additional, Label("AdditionalAddresses")), _clipboard)
        }};
        var header = new Border { Height = 78, Background = Brush.Parse(_palette.Surface),
            BorderBrush = Brush.Parse(_palette.Border), BorderThickness = new(0, 0, 0, 1), Padding = new(24, 0),
            Child = new DockPanel { Children = { _logo, new StackPanel { Margin = new(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, Children = { _editorTitle, _editorSubtitle } } } } };
        DockPanel.SetDock(header, Dock.Top);
        var cancel = new Button { Content = Strings.Get("Common.Cancel"), MinWidth = 82, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();
        _save.Click += async (_, _) => { if (await SaveEditor()) Close(); };
        var footer = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal,
            Margin = new(20, 12), Spacing = 8, Children = { _save, _connect, cancel } };
        DockPanel.SetDock(footer, Dock.Bottom);
        return new DockPanel { Background = Brush.Parse(_palette.Layer), Children = { header, footer, tabs } };
    }

    private async Task<bool> SaveEditor()
    {
        _save.IsEnabled = _connect.IsEnabled = _editorOptions.IsEnabled = false;
        try
        {
            ConnectionEndpoint? endpoint = null;
            if (!_relay.IsVisible && (!int.TryParse(_port.Text, out int port) ||
                !ConnectionHistory.TryEndpoint(_host.Text?.Trim(), port, out endpoint)))
            {
                _status.Text = Strings.Get("Desktop.InvalidAddress");
                return false;
            }
            var path = (ConnectionPathPreference)_path.SelectedIndex;
            ConnectionEndpoint? required = null;
            if (path == ConnectionPathPreference.SpecifiedDirect &&
                !DirectEndpointList.TryParseSingle(_required.Text ?? "", out required))
            {
                _status.Text = Label("RequiredEndpointInvalid");
                return false;
            }
            if (!DirectEndpointList.TryParse(_additional.Text ?? "", endpoint, out var additional))
            {
                _status.Text = Label("AdditionalAddressesInvalid");
                return false;
            }
            var previous = _selectedLogin;
            var route = _relay.IsVisible ? await _relay.Resolve(CancellationToken.None) : null;
            if (!IsVisible) return false;
            string name = _computerName.Text?.Trim() ?? "";
            if (name.Length == 0) name = route?.DeviceId ?? endpoint!.Address;
            var gpu = _renderMode.SelectedIndex == 0;
            var preferences = DesktopVideoOptions.Select(previous?.Preferences ?? ViewerPreferences.OfficeDefaults,
                _initialQuality.SelectedIndex) with { Network = _network.SelectedIndex, Gpu = gpu,
                    DecodeMode = gpu ? VideoDecodeMode.Auto : VideoDecodeMode.Software };
            var edited = new SavedComputer(previous?.Id ?? Guid.NewGuid(), name, endpoint, route,
                _user.Text?.Trim() ?? "", MediaPreferences(preferences), null, false, DateTimeOffset.UtcNow)
            {
                PathPreference = path, AddressPreference = (AddressFamilyPreference)_family.SelectedIndex,
                RequiredDirectEndpoint = required, AdditionalEndpoints = additional
            };
            _selectedLogin = _library.SaveProfile(previous, edited);
            _status.Text = Label("Saved");
            if (_managerOwner is { } owner)
            {
                if (_managerId == Guid.Empty)
                {
                    owner._sessions.Remove(_managerId);
                    _managerId = _selectedLogin.Id;
                    owner._sessions.Add(_managerId, this);
                }
                owner.RefreshDevices();
            }
            return true;
        }
        catch (Exception error) when (CredentialError(error) || error is ArgumentException or HttpRequestException or
            OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            _status.Text = Label("StorageError");
            return false;
        }
        finally { _save.IsEnabled = _connect.IsEnabled = _editorOptions.IsEnabled = true; }
    }
}
