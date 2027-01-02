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
    private ContextMenu? ShowDeviceMenu(FrameworkElement control, PlacementMode placement, bool keyboard = false)
    {
        if (control.DataContext is not Card card) return null;
        var device = card.Device;
        var menu = new ContextMenu
        {
            PlacementTarget = control, Placement = placement, Style = (Style)FindResource("DeviceFlyout"),
            FontFamily = FontFamily, FontSize = FontSize
        };
        void Item(string key, string glyph, Func<Task> action, bool destructive = false)
        {
            var item = LocalizedText.Bind(new MenuItem
            {
                Style = (Style)FindResource(destructive ? "DeviceFlyoutDelete" : "DeviceFlyoutItem"),
                Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15 }
            }, "Header", key);
            item.Click += async (_, _) => await Perform(action);
            menu.Items.Add(item);
        }

        Item("Viewer.Connect", "\uE7F4", () => Connect(device.Id));
        var phase = _sessions.Phase(device.Id);
        if (phase is ConnectionPhase.Connecting or ConnectionPhase.Connected)
            Item(phase == ConnectionPhase.Connected ? "Devices.Disconnect" : "Viewer.CancelConnection", "\uE711", () =>
            {
                _sessions.Close(device.Id);
                return Task.CompletedTask;
            });
        Item("Devices.Edit", "\uE713", () => Edit(device));
        Item("Devices.Rename", "\uE8AC", () => Rename(device));
        Item("Devices.ExportConnection", "\uE74E", () => ExportConnection(device));
        Item(device.Favorite ? "Devices.Unfavorite" : "Devices.Favorite", device.Favorite ? "\uE735" : "\uE734", () => ChangeDevice(device.Id, entry => entry with { Favorite = !entry.Favorite }));
        if (ActualWidth >= 900)
            Item("Devices.Details", "\uE946", () =>
            {
                _detailId = device.Id;
                UpdateDetails();
                return Task.CompletedTask;
            });
        menu.Items.Add(new Separator { Style = (Style)FindResource("DeviceFlyoutSeparator") });
        Item("Devices.Delete", "\uE74D", () => Delete(device), destructive: true);
        if (keyboard)
            menu.Opened += (_, _) => ((MenuItem)menu.Items[0]).Focus();
        menu.IsOpen = true;
        return menu;
    }

    private void UpdateAdaptiveLayout()
    {
        bool compact = ActualWidth > 0 && ActualWidth < 760;
        if (CompactSidebar != compact)
        {
            CompactSidebar = compact;
            sidebarColumn.Width = new GridLength(compact ? 60 : 212);
            sidebarPane.Padding = compact ? new Thickness(6, 18, 6, 14) : new Thickness(10, 18, 10, 14);
            brandHeader.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            brandHeader.Margin = compact ? new Thickness(0, 2, 0, 20) : new Thickness(10, 2, 0, 24);
            brandTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            mainContentDock.Margin = compact ? new Thickness(16, 14, 14, 12) : new Thickness(26, 22, 22, 16);
        }
        UpdateTileWidth();
    }

    private void UpdateTileWidth()
    {
        if (ListView || deviceScroll is null) return;
        double viewport = deviceScroll.ViewportWidth;
        if (viewport <= 0) viewport = deviceScroll.ActualWidth;
        if (viewport <= 40) return;
        const double gap = 12;
        int columns = Math.Max(1, (int)Math.Floor((viewport + gap) / 248d));
        double computed = Math.Floor((viewport - gap * columns) / columns);
        double clamped = Math.Clamp(computed, 200d, 320d);
        if (Math.Abs(TileWidth - clamped) >= 1d)
            TileWidth = clamped;
    }

    private void UpdateDetails()
    {
        if (detailPanel is null) return;
        if (settings.IsChecked == true || ActualWidth < 900 || _detailId is not { } id || !_cards.TryGetValue(id, out var card))
        {
            detailPanel.Visibility = Visibility.Collapsed;
            detailPanel.DataContext = null;
            return;
        }
        detailPanel.DataContext = card;
        detailPanel.Visibility = Visibility.Visible;
        var options = card.Device.Preferences;
        string transport = options.Network == 1 ? "TCP" :
            options.Network == 2 && card.Device.Relay is null ? "UDP" : Strings.Get("Common.Automatic");
        string height = options.VideoMaximumHeight is int limit ? $"{limit}p" : Strings.Get("Common.Automatic");
        string Label(string key) => Strings.Get(key).TrimEnd(' ', ':', '\uFF1A');
        detailProfile.Text = $"{Label("Viewer.MediaTransport")} · {transport}\n" +
            $"{Label("Devices.Resolution")} · {height}\n" +
            $"{Label("Viewer.FrameRateLimit")} · {options.FramesPerSecond} FPS";
    }

    private void CloseDetails(object sender, RoutedEventArgs args)
    {
        _detailId = null;
        UpdateDetails();
    }

    private async void EditDetails(object sender, RoutedEventArgs args)
    {
        if (detailPanel.DataContext is Card card) await Perform(() => Edit(card.Device));
    }

    private void RefreshLanguage(object? sender, EventArgs args) => Dispatcher.BeginInvoke(() =>
    {
        languages.SelectedValue = LocalizationManager.Current.CurrentLanguageCode;
        UpdateStatuses();
        Render();
    });

    private void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (languages.SelectedItem is LanguageOption option && LocalizationManager.Current.CurrentLanguageCode != option.Code)
            LocalizationManager.Current.SetLanguage(option.Code);
    }

    private void PageClick(object sender, RoutedEventArgs args)
    {
        LeaveRelaySettings();
        Render();
        PlayCurrentPageEntrance();
    }

    private void PlayCurrentPageEntrance()
    {
        UIElement target = settings.IsChecked == true
            ? (_relaySubpage ? relaySettingsPanel : settingsPanel)
            : deviceScroll;
        FluentMotion.PlayEntrance(target, offsetY: 16, durationMs: 200);
    }
    private void RefreshThemeBrushes(object? sender, EventArgs args) => Dispatcher.BeginInvoke(UpdateStatuses);

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (settings.IsChecked != true && search.IsVisible)
            {
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (settings.IsChecked != true && search.Text.Length > 0)
            {
                search.Text = "";
                _searchDebounce.Stop();
                Render();
                e.Handled = true;
            }
            else if (_detailId is not null)
            {
                _detailId = null;
                UpdateDetails();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (settings.IsChecked != true)
            {
                _ = Perform(_collection is null ? LoadLibrary : Refresh);
                e.Handled = true;
            }
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }
    private void SortChanged(object sender, SelectionChangedEventArgs args) => Render();
    private async void AddClick(object sender, RoutedEventArgs args) => await Perform(() => Edit(null));
    private async void RefreshClick(object sender, RoutedEventArgs args) => await Perform(_collection is null ? LoadLibrary : Refresh);

    private async void ViewClick(object sender, RoutedEventArgs args) => await Perform(() =>
        Write(() => _library.Change(current => current with { ListView = !current.ListView })));

    private async void ThumbnailModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_updatingThumbnailMode || _collection is null || thumbnailMode.SelectedIndex < 0) return;
        var selected = (ThumbnailSourceMode)thumbnailMode.SelectedIndex;
        if (!Enum.IsDefined(selected)) return;
        await Perform(async () =>
        {
            await Write(() => _library.Change(current => current with
            {
                ThumbnailMode = selected,
                SaveThumbnails = selected != ThumbnailSourceMode.Off
            }));
            if (selected == ThumbnailSourceMode.Off) await ClearThumbnails();
        });
        _updatingThumbnailMode = true;
        try { thumbnailMode.SelectedIndex = (int)(_collection?.EffectiveThumbnailMode ?? ThumbnailSourceMode.Off); }
        finally { _updatingThumbnailMode = false; }
    }

    private void RelayAdminClick(object sender, RoutedEventArgs args)
    {
        if (_collection is null) return;
        CancelRelaySettingsView();
        _relaySubpage = true;
        _relayView = new RelayServersView(ComputerLibrary.DirectoryChoices(_collection), RememberRelayServer, ForgetRelayServer,
            useEditorDialogs: true);
        relaySettingsHost.Content = _relayView;
        Render();
        FluentMotion.PlayEntrance(relaySettingsPanel, offsetY: 16, durationMs: 200);
    }

    private void RelayBackClick(object sender, RoutedEventArgs args)
    {
        LeaveRelaySettings();
        Render();
        FluentMotion.PlayEntrance(settingsPanel, offsetY: 12, durationMs: 180);
        relayAdmin.Focus();
    }

    private void LeaveRelaySettings()
    {
        _relaySubpage = false;
        CancelRelaySettingsView();
    }

    private void CancelRelaySettingsView()
    {
        _relayView?.CancelOperations();
        _relayView = null;
        if (relaySettingsHost is not null) relaySettingsHost.Content = null;
    }

    private Task RememberRelayServer(DeviceDirectorySettings server) =>
        Write(() => _library.RememberDirectory(server));

    private async Task<bool> ForgetRelayServer(DeviceDirectorySettings server)
    {
        if (_collection is not null && ComputerLibrary.DirectoryInUse(_collection, server)) return false;
        await Write(() => _library.ForgetDirectory(server));
        return true;
    }

    private IReadOnlyList<DeviceDirectorySettings> ManageRelayServers(Window owner)
    {
        if (_collection is null) return [];
        var servers = ComputerLibrary.DirectoryChoices(_collection);
        var manager = new RelayServersWindow(owner, servers, RememberRelayServer, ForgetRelayServer);
        manager.ShowDialog();
        return _collection is null ? [] : ComputerLibrary.DirectoryChoices(_collection);
    }

    private async void ClearThumbnailsClick(object sender, RoutedEventArgs args) => await Perform(ClearThumbnails);

    private void ConfigureClipboardFileLimitChoices()
    {
        _updatingClipboardFileLimit = true;
        try
        {
            clipboardFileLimit.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 128 }, "Content", "Viewer.ClipboardFileLimitDefault"));
            foreach (int limit in new[] { 256, 512, 1024 })
                clipboardFileLimit.Items.Add(new ComboBoxItem { Content = limit.ToString(), Tag = limit });
            int current = _library.DefaultPreferences().ClipboardFileLimit;
            if (!clipboardFileLimit.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, current)))
                clipboardFileLimit.Items.Add(new ComboBoxItem { Content = current.ToString(), Tag = current });
            clipboardFileLimit.SelectedValue = current;
        }
        finally { _updatingClipboardFileLimit = false; }
    }

    private async void ClipboardFileLimitChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_updatingClipboardFileLimit || _collection is null || clipboardFileLimit.SelectedValue is not int selected)
            return;
        await Perform(async () => await Write(() => _library.SaveClipboardFileLimit(selected)));
    }

    private async Task ClearThumbnails()
    {
        await _thumbnails.Delete();
        foreach (var card in _cards.Values) card.Thumbnail = null;
    }

    private async void DeviceClick(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).DataContext is Card card)
        {
            if (_prompts.TryGetValue(card.Device.Id, out var prompt)) prompt.Activate();
            else await Perform(() => Connect(card.Device.Id));
        }
    }

    private void DeviceMenu(object sender, RoutedEventArgs args) => ShowDeviceMenu((FrameworkElement)sender, PlacementMode.Bottom, keyboard: ((FrameworkElement)sender).IsKeyboardFocused);

    private void DeviceMenuKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Apps && (args.Key != Key.F10 || !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        args.Handled = true;
        ShowDeviceMenu((FrameworkElement)sender, PlacementMode.Bottom, keyboard: true);
    }

    private void DeviceRightClick(object sender, MouseButtonEventArgs args)
    {
        args.Handled = true;
        ShowDeviceMenu((FrameworkElement)sender, PlacementMode.MousePoint);
    }

    private sealed class Card(SavedComputer device, ImageSource? thumbnail) : INotifyPropertyChanged
    {
        private static readonly Brush FallbackSuccess = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)));
        private static readonly Brush FallbackInfo = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)));
        private static readonly Brush FallbackWarning = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06)));
        private static readonly Brush FallbackNeutral = Freeze(new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)));

        private static Brush Freeze(SolidColorBrush brush) { brush.Freeze(); return brush; }

        private static Brush ResolveStatusBrush(string key)
        {
            var (resourceKey, fallback) = key switch
            {
                "Connected" or "Online" => ("StatusSuccessDot", FallbackSuccess),
                "Connecting" or "Checking" => ("StatusInfoDot", FallbackInfo),
                "Failed" or "Unverified" => ("StatusWarningDot", FallbackWarning),
                _ => ("StatusNeutralDot", FallbackNeutral)
            };
            return Application.Current?.TryFindResource(resourceKey) as Brush ?? fallback;
        }

        public SavedComputer Device { get; } = device;
        public string Name => Device.Name;
        public string Address => Device.Address;
        public string FavoriteMark => Device.Favorite ? "\uE735" : "";
        private string _status = "";
        public string Status => _status;
        public string Badge { get; private set; } = "";
        public bool IsOffline { get; private set; }
        public Brush DotBrush { get; private set; } = Brushes.LightGray;
        public Brush StatusColor { get; private set; } = ResolveStatusBrush("");
        private ImageSource? _preview = thumbnail;
        public ImageSource? Thumbnail
        {
            get => _preview;
            set { if (_preview != value) { _preview = value; PropertyChanged?.Invoke(this, new(nameof(Thumbnail))); } }
        }

        public void SetStatus(string key, TimeSpan? roundTrip = null)
        {
            string text = Strings.Get("Devices." + key);
            if (roundTrip is { } measured) text += $" · RTT {measured.TotalMilliseconds:F1} ms";
            var nextColor = ResolveStatusBrush(key);
            if (_status == text && ReferenceEquals(StatusColor, nextColor)) return;
            bool textChanged = _status != text;
            bool colorChanged = !ReferenceEquals(StatusColor, nextColor);
            _status = text;
            Badge = key switch
            {
                "Online" => Strings.Get("Devices.CardOnline"),
                "Offline" => Strings.Get("Devices.CardOffline"),
                "Unverified" => Strings.Get("Devices.CardUnverified"),
                _ => text
            };
            DotBrush = key switch
            {
                "Online" or "Connected" => Brushes.LightGreen,
                "Checking" or "Connecting" => Brushes.LightSkyBlue,
                "Unverified" or "Failed" => Brushes.Gold,
                _ => Brushes.LightGray
            };
            IsOffline = key == "Offline";
            PropertyChanged?.Invoke(this, new(nameof(Badge)));
            PropertyChanged?.Invoke(this, new(nameof(DotBrush)));
            PropertyChanged?.Invoke(this, new(nameof(IsOffline)));
            StatusColor = nextColor;
            if (textChanged) PropertyChanged?.Invoke(this, new(nameof(Status)));
            if (colorChanged) PropertyChanged?.Invoke(this, new(nameof(StatusColor)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
