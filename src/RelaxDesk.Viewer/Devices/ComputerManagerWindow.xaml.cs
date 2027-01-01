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
    private readonly ComputerLibrary _library;
    private readonly ComputerThumbnails _thumbnails;
    private readonly ComputerPresence _presence = new();
    private readonly ComputerSessions _sessions = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Dictionary<Guid, Card> _cards = [];
    private readonly Dictionary<Guid, Window> _prompts = [];
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private SavedComputers? _collection;
    private Guid? _detailId;
    private bool _shutdown, _exiting, _loadingLibrary, _updatingThumbnailMode, _updatingClipboardFileLimit;
    private bool _relaySubpage;
    private RelayServersView? _relayView;
    private Task _refreshLoop = Task.CompletedTask;

    public static readonly DependencyProperty ListViewProperty =
        DependencyProperty.Register(nameof(ListView), typeof(bool), typeof(ComputerManagerWindow));
    public bool ListView { get => (bool)GetValue(ListViewProperty); private set => SetValue(ListViewProperty, value); }

    public static readonly DependencyProperty CompactSidebarProperty =
        DependencyProperty.Register(nameof(CompactSidebar), typeof(bool), typeof(ComputerManagerWindow));
    public bool CompactSidebar { get => (bool)GetValue(CompactSidebarProperty); private set => SetValue(CompactSidebarProperty, value); }

    public static readonly DependencyProperty TileWidthProperty =
        DependencyProperty.Register(nameof(TileWidth), typeof(double), typeof(ComputerManagerWindow), new PropertyMetadata(240d));
    public double TileWidth { get => (double)GetValue(TileWidthProperty); private set => SetValue(TileWidthProperty, value); }

    public ComputerManagerWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RelaxDesk", "preferences")) { }

    private readonly bool _periodicStatusRefresh;

    internal ComputerManagerWindow(string directory, bool periodicStatusRefresh = true)
    {
        _periodicStatusRefresh = periodicStatusRefresh;
        _library = new(directory);
        _thumbnails = new(Path.Combine(directory, "device-thumbnails"));
        InitializeComponent();
        DesktopAppearance.ApplyWindowChrome(this);
        DesktopAppearance.Configure(appearanceSelector);
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); Render(); };
        PreviewKeyDown += OnWindowPreviewKeyDown;
        DesktopAppearance.ThemeChanged += RefreshThemeBrushes;
        Closed += (_, _) =>
        {
            _searchDebounce.Stop();
            DesktopAppearance.ThemeChanged -= RefreshThemeBrushes;
        };
        sort.SelectedIndex = 0;
        SizeChanged += (_, _) => { UpdateAdaptiveLayout(); UpdateDetails(); };
        deviceScroll.SizeChanged += (_, _) => UpdateTileWidth();
        var localization = LocalizationManager.Current;
        languages.ItemsSource = localization.AvailableLanguages;
        languages.SelectedValue = localization.CurrentLanguageCode;
        LocalizedText.Bind(relaySettingsLink, nameof(Content), "Devices.Settings");
        LocalizedText.Bind(relaySettingsLink, nameof(ToolTip), "Directory.BackToSettings");
        LocalizedText.Bind(relayHeadingCurrent, nameof(TextBlock.Text), "Directory.ServerManagerTitle");
        localization.LanguageChanged += RefreshLanguage;
        Closed += (_, _) => localization.LanguageChanged -= RefreshLanguage;
        Closed += (_, _) => CancelRelaySettingsView();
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
        ConfigureClipboardFileLimitChoices();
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

    private void PresenceNetworkChanged(object? sender, EventArgs args) => QueuePresenceInvalidation();
    private void PresenceAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => QueuePresenceInvalidation();

    private void QueuePresenceInvalidation() => _ = Dispatcher.InvokeAsync(() =>
    {
        if (_shutdown) return;
        _presence.Invalidate();
        UpdateStatuses();
    });

    private async void Initialize(object sender, RoutedEventArgs args)
    {
        Loaded -= Initialize;
        await Perform(LoadLibrary);
    }

    private async Task LoadLibrary()
    {
        if (_loadingLibrary || _collection is not null) return;
        _loadingLibrary = true;
        try
        {
            var legacyPreferences = new DirectoryPreferences(host: false);
            var legacy = App.VerificationMode ? null : legacyPreferences.Read();
            var loaded = await _library.Load(legacy);
            if (legacy is not null)
            {
                try { legacyPreferences.Write(null); }
                catch (Exception error) when (ComputerLibrary.StorageError(error))
                { ViewerSessionLog.Record("directory-legacy-clear-failed", error); }
            }
            if (_shutdown) return;
            Apply(loaded);
            add.IsEnabled = true;
            importConnection.IsEnabled = true;
            if (_periodicStatusRefresh) _refreshLoop = RefreshPeriodically();
        }
        finally { _loadingLibrary = false; }
    }

    private async void FinishClosing(object? sender, CancelEventArgs args)
    {
        if (_exiting) return;
        args.Cancel = true;
        if (_shutdown) return;
        _shutdown = true;
        _searchDebounce.Stop();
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

    private void Apply(SavedComputers value)
    {
        _collection = value;
        var mode = value.EffectiveThumbnailMode;
        bool showThumbnails = mode != ThumbnailSourceMode.Off;
        _updatingThumbnailMode = true;
        try { thumbnailMode.SelectedIndex = (int)mode; }
        finally { _updatingThumbnailMode = false; }
        ListView = value.ListView;
        LocalizedText.Bind(viewMode, "Content", ListView ? "Devices.Cards" : "Devices.List");
        foreach (var stale in _cards.Keys.Except(value.Entries.Select(device => device.Id)).ToArray()) _cards.Remove(stale);
        foreach (var device in value.Entries)
        {
            if (!_cards.TryGetValue(device.Id, out var card) || card.Device != device)
                _cards[device.Id] = new Card(device, showThumbnails ? _thumbnails.Load(device.Id) : null);
            else if (!showThumbnails) card.Thumbnail = null;
            else if (card.Thumbnail is null) card.Thumbnail = _thumbnails.Load(device.Id);
        }
        UpdateStatuses();
        Render();
    }

    private void Render()
    {
        if (devices is null || _collection is null) return;
        bool showSettings = settings.IsChecked == true;
        bool showRelaySettings = showSettings && _relaySubpage;
        bool showRecent = recent.IsChecked == true;
        bool showFavorites = favorites.IsChecked == true;
        LocalizedText.Bind(heading, "Text", showSettings ? "Devices.Settings" :
            showRecent ? "Devices.Recent" : showFavorites ? "Devices.Favorites" : "Devices.All");
        heading.Visibility = showRelaySettings ? Visibility.Collapsed : Visibility.Visible;
        relayHeading.Visibility = showRelaySettings ? Visibility.Visible : Visibility.Collapsed;
        settingsPanel.Visibility = showSettings && !showRelaySettings ? Visibility.Visible : Visibility.Collapsed;
        relaySettingsPanel.Visibility = showRelaySettings ? Visibility.Visible : Visibility.Collapsed;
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

    private void UpdateStatuses()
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

    private async Task RefreshPeriodically()
    {
        try
        {
            await Refresh();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(_lifetime.Token)) await Refresh();
        }
        catch (OperationCanceledException) when (_shutdown) { }
    }

    private Task Refresh() => _collection is null || _shutdown ? Task.CompletedTask :
        _presence.Refresh(_collection.Entries.Where(device => _sessions.Phase(device.Id) != ConnectionPhase.Connected).ToArray(), UpdateStatuses, _lifetime.Token);

    private async Task Write(Func<Task<SavedComputers>> operation)
    {
        if (_shutdown) return;
        await _writes.WaitAsync();
        try { Apply(await operation()); }
        finally { _writes.Release(); }
    }

    private async Task Perform(Func<Task> operation)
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
