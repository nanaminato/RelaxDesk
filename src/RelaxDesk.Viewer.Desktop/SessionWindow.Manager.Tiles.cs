using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using RelaxDesk.Windows.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using RelaxDesk.Core.Localization;
using RelaxDesk.Viewer.Devices;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Core.Media;
using Avalonia.Styling;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private IEnumerable<SavedComputer> VisibleDevices(string query)
    {
        var filtered = _entries.Where(e => (_managerPage switch
        {
            Page.Favorites => e.Favorite,
            Page.Recent => e.LastConnectedAt.HasValue || e.LegacyHistoryOrder.HasValue,
            Page.Settings => false,
            _ => true
        }) && (e.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
               e.Address.Contains(query, StringComparison.OrdinalIgnoreCase)));
        return _managerPage == Page.Recent || _sort.SelectedIndex == 1
            ? filtered.OrderByDescending(e => e.LastConnectedAt).ThenBy(e => e.LegacyHistoryOrder ?? int.MaxValue)
            : filtered.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase);
    }


    private void UpdateManagerLayout()
    {
        var width = Math.Max(200, _viewport.Bounds.Width - 16);
        var columns = Math.Max(1, Math.Floor((width + 12) / 248));
        foreach (var tile in _devices.Children)
            tile.Width = _list ? width : Math.Clamp(Math.Floor(width / columns) - 12, 200, 320);
        _empty.IsVisible = _devices.Children.Count == 0;
        _empty.Text = Label(!string.IsNullOrWhiteSpace(_search.Text) ? "NoMatches" :
            _managerPage == Page.Recent ? "NoRecent" : _managerPage == Page.Favorites ? "NoFavorites" : "Empty");
        UpdateBadges();
    }

    private (string Key, string Text) DeviceStatus(SavedComputer entry)
    {
        var session = _sessions.GetValueOrDefault(entry.Id);
        string key = session?._connectionFailed == true ? "Failed" :
            session?._current?.InputReady == true ? "Connected" :
            session?._lifetime is not null ? "Connecting" : _presence.State(entry).ToString();
        string text = Label(key);
        if (key == "Online" && _presence.RoundTrip(entry) is { } latency)
            text += $" · RTT {latency.TotalMilliseconds:F1} ms";
        return (key, text);
    }

    private void UpdateBadges()
    {
        foreach (var (entry, badge) in _badges)
        {
            var (key, text) = DeviceStatus(entry);
            badge.Caption.Text = !_list && key is "Online" or "Offline" or "Unverified" ? Label("Card" + key) : text;
            badge.Dot.Fill = key switch
            {
                "Online" or "Connected" => _list ? Brush.Parse("#16A34A") : Brushes.LightGreen,
                "Checking" or "Connecting" => _list ? Brush.Parse("#2563EB") : Brushes.LightSkyBlue,
                "Unverified" or "Failed" => _list ? Brush.Parse("#D97706") : Brushes.Gold,
                _ => _list ? Brush.Parse("#94A3B8") : Brushes.LightGray
            };
            ToolTip.SetTip(badge.Panel, text);
            AutomationProperties.SetHelpText(badge.Tile, text);
            if (badge.Preview is { } preview) preview.Opacity = key == "Offline" ? 0.6 : 1.0;
        }
        UpdateDetails();
    }

    private void BuildDetails()
    {
        var close = new Button { Content = Glyph("\uE8BB", 10), Width = 28, Height = 28, MinHeight = 28,
            Padding = new(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => { _detailId = null; UpdateDetails(); };
        DockPanel.SetDock(close, Dock.Right);
        var connect = new Button { Margin = new(0, 0, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        connect.Classes.Add("accent");
        connect.Click += (_, _) => { if (_detailDevice is { } device) OpenDevice(device); };
        var edit = new Button { HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center };
        edit.Click += (_, _) => { if (_detailDevice is { } device) OpenDevice(device, true); };
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
        _translateDetails = () =>
        {
            ToolTip.SetTip(close, Label("Close"));
            AutomationProperties.SetName(close, Label("Close"));
            title.Text = Label("Details");
            connect.Content = Strings.Get("Viewer.Connect");
            edit.Content = Label("Edit");
            _detailDevice = null;
        };
        _translateDetails();
        _details.Child = new ScrollViewer { Content = new StackPanel { Children =
        {
            new DockPanel { Margin = new(0, 0, 0, 12), Children = { close, title } },
            _detailName, _detailAddress, _detailStatus, _detailProfile, connect, edit
        }}};
    }

    private void UpdateDetails()
    {
        var entry = _entries.FirstOrDefault(item => item.Id == _detailId);
        _details.IsVisible = _managerPage != Page.Settings && Bounds.Width >= 900 && entry is not null;
        if (!_details.IsVisible || entry is null) { _detailDevice = null; return; }
        if (_details.Child is null) BuildDetails();
        _detailStatus.Text = DeviceStatus(entry).Text;
        _detailAddress.Foreground = _detailProfile.Foreground = Brush.Parse(_palette.Secondary);
        if (ReferenceEquals(entry, _detailDevice)) return;
        _detailDevice = entry;
        ((ScrollViewer)_details.Child!).ScrollToHome();
        _detailName.Text = entry.Name;
        _detailAddress.Text = entry.Address;
        var options = entry.Preferences;
        string automatic = Strings.Get("Common.Automatic");
        string transport = options.Network == 1 ? "TCP" : options.Network == 2 && entry.Relay is null ? "UDP" : automatic;
        string resolution = options.VideoMaximumHeight is int height ? $"{height}p" : automatic;
        static string FieldLabel(string key) => Strings.Get(key).TrimEnd(' ', ':', '\uFF1A');
        _detailProfile.Text = $"{FieldLabel("Viewer.MediaTransport")} · {transport}\n" +
            $"{FieldLabel("Devices.Resolution")} · {resolution}\n" +
            $"{FieldLabel("Viewer.FrameRateLimit")} · {options.FramesPerSecond} FPS";
    }

    private void AddTile(SavedComputer entry, MenuItem rename, MenuItem favorite, MenuItem? forget, MenuItem remove)
    {
        var actions = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterClasses = { "deviceMenu" }
        };
        MenuItem AddAction(string key, string glyph, Action callback)
        {
            var item = new MenuItem { Header = Label(key), Icon = Glyph(glyph, 15) };
            item.Click += (_, _) => callback();
            actions.Items.Add(item);
            return item;
        }
        var connect = AddAction("CardConnect", "\uE7F4", () => OpenDevice(entry));
        connect.Header = Strings.Get("Viewer.Connect");
        var disconnect = AddAction("Disconnect", "\uE711", () =>
        {
            if (_sessions.TryGetValue(entry.Id, out var active) && active._lifetime is not null) active.Close();
        });
        AddAction("Edit", "\uE713", () => OpenDevice(entry, true));
        actions.Items.Add(rename);
        AddAction("ExportConnection", "\uE74E", () => ConnectionFile(entry));
        actions.Items.Add(favorite);
        var details = AddAction("Details", "\uE946", () => { _detailId = entry.Id; UpdateDetails(); });
        if (forget is not null) actions.Items.Add(forget);
        actions.Items.Add(new Separator());
        remove.Classes.Add("deviceDelete");
        actions.Items.Add(remove);
        foreach (var action in actions.Items.OfType<MenuItem>())
            TextOptions.SetTextRenderingMode(action, TextRenderingMode.Antialias);
        bool keyboard = false;
        actions.Opening += (_, _) =>
        {
            var active = _sessions.GetValueOrDefault(entry.Id);
            disconnect.IsVisible = active?._lifetime is not null && !active._connectionFailed;
            disconnect.Header = active?._current?.InputReady == true ? Label("Disconnect") : Strings.Get("Viewer.CancelConnection");
            details.IsVisible = Bounds.Width >= 900;
        };
        actions.Opened += (_, _) =>
        {
            if (keyboard) connect.Focus(NavigationMethod.Tab);
            keyboard = false;
        };
        var badge = new TextBlock { FontSize = 12, LineHeight = 15, Foreground = _list ? Brush.Parse(_palette.Secondary) : Brushes.White };
        badge.TextTrimming = TextTrimming.CharacterEllipsis;
        if (!_list) badge.FontWeight = FontWeight.SemiBold;
        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Margin = new(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center };
        var status = new DockPanel { Children = { dot, badge } };
        var stack = new StackPanel();
        Image? image = null;
        var overlay = new Border { Background = Brush.Parse("#40081223"), IsVisible = false,
            Child = new Border { Background = Brush.Parse("#EFFFFFFF"), CornerRadius = new(16), Padding = new(16, 6),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = Label("CardConnect"), FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#172538") } } };
        if (!_list)
        {
            image = new Image { Stretch = Stretch.UniformToFill };
            AddWallpaper(image, entry.Id);
            var art = new Grid { Background = Brush.Parse(_palette.Selection), ClipToBounds = true };
            var glyph = Glyph("\uE7F4", 36);
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.Foreground = Brush.Parse(_palette.AccentText);
            art.Children.Add(glyph);
            art.Children.Add(image);
            art.Children.Add(overlay);
            art.Children.Add(new Border { Background = Brush.Parse("#CC162334"), Padding = new(9, 4), Margin = new(9),
                CornerRadius = new(14), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Child = status });

            art.SizeChanged += (_, e) =>
            {
                art.Height = Math.Round(e.NewSize.Width * 9 / 16);
                art.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, art.Height + 7), 7, 7);
            };
            stack.Children.Add(art);
        }
        var star = Glyph("\uE735", 13);
        star.IsVisible = entry.Favorite;
        star.Foreground = Brush.Parse("#D97706");
        DockPanel.SetDock(star, Dock.Right);
        var name = new TextBlock { Text = entry.Name, FontSize = 15, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var address = new TextBlock { Text = entry.Address, FontSize = 12.5, Foreground = Brush.Parse(_palette.Secondary),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 3, 0, 0) };
        ToolTip.SetTip(address, entry.Address);
        var info = new StackPanel { Margin = new(12, 9, 46, 11),
            Children = { new DockPanel { Children = { star, name } }, address } };
        if (_list)
        {
            status.Margin = new(0, 6, 0, 0);
            info.Children.Add(status);
        }
        stack.Children.Add(info);
        var tile = new Button { Background = Brush.Parse(_palette.Surface), Padding = new(0), BorderBrush = Brush.Parse(_palette.Border),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = new(8), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = stack, ContextFlyout = actions, ClipToBounds = true };
        TextOptions.SetTextRenderingMode(tile, TextRenderingMode.Antialias);
        tile.Cursor = new Cursor(StandardCursorType.Hand);
        _badges.Add(entry, new(tile, status, dot, badge, image));
        AutomationProperties.SetName(tile, entry.Name);
        tile.PointerEntered += (_, _) => overlay.IsVisible = true;
        tile.PointerExited += (_, _) => overlay.IsVisible = false;
        tile.Click += (_, _) => OpenDevice(entry);
        var more = new Button
        {
            Content = Glyph("\uE712", 15), Flyout = actions, ContextFlyout = actions,
            Width = 32, Height = 30, Padding = new(0), Margin = new(0, 0, 7, 25),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        more.Classes.Add("deviceMore");
        AutomationProperties.SetName(more, Label("More"));
        more.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space) keyboard = true;
        }, RoutingStrategies.Tunnel);
        more.AddHandler(PointerPressedEvent, (_, _) => keyboard = false, RoutingStrategies.Tunnel);
        ToolTip.SetTip(more, Label("More"));
        foreach (var target in new[] { tile, more })
            target.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Apps && !(e.Key == Key.F10 && e.KeyModifiers.HasFlag(KeyModifiers.Shift))) return;
                e.Handled = true;
                keyboard = true;
                actions.ShowAt(target);
            }, RoutingStrategies.Tunnel);
        _devices.Children.Add(new Grid { Margin = new(0, 0, 12, 12), Children = { tile, more } });
    }

    private async void ConnectionFile(SavedComputer? entry)
    {
        var type = new FilePickerFileType(Label("ConnectionFile")) { Patterns = ["*.relaxdesk.json"] };
        try
        {
            if (entry is not null)
            {
                string? fallbackPin = null;
                if (entry.VerifiedHostFingerprint is null)
                {
                    try { fallbackPin = PasswordLoginSettings.ReadServerPin(entry.TrustKey); }
                    catch (Exception error) when (CredentialError(error)) { }
                }
                var bytes = ComputerConnectionFile.From(entry, fallbackPin).Encode();
                var safeName = string.Concat(entry.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "RelaxDesk";
                using var target = await StorageProvider.SaveFilePickerAsync(new()
                {
                    Title = Label("ExportConnection"), FileTypeChoices = [type], SuggestedFileName = safeName + ".relaxdesk.json"
                });
                if (target is null) return;
                await using var output = await target.OpenWriteAsync();
                output.SetLength(0);
                await output.WriteAsync(bytes);
                return;
            }
            var files = await StorageProvider.OpenFilePickerAsync(new() { Title = Label("ImportConnection"), FileTypeFilter = [type] });
            using var source = files.SingleOrDefault();
            if (source is null) return;
            await using var input = await source.OpenReadAsync();
            var buffer = new byte[ComputerConnectionFile.MaximumBytes + 1];
            int count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            var file = ComputerConnectionFile.Decode(buffer.AsSpan(0, count));
            var pin = new TextBox { PlaceholderText = "SHA-256", MaxLength = 128 };
            if (!await Prompt(Label("ConnectionFileConfirm"),
                $"{file.Name}\n{file.Endpoint} {file.Directory?.DeviceId}\n{Label("ConnectionFileFingerprint")}\n{file.HostFingerprint}",
                pin, CancellationToken.None, Label("ImportConnection"))) return;
            string confirmed = pin.Text?.Trim().ToUpperInvariant() ?? "";
            if (!RelaxDesk.Core.Rendezvous.DeviceDirectoryProtocol.IsHash(confirmed) ||
                file.HostFingerprint is { } expected && expected != confirmed)
            {
                _status.Text = Label("ConnectionFileMismatch");
                return;
            }
            _library.Import(file, confirmed);
            _status.Text = Label("ConnectionFileImported");
            RefreshDevices();
        }
        catch (InvalidDataException) { _status.Text = Label("ConnectionFileInvalid"); }
        catch (Exception error) when (CredentialError(error) || error is ArgumentException or FormatException)
        { _status.Text = Label("StorageError"); }
    }
}
