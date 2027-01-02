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

}
