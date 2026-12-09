using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ComputerManagerWindow : Window
{
    readonly ComputerLibrary _library;
    readonly ComputerThumbnails _thumbnails;
    readonly ComputerPresence _presence = new();
    readonly ComputerSessions _sessions = new();
    readonly CancellationTokenSource _lifetime = new();
    readonly SemaphoreSlim _writes = new(1, 1);
    readonly Dictionary<Guid, Card> _cards = [];
    readonly Dictionary<Guid, Window> _prompts = [];
    SavedComputers? _collection;
    Guid? _detailId;
    bool _shutdown, _exiting, _loadingLibrary;
    Task _refreshLoop = Task.CompletedTask;

    public static readonly DependencyProperty ListViewProperty =
        DependencyProperty.Register(nameof(ListView), typeof(bool), typeof(ComputerManagerWindow));
    public bool ListView { get => (bool)GetValue(ListViewProperty); private set => SetValue(ListViewProperty, value); }

    public ComputerManagerWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences")) { }

    readonly bool _periodicStatusRefresh;

    internal ComputerManagerWindow(string directory, bool periodicStatusRefresh = true)
    {
        this._periodicStatusRefresh = periodicStatusRefresh;
        _library = new(directory);
        _thumbnails = new(Path.Combine(directory, "device-thumbnails"));
        InitializeComponent();
        sort.SelectedIndex = 0;
        SizeChanged += (_, _) => UpdateDetails();
        var localization = LocalizationManager.Current;
        languages.ItemsSource = localization.AvailableLanguages;
        languages.SelectedValue = localization.CurrentLanguageCode;
        localization.LanguageChanged += RefreshLanguage;
        Closed += (_, _) => localization.LanguageChanged -= RefreshLanguage;
        if (periodicStatusRefresh)
        {
            NetworkChange.NetworkAddressChanged += PresenceNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += PresenceAvailabilityChanged;
            Closed += (_, _) =>
            {
                NetworkChange.NetworkAddressChanged -= PresenceNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= PresenceAvailabilityChanged;
            };
        }
        if (!App.VerificationMode) DiagnosticLogToggle.Bind(diagnostics, DiagnosticLogSetting.Viewer);
        _sessions.Changed += UpdateStatuses;
        _sessions.Connected += async (device, fingerprint) => await Perform(async () =>
        {
            await Write(() => _library.Change(current => current with
            {
                Entries = current.Entries.Select(entry => entry.Id == device.Id && entry.TrustKey == device.TrustKey &&
                    entry.VerifiedHostFingerprint == device.VerifiedHostFingerprint &&
                    DeviceDirectoryProtocol.IsHash(fingerprint)
                    ? entry with { LastConnectedAt = DateTimeOffset.UtcNow, VerifiedHostFingerprint = fingerprint }
                    : entry).ToArray()
            }));
        });
        _sessions.PreferencesChanged += async (device, before, after) => await Perform(() =>
            ChangeDevice(device.Id, entry => entry.TrustKey == device.TrustKey
                ? entry with { Preferences = MergeSessionPreferences(entry.Preferences, before, after) } : entry));
        _sessions.DisplayChanged += async (device, fingerprint, display) => await Perform(() =>
            ChangeDevice(device.Id, entry => entry.TrustKey == device.TrustKey && entry.VerifiedHostFingerprint == fingerprint
                ? entry with { PreferredDisplay = display } : entry));
        Loaded += Initialize;
        Closing += FinishClosing;
    }

    void PresenceNetworkChanged(object? sender, EventArgs args) => QueuePresenceInvalidation();
    void PresenceAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => QueuePresenceInvalidation();

    void QueuePresenceInvalidation() => _ = Dispatcher.InvokeAsync(() =>
    {
        if (_shutdown) return;
        _presence.Invalidate();
        UpdateStatuses();
    });

    async void Initialize(object sender, RoutedEventArgs args)
    {
        Loaded -= Initialize;
        await Perform(LoadLibrary);
    }

    async Task LoadLibrary()
    {
        if (_loadingLibrary || _collection is not null) return;
        _loadingLibrary = true;
        try
        {
            var loaded = await _library.Load();
            if (_shutdown) return;
            Apply(loaded);
            add.IsEnabled = true;
            importConnection.IsEnabled = true;
            if (_periodicStatusRefresh) _refreshLoop = RefreshPeriodically();
        }
        finally { _loadingLibrary = false; }
    }

    async void FinishClosing(object? sender, CancelEventArgs args)
    {
        if (_exiting) return;
        args.Cancel = true;
        if (_shutdown) return;
        _shutdown = true;
        _lifetime.Cancel();
        try { await _sessions.CloseAll(); }
        catch (Exception error) when (ComputerLibrary.StorageError(error)) { ViewerSessionLog.Record("device-session-close", error); }
        await _refreshLoop;
        await _writes.WaitAsync();
        _writes.Release();
        _lifetime.Dispose();
        _exiting = true;
        // The first Closing call may still be on the stack when nothing was running.
        _ = Dispatcher.BeginInvoke(Close);
    }

    void Apply(SavedComputers value)
    {
        _collection = value;
        saveThumbnails.IsChecked = value.SaveThumbnails;
        ListView = value.ListView;
        LocalizedText.Bind(viewMode, "Content", ListView ? "Devices.Cards" : "Devices.List");
        foreach (var stale in _cards.Keys.Except(value.Entries.Select(device => device.Id)).ToArray()) _cards.Remove(stale);
        foreach (var device in value.Entries)
        {
            if (!_cards.TryGetValue(device.Id, out var card) || card.Device != device)
                _cards[device.Id] = new Card(device, value.SaveThumbnails ? _thumbnails.Load(device.Id) : null);
            else if (!value.SaveThumbnails) card.Thumbnail = null;
        }
        UpdateStatuses();
        Render();
    }

    void Render()
    {
        if (devices is null || _collection is null) return;
        bool showSettings = settings.IsChecked == true;
        bool showRecent = recent.IsChecked == true;
        bool showFavorites = favorites.IsChecked == true;
        LocalizedText.Bind(heading, "Text", showSettings ? "Devices.Settings" : showRecent ? "Devices.Recent" : showFavorites ? "Devices.Favorites" : "Devices.All");
        settingsPanel.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        actions.Visibility = deviceScroll.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
        string query = search.Text.Trim();
        var filtered = _collection.Entries.Where(device =>
            (!showRecent || device.LastConnectedAt is not null || device.LegacyHistoryOrder is not null) && (!showFavorites || device.Favorite) &&
            (device.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             device.Address.Contains(query, StringComparison.OrdinalIgnoreCase)));
        var ordered = showRecent || sort.SelectedIndex == 1 ? filtered.OrderByDescending(device => device.LastConnectedAt).ThenBy(device => device.LegacyHistoryOrder ?? int.MaxValue) :
            filtered.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase);
        var shown = ordered.ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).Select(device => _cards[device.Id]).ToArray();
        devices.ItemsSource = shown;
        UpdateDetails();
        empty.Visibility = !showSettings && shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LocalizedText.Bind(emptyText, "Text", query.Length > 0 ? "Devices.NoMatches" :
            showRecent ? "Devices.NoRecent" : showFavorites ? "Devices.NoFavorites" : "Devices.Empty");
    }

    void UpdateStatuses()
    {
        foreach (var card in _cards.Values)
        {
            var phase = _sessions.Phase(card.Device.Id);
            string key = phase switch
            {
                ConnectionPhase.Connected => "Connected",
                ConnectionPhase.Connecting => "Connecting",
                ConnectionPhase.Failed => "Failed",
                _ => _presence.State(card.Device).ToString()
            };
            card.SetStatus(key, key == "Online" ? _presence.RoundTrip(card.Device) : null);
        }
    }

    async Task RefreshPeriodically()
    {
        try
        {
            await Refresh();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(_lifetime.Token)) await Refresh();
        }
        catch (OperationCanceledException) when (_shutdown) { }
    }

    Task Refresh() => _collection is null || _shutdown ? Task.CompletedTask :
        _presence.Refresh(_collection.Entries.Where(device => _sessions.Phase(device.Id) != ConnectionPhase.Connected).ToArray(), UpdateStatuses, _lifetime.Token);

    async Task Write(Func<Task<SavedComputers>> operation)
    {
        if (_shutdown) return;
        await _writes.WaitAsync();
        try { Apply(await operation()); }
        finally { _writes.Release(); }
    }

    async Task Perform(Func<Task> operation)
    {
        if (_shutdown) return;
        notice.Text = "";
        try { await operation(); }
        catch (OperationCanceledException) when (_shutdown) { }
        catch (Exception error) when (ComputerLibrary.StorageError(error))
        {
            ViewerSessionLog.Record("device-operation-failed", error);
            LocalizedText.Bind(notice, "Text", "Devices.StorageError");
        }
    }

    async Task Edit(SavedComputer? device)
    {
        if (_collection is null) return;
        ViewerCredential? credential = device is null ? null :
            await ReadCredential(device);
        var defaults = device?.Preferences ?? await Task.Run(_library.DefaultPreferences);
        if (_shutdown) return;
        var legacyDirectory = App.VerificationMode ? null : new DirectoryPreferences(host: false).Read();
        var directories = ComputerLibrary.DirectoryChoices(_collection, legacyDirectory);
        if (new ViewerWindow(null, managed: true).EditComputer(this, device, credential, defaults,
                directories, server => Write(() => _library.RememberDirectory(server))) is not { } result) return;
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

    async Task<ViewerCredential?> ReadCredential(SavedComputer device)
    {
        try { return await Task.Run(() => _library.ReadCredential(device) ?? _library.ReadLegacyCredential(device)); }
        catch (Exception error) when (ComputerLibrary.StorageError(error))
        {
            ViewerSessionLog.Record("device-credential-load", error);
            LocalizedText.Bind(notice, "Text", "Ui.SavedCredentials.Text099");
            return null;
        }
    }

    async Task Connect(Guid id, string? providedPassword = null)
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
            });
    }

    async Task SaveThumbnail(SavedComputer device, DecodedMedia frame)
    {
        if (_collection?.SaveThumbnails != true || !_cards.TryGetValue(device.Id, out var card) || card.Device.TrustKey != device.TrustKey) return;
        try
        {
            await _thumbnails.Save(device.Id, frame);
            if (_collection?.SaveThumbnails == true && _cards.TryGetValue(device.Id, out var current) && current.Device.TrustKey == device.TrustKey)
                current.Thumbnail = _thumbnails.Load(device.Id);
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error)) { ViewerSessionLog.Record("device-thumbnail-save", error); }
    }

    async Task<(ViewerCredential Credential, bool Remember)?> RequestCredential(SavedComputer device, CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource<(ViewerCredential Credential, bool Remember)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = CreateDialog("Devices.Password");
        var panel = (StackPanel)dialog.Content;
        var user = new TextBox { Text = device.UserName, MaxLength = PasswordVerifier.MaximumUserNameLength };
        var password = new PasswordBox { MaxLength = PasswordVerifier.MaximumPasswordLength };
        panel.Children.Add(LocalizedText.Bind(new Label { Target = user }, "Content", "Devices.User"));
        panel.Children.Add(user);
        panel.Children.Add(LocalizedText.Bind(new Label { Target = password }, "Content", "Devices.Password"));
        panel.Children.Add(password);
        var remember = LocalizedText.Bind(new CheckBox { Margin = new Thickness(0, 8, 0, 0) },
            "Content", "Devices.RememberPromptCredential");
        LocalizedText.Bind(remember, "ToolTip", "Viewer.RememberCredentialsTip");
        panel.Children.Add(remember);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);
        var buttons = DialogButtons(panel);
        (ViewerCredential Credential, bool Remember)? result = null;
        AddAction(buttons, "Viewer.Connect", () =>
        {
            string name = user.Text.Trim();
            if (!PasswordVerifier.ValidUserName(name) || !PasswordVerifier.ValidPasswordLength(password.Password.Length))
            {
                LocalizedText.Bind(status, "Text", "Ui.ConnectionLifecycle.Text462", PasswordVerifier.MinimumPasswordLength, PasswordVerifier.MaximumPasswordLength);
                return;
            }
            result = (new(name, password.Password), remember.IsChecked == true);
            dialog.Close();
        }, isDefault: true);
        AddAction(buttons, "Common.Cancel", dialog.Close);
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

    Window CreateDialog(string title)
    {
        var dialog = new Window
        {
            Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
            Content = new StackPanel { Width = 335, Margin = new Thickness(20) }
        };
        return LocalizedText.Bind(dialog, "Title", title);
    }

    static StackPanel DialogButtons(Panel panel)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(buttons);
        return buttons;
    }

    static void AddAction(Panel panel, string key, Action action, bool isDefault = false)
    {
        var button = LocalizedText.Bind(new Button { IsDefault = isDefault }, "Content", key);
        button.Click += (_, _) => action();
        panel.Children.Add(button);
    }

    async Task Rename(SavedComputer device)
    {
        var dialog = CreateDialog("Devices.Rename");
        var panel = (StackPanel)dialog.Content;
        var name = new TextBox { Text = device.Name, MaxLength = 96 };
        panel.Children.Add(LocalizedText.Bind(new Label { Target = name }, "Content", "Devices.Name"));
        panel.Children.Add(name);
        var buttons = DialogButtons(panel);
        AddAction(buttons, "Devices.Save", () => { if (name.Text.Trim().Length > 0) dialog.DialogResult = true; }, isDefault: true);
        AddAction(buttons, "Common.Cancel", dialog.Close);
        dialog.Loaded += (_, _) => { name.SelectAll(); name.Focus(); };
        if (dialog.ShowDialog() == true)
            await ChangeDevice(device.Id, entry => entry with { Name = name.Text.Trim() });
    }

    static ViewerPreferences MergeSessionPreferences(ViewerPreferences saved, ViewerPreferences before, ViewerPreferences after) =>
        VideoExperiencePresets.WithMatchingPreset(saved with
        {
            ExperiencePreset = before.ExperiencePreset != after.ExperiencePreset ? after.ExperiencePreset : saved.ExperiencePreset,
            VerticalSync = before.VerticalSync != after.VerticalSync ? after.VerticalSync : saved.VerticalSync,
            ScalingFilter = before.ScalingFilter != after.ScalingFilter ? after.ScalingFilter : saved.ScalingFilter,
            Gpu = before.Gpu != after.Gpu ? after.Gpu : saved.Gpu,
            EncoderPreference = before.EncoderPreference != after.EncoderPreference ? after.EncoderPreference : saved.EncoderPreference,
            VideoRateControl = before.VideoRateControl != after.VideoRateControl ? after.VideoRateControl : saved.VideoRateControl,
            VideoQualityQp = before.VideoQualityQp != after.VideoQualityQp ? after.VideoQualityQp : saved.VideoQualityQp,
            VideoGopSeconds = before.VideoGopSeconds != after.VideoGopSeconds ? after.VideoGopSeconds : saved.VideoGopSeconds,
            WindowsShortcuts = before.WindowsShortcuts != after.WindowsShortcuts ? after.WindowsShortcuts : saved.WindowsShortcuts,
            DecodeMode = before.DecodeMode != after.DecodeMode ? after.DecodeMode : saved.DecodeMode,
            RgbLossless = before.RgbLossless != after.RgbLossless ? after.RgbLossless : saved.RgbLossless,
            H264444 = before.H264444 != after.H264444 ? after.H264444 : saved.H264444,
            FramesPerSecond = before.FramesPerSecond != after.FramesPerSecond ? after.FramesPerSecond : saved.FramesPerSecond,
            Bitrate = before.Bitrate != after.Bitrate ? after.Bitrate : saved.Bitrate,
            VideoMaximumHeight = before.VideoMaximumHeight != after.VideoMaximumHeight ? after.VideoMaximumHeight : saved.VideoMaximumHeight,
            AutomaticQualityPreference = before.AutomaticQualityPreference != after.AutomaticQualityPreference ? after.AutomaticQualityPreference : saved.AutomaticQualityPreference,
            AutomaticResolutionReduction = before.AutomaticResolutionReduction != after.AutomaticResolutionReduction ? after.AutomaticResolutionReduction : saved.AutomaticResolutionReduction,
            AutomaticVideoQuality = before.AutomaticVideoQuality != after.AutomaticVideoQuality ? after.AutomaticVideoQuality : saved.AutomaticVideoQuality,
            Zoom = before.Zoom != after.Zoom ? after.Zoom : saved.Zoom
        });

    Task ChangeDevice(Guid id, Func<SavedComputer, SavedComputer> change) => Write(() => _library.Change(current =>
        current with { Entries = current.Entries.Select(entry => entry.Id == id ? change(entry) : entry).ToArray() }));

    async Task Delete(SavedComputer device)
    {
        if (MessageBox.Show(this, Strings.Format("Devices.DeleteConfirm", device.Name), Strings.Get("Devices.Delete"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        _sessions.Close(device.Id);
        await Write(() => _library.Delete(device.Id));
        ApprovedDirectPathCache.Desktop.Forget(device.Id);
        await _thumbnails.Delete(device.Id);
    }

    ContextMenu? ShowDeviceMenu(FrameworkElement control, PlacementMode placement, bool keyboard = false)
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
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15 }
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
        if (ActualWidth >= 790)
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

    void UpdateDetails()
    {
        if (detailPanel is null) return;
        if (settings.IsChecked == true || ActualWidth < 790 || _detailId is not { } id || !_cards.TryGetValue(id, out var card))
        {
            detailPanel.Visibility = Visibility.Collapsed;
            detailPanel.DataContext = null;
            return;
        }
        detailPanel.DataContext = card;
        detailPanel.Visibility = Visibility.Visible;
        var options = card.Device.Preferences;
        string transport = options.RgbLossless || options.H264444 || options.Network == 1 ? "TCP" :
            options.Network == 2 && card.Device.Relay is null ? "UDP" : Strings.Get("Common.Automatic");
        string height = options.VideoMaximumHeight is int limit ? $"{limit}p" : Strings.Get("Common.Automatic");
        string Label(string key) => Strings.Get(key).TrimEnd(' ', ':', '\uFF1A');
        detailProfile.Text = $"{Label("Viewer.MediaTransport")} · {transport}\n" +
            $"{Label("Devices.Resolution")} · {height}\n" +
            $"{Label("Viewer.FrameRateLimit")} · {options.FramesPerSecond} FPS";
    }

    void CloseDetails(object sender, RoutedEventArgs args)
    {
        _detailId = null;
        UpdateDetails();
    }

    async void EditDetails(object sender, RoutedEventArgs args)
    {
        if (detailPanel.DataContext is Card card) await Perform(() => Edit(card.Device));
    }

    void RefreshLanguage(object? sender, EventArgs args) => Dispatcher.BeginInvoke(() =>
    {
        languages.SelectedValue = LocalizationManager.Current.CurrentLanguageCode;
        UpdateStatuses();
        Render();
    });
    void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (languages.SelectedItem is LanguageOption option && LocalizationManager.Current.CurrentLanguageCode != option.Code)
            LocalizationManager.Current.SetLanguage(option.Code);
    }
    void PageClick(object sender, RoutedEventArgs args) => Render();
    void SearchChanged(object sender, TextChangedEventArgs args) => Render();
    void SortChanged(object sender, SelectionChangedEventArgs args) => Render();
    async void AddClick(object sender, RoutedEventArgs args) => await Perform(() => Edit(null));
    async void RefreshClick(object sender, RoutedEventArgs args) => await Perform(_collection is null ? LoadLibrary : Refresh);
    async void ViewClick(object sender, RoutedEventArgs args) => await Perform(() =>
        Write(() => _library.Change(current => current with { ListView = !current.ListView })));
    async void ThumbnailSettingClick(object sender, RoutedEventArgs args)
    {
        bool enabled = saveThumbnails.IsChecked == true;
        await Perform(async () =>
        {
            await Write(() => _library.Change(current => current with { SaveThumbnails = enabled }));
            if (!enabled) await ClearThumbnails();
        });
        saveThumbnails.IsChecked = _collection?.SaveThumbnails == true;
    }
    async void ClearThumbnailsClick(object sender, RoutedEventArgs args) => await Perform(ClearThumbnails);
    async Task ClearThumbnails()
    {
        await _thumbnails.Delete();
        foreach (var card in _cards.Values) card.Thumbnail = null;
    }

    async void DeviceClick(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).DataContext is Card card)
        {
            if (_prompts.TryGetValue(card.Device.Id, out var prompt)) prompt.Activate();
            else await Perform(() => Connect(card.Device.Id));
        }
    }
    void DeviceMenu(object sender, RoutedEventArgs args) => ShowDeviceMenu((FrameworkElement)sender, PlacementMode.Bottom, keyboard: ((FrameworkElement)sender).IsKeyboardFocused);
    void DeviceMenuKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Apps && (args.Key != Key.F10 || !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        args.Handled = true;
        ShowDeviceMenu((FrameworkElement)sender, PlacementMode.Bottom, keyboard: true);
    }
    void DeviceRightClick(object sender, MouseButtonEventArgs args)
    {
        args.Handled = true;
        ShowDeviceMenu((FrameworkElement)sender, PlacementMode.MousePoint);
    }

    sealed class Card(SavedComputer device, ImageSource? thumbnail) : INotifyPropertyChanged
    {
        public SavedComputer Device { get; } = device;
        public string Name => Device.Name;
        public string Address => Device.Address;
        public string FavoriteMark => Device.Favorite ? "★" : "";
        string _status = "";
        public string Status => _status;
        public Brush StatusColor { get; private set; } = Brushes.SlateGray;
        ImageSource? _preview = thumbnail;
        public ImageSource? Thumbnail
        {
            get => _preview;
            set { if (_preview != value) { _preview = value; PropertyChanged?.Invoke(this, new(nameof(Thumbnail))); } }
        }

        public void SetStatus(string key, TimeSpan? roundTrip = null)
        {
            string text = Strings.Get("Devices." + key);
            if (roundTrip is { } measured) text += $" · RTT {measured.TotalMilliseconds:F1} ms";
            if (_status == text) return;
            _status = text;
            StatusColor = key switch
            {
                "Connected" or "Online" => Brushes.SeaGreen,
                "Connecting" or "Checking" => Brushes.RoyalBlue,
                "Failed" or "Unverified" => Brushes.DarkOrange,
                _ => Brushes.SlateGray
            };
            PropertyChanged?.Invoke(this, new(nameof(Status)));
            PropertyChanged?.Invoke(this, new(nameof(StatusColor)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
