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
    private readonly ComboBox _logging = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _clipboardLimit = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private enum Page { All, Recent, Favorites, Settings }
    private Page? _managerPage;
    private SessionWindow? _managerOwner;
    private Guid _managerId;
    private readonly Dictionary<Guid, SessionWindow> _sessions = [];
    private bool _managerClosing;
    private bool AutomaticPresence { get; init; } = true;
    private readonly ComputerPresence _presence = new(desktop: true);
    private sealed record DeviceBadge(Button Tile, DockPanel Panel, Avalonia.Controls.Shapes.Ellipse Dot, TextBlock Caption, Image? Preview);
    private readonly Dictionary<SavedComputer, DeviceBadge> _badges = [];
    private readonly TextBlock _detailStatus = new() { FontSize = 12.5, Margin = new(0, 6, 0, 10), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detailName = new() { FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detailAddress = new() { FontSize = 12.5, Margin = new(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detailProfile = new() { FontSize = 12.5, Margin = new(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap };
    private SavedComputer? _detailDevice;
    private Action? _translateDetails;
    private readonly ComboBox _sort = new();
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _viewport = new();
    private bool _list;
    private readonly Image _logo = new() { Width = 40, Height = 40 };
    private readonly Border _details = new() { Width = 236, Padding = new(16), Margin = new(12, 0, 0, 0),
        CornerRadius = new(8), BorderThickness = new(1), IsVisible = false };
    private Guid? _detailId;
    private AppearancePalette _palette = AppearancePalette.For(AppearanceTheme.Light);
    private static string Label(string key) => Strings.Get("Devices." + key);
    private static TextBlock Glyph(string code, int size = 17) => new()
    {
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = code,
        FontSize = size, VerticalAlignment = VerticalAlignment.Center
    };

    private void BuildManager()
    {
        Title = "RelaxDesk";
        Width = 1060;
        Height = 720;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 14;
        var theme = _library.ReadAppearance();
        _palette = AppearancePalette.For(theme);
        const string assets = "avares://RelaxDesk.Viewer.Desktop/Assets/";
        using var logoStream = AssetLoader.Open(new Uri(assets + "viewer-logo.png"));
        using var iconStream = AssetLoader.Open(new Uri(assets + "viewer.ico"));
        Icon = new WindowIcon(iconStream);
        var logo = new Bitmap(logoStream);
        _logo.Source = logo;
        var brand = new TextBlock { Text = Title, FontSize = 17, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var sidebar = new StackPanel { Spacing = 4 };
        sidebar.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, Margin = new(9, 0, 0, 20),
            Children = { new Image { Source = logo, Width = 30, Height = 30 }, brand }
        });
        var heading = new TextBlock { FontSize = 26, FontWeight = FontWeight.Bold, Margin = new(0, 0, 0, 16) };
        var actions = new WrapPanel();
        var languages = LocalizationManager.Current;
        var available = languages.AvailableLanguages.ToArray();
        var language = new ComboBox { ItemsSource = available.Select(item => item.DisplayName).ToArray(),
            SelectedIndex = Array.FindIndex(available, item => item.Code == languages.CurrentLanguageCode) };
        var appearance = new ComboBox { SelectedIndex = -1 };
        var logCaption = new TextBlock { FontWeight = FontWeight.SemiBold };
        var level = _library.Logging.Level;
        var limitCaption = new TextBlock { FontWeight = FontWeight.SemiBold };
        int limit = 128;
        try { limit = _library.ClipboardLimit; }
        catch (Exception error) when (CredentialError(error)) { _status.Text = Label("StorageError"); }
        int[] limits = new[] { 128, 256, 512, 1024, limit }.Distinct().ToArray();
        var directories = new Button();

        var importWpf = new Button();
        importWpf.Click += async (_, _) => await ChooseWpfDraft();
        var clear = new Button();
        clear.Click += (_, _) =>
        {
            try { _library.ClearThumbnails(); ShowDevices(); }
            catch (Exception error) when (CredentialError(error)) { _status.Text = Label("StorageError"); }
        };
        var languageCaption = new TextBlock { FontWeight = FontWeight.SemiBold };
        var appearanceCaption = new TextBlock { FontWeight = FontWeight.SemiBold };
        var thumbnailCaption = new TextBlock { FontWeight = FontWeight.SemiBold };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        language.HorizontalAlignment = appearance.HorizontalAlignment = HorizontalAlignment.Stretch;
        var dividers = new List<Border>();
        Border Divider()
        {
            var line = new Border { Height = 1, Margin = new(0, 14) };
            dividers.Add(line);
            return line;
        }
        foreach (var selector in new[] { language, appearance, _logging, _clipboardLimit })
            selector.Margin = new(0, 6, 0, 0);
        directories.Padding = new(16, 7);
        directories.HorizontalAlignment = clear.HorizontalAlignment = importWpf.HorizontalAlignment = HorizontalAlignment.Left;
        _previewMode.Margin = new(0, 8);
        _previewMode.HorizontalAlignment = HorizontalAlignment.Stretch;
        note.FontSize = 12.5;
        note.Margin = new(0, 0, 0, 12);
        var card = new Border { Padding = new(20), CornerRadius = new(8), BorderThickness = new(1),
            MaxWidth = 540, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
            Child = new StackPanel { Children =
            {
                languageCaption, language, Divider(), appearanceCaption, appearance, Divider(),
                logCaption, _logging, Divider(), limitCaption, _clipboardLimit, Divider(),
                directories, Divider(), thumbnailCaption, _previewMode, note, clear, Divider(), importWpf
            }} };
        var settings = new ScrollViewer { Content = card };
        settings.PropertyChanged += (_, change) =>
        {
            if (change.Property == ScrollViewer.ViewportProperty && settings.Viewport.Width > 0)
                card.Width = Math.Min(540, settings.Viewport.Width);
        };
        var back = new Button { Content = Glyph("\uE72B"), IsVisible = false, Margin = new(0, 0, 10, 16) };
        DockPanel.SetDock(back, Dock.Left);
        var titleBar = new DockPanel { Children = { back, heading } };
        void Servers()
        {
            try
            {
                var rows = DirectoryRows(Servers);
                heading.Text = Strings.Get("Directory.ServerManagerTitle");
                back.IsVisible = true;
                settings.Content = new Border { Background = card.Background, BorderBrush = card.BorderBrush,
                    BorderThickness = card.BorderThickness, CornerRadius = card.CornerRadius, Padding = card.Padding, Child = rows };
                settings.ScrollToHome();
            }
            catch (Exception error) when (CredentialError(error)) { _status.Text = Label("StorageError"); }
        }
        directories.Click += (_, _) => Servers();
        ConfigurePreviews();
        var nav = new Dictionary<Page, (Button Button, TextBlock Caption, Border Indicator)>();
        back.Click += (_, _) => Navigate(Page.Settings);
        void Navigate(Page page)
        {
            back.IsVisible = false;
            if (settings.Content != card) settings.Content = card;
            _managerPage = page;
            heading.Text = Label(page.ToString());
            settings.IsVisible = page == Page.Settings;
            actions.IsVisible = _viewport.IsVisible = !settings.IsVisible;
            foreach (var (key, item) in nav)
            {
                item.Indicator.IsVisible = key == page;
                item.Button.Background = key == page ? Brush.Parse(_palette.Selection) : Brushes.Transparent;
            }
            ShowDevices();
        }
        foreach (var (page, symbol) in new[] { (Page.All, "\uE7F4"), (Page.Recent, "\uE823"), (Page.Favorites, "\uE734"), (Page.Settings, "\uE713") })
        {
            if (page == Page.Settings) sidebar.Children.Add(new Border { Height = 1, Background = Brush.Parse("#DDD"), Margin = new(6, 9) });
            var caption = new TextBlock { Text = Label(page.ToString()), VerticalAlignment = VerticalAlignment.Center };
            var indicator = new Border { Background = Brush.Parse(_palette.Accent), Width = 3, Height = 16, CornerRadius = new(2) };
            var button = new Button
            {
                Height = 38, Padding = new(0), BorderThickness = new(0), CornerRadius = new(5),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children =
                    { new Grid { Width = 3, Children = { indicator } }, Glyph(symbol), caption } }
            };
            ToolTip.SetTip(button, caption.Text);
            button.Click += (_, _) => Navigate(page);
            nav.Add(page, (button, caption, indicator));
            sidebar.Children.Add(button);
        }
        var lifetime = new CancellationTokenSource();
        var cancellation = lifetime.Token;
        Task activeScan = Task.CompletedTask;
        Task Scan()
        {
            if (_managerClosing || !activeScan.IsCompleted) return activeScan;
            return activeScan = RefreshPresence();
        }
        async Task RefreshPresence()
        {
            try { await _presence.Refresh(_entries.Where(entry => _sessions.GetValueOrDefault(entry.Id)?._current?.InputReady != true).ToArray(), UpdateBadges, cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        void OnNetworkChanged(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Scan());
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        Closed += (_, _) =>
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        };
        var buttons = new Dictionary<string, Button>();
        Button ActionButton(string label, Action action)
        {
            var button = new Button { Content = Label(label), Padding = new(14, 6) };
            button.Click += (_, _) => action();
            buttons.Add(label, button);
            actions.Children.Add(button);
            return button;
        }
        ActionButton("Add", () => OpenDevice(null)).Classes.Add("accent");
        ActionButton("ImportConnection", () => ConnectionFile(null));
        var refresh = ActionButton("Refresh", async () => { RefreshDevices(); await Scan(); });
        AddHandler(KeyDownEvent, (_, e) =>
        {
            bool devices = _managerPage != Page.Settings;
            switch (e.Key, e.KeyModifiers)
            {
                case (Key.F, KeyModifiers.Control) when devices && _search.IsEffectivelyVisible:
                    _search.Focus();
                    _search.SelectAll();
                    break;
                case (Key.Escape, KeyModifiers.None) when devices && !string.IsNullOrEmpty(_search.Text):
                    _search.Text = "";
                    break;
                case (Key.Escape, KeyModifiers.None) when _detailId is not null:
                    _detailId = null;
                    UpdateDetails();
                    break;
                case (Key.F5, KeyModifiers.None) when devices:
                    refresh.RaiseEvent(new(Button.ClickEvent));
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        _search.Width = 200;
        var searchIcon = Glyph("\uE721", 12);
        searchIcon.Margin = new(10, 0, 0, 0);
        _search.InnerLeftContent = searchIcon;
        _search.PlaceholderText = Label("Search");
        _search.TextChanged += (_, _) => ShowDevices();
        actions.Children.Add(_search);
        _sort.ItemsSource = new[] { Label("SortName"), Label("Recent") };
        _sort.SelectedIndex = 0;
        _sort.SelectionChanged += (_, _) => ShowDevices();
        actions.Children.Add(_sort);
        var toggle = ActionButton("List", () =>
        {
            try { _library.ToggleList(); RefreshDevices(); }
            catch (Exception error) when (CredentialError(error)) { _status.Text = Label("StorageError"); }
        });
        foreach (var control in actions.Children) control.Margin = new(0, 0, 8, 12);
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        var emptyIcon = Glyph("\uE7F4", 40);
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        var emptyState = new StackPanel { Spacing = 14, VerticalAlignment = VerticalAlignment.Center, Children = { emptyIcon, _empty } };
        _empty.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) emptyState.IsVisible = _empty.IsVisible;
        };
        _viewport.Content = new Grid { Children = { _devices, emptyState } };
        DockPanel.SetDock(_details, Dock.Right);
        _viewport.SizeChanged += (_, _) => UpdateManagerLayout();
        _status.Text = "";
        _status.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(titleBar, Dock.Top);
        DockPanel.SetDock(actions, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        var body = new DockPanel { Children = { titleBar, actions, _status, new DockPanel { Children = { _details, new Grid { Children = { settings, _viewport } } } } } };
        var surface = new Border { Background = Brush.Parse("#FAFAFA"), BorderBrush = Brush.Parse("#DDD"),
            BorderThickness = new(1, 1, 0, 0), CornerRadius = new(8, 0, 0, 0), Margin = new(0, 6, 0, 0), Child = body };
        var rail = new Border { Child = sidebar };
        DockPanel.SetDock(rail, Dock.Left);
        Content = new DockPanel { Children = { rail, surface } };
        void Layout(double width)
        {
            bool compact = width < 760;
            rail.Width = compact ? 60 : 212;
            rail.Padding = compact ? new(6, 18) : new(10, 18, 10, 14);
            brand.IsVisible = !compact;
            foreach (var item in nav.Values) item.Caption.IsVisible = !compact;
            surface.Padding = compact ? new(16, 14, 14, 12) : new(26, 22, 22, 16);
            toggle.Content = Label(_list ? "Cards" : "List");
            UpdateDetails();
        }
        toggle.Click += (_, _) => Layout(Bounds.Width);
        SizeChanged += (_, _) => Layout(Bounds.Width);
        void Paint()
        {
            Resources["DeviceHover"] = Brush.Parse(_palette.Hover);
            Resources["DeviceBorder"] = Brush.Parse(_palette.Border);
            Resources["DeviceAccent"] = Brush.Parse(_palette.Accent);
            Resources["DeviceSecondary"] = Brush.Parse(_palette.Secondary);
            Resources["DeviceText"] = Brush.Parse(_palette.Text);
            Resources["DeviceSurface"] = Brush.Parse(_palette.Surface);
            Resources["DeviceDanger"] = Brush.Parse(SemanticPalette.For(theme).DangerText);
            RequestedThemeVariant = theme == AppearanceTheme.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Background = Brush.Parse(_palette.Background);
            Foreground = Brush.Parse(_palette.Text);
            foreach (var line in dividers) line.Background = Brush.Parse(_palette.Border);
            card.Background = _details.Background = Brush.Parse(_palette.Surface);
            card.BorderBrush = _details.BorderBrush = surface.BorderBrush = Brush.Parse(_palette.Border);
            surface.Background = Brush.Parse(_palette.Layer);
            emptyIcon.Foreground = Brush.Parse(_palette.AccentText);
            foreach (var item in nav.Values) item.Indicator.Background = Brush.Parse(_palette.Accent);
        }
        bool translating = false;
        _logging.DropDownOpened += (_, _) =>
        {
            level = _library.Logging.Level;
            _logging.SelectedIndex = (int)level;
        };
        _logging.SelectionChanged += (_, _) =>
        {
            if (translating || _logging.SelectedIndex < 0 || _logging.SelectedIndex == (int)level) return;
            try
            {
                var selected = (DiagnosticLogLevel)_logging.SelectedIndex;
                _library.Logging.SetLevel(selected);
                level = selected;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                level = _library.Logging.Level;
                _logging.SelectedIndex = (int)level;
                _status.Text = Strings.Get("Diagnostics.LoggingSaveFailed");
            }
        };
        _clipboardLimit.SelectionChanged += (_, _) =>
        {
            int index = _clipboardLimit.SelectedIndex;
            if (translating || index < 0 || limits[index] == limit) return;
            try
            {
                _library.SetClipboardLimit(limits[index]);
                limit = limits[index];
                RefreshDevices();
            }
            catch (Exception error) when (CredentialError(error))
            {
                _clipboardLimit.SelectedIndex = Array.IndexOf(limits, limit);
                _status.Text = Label("StorageError");
            }
        };
        void Translate()
        {
            translating = true;
            try
            {
                _translateDetails?.Invoke();
                languageCaption.Text = Strings.Get("Common.Language");
                appearanceCaption.Text = Strings.Get("Appearance.Title");
                logCaption.Text = Strings.Get("Diagnostics.LogLevel");
                Avalonia.Automation.AutomationProperties.SetName(_logging, Strings.Get("Diagnostics.EnableLogging"));
                _logging.ItemsSource = Enum.GetNames<DiagnosticLogLevel>().Select(name => Strings.Get("Diagnostics.Level" + name)).ToArray();
                _logging.SelectedIndex = (int)level;
                limitCaption.Text = Strings.Get("Viewer.ClipboardFileLimit");
                _clipboardLimit.ItemsSource = limits.Select(value => value == 128
                    ? Strings.Get("Viewer.ClipboardFileLimitDefault") : value.ToString()).ToArray();
                _clipboardLimit.SelectedIndex = Array.IndexOf(limits, limit);
                thumbnailCaption.Text = Label("DesktopThumbnails");
                note.Text = Label("ThumbnailNote");
                clear.Content = Label("ClearThumbnails");
                directories.Content = Strings.Get("Directory.ManageServers");
                ToolTip.SetTip(back, Strings.Get("Directory.BackToSettings"));
                importWpf.Content = Strings.Get("Desktop.WpfCopy");
                appearance.ItemsSource = Enum.GetNames<AppearanceTheme>().Select(name => Strings.Get("Appearance." + name)).ToArray();
                appearance.SelectedIndex = (int)theme;
                int index = _sort.SelectedIndex;
                _sort.ItemsSource = new[] { Label("SortName"), Label("Recent") };
                _sort.SelectedIndex = index;
                _search.PlaceholderText = Label("Search");
                _loadingMode = true;
                int mode = _previewMode.SelectedIndex;
                _previewMode.ItemsSource = Enum.GetNames<ThumbnailSourceMode>().Select(name => Label("ThumbnailMode." + name)).ToArray();
                _previewMode.SelectedIndex = mode;
                foreach (var (key, item) in nav)
                {
                    item.Caption.Text = Label(key.ToString());
                    ToolTip.SetTip(item.Button, item.Caption.Text);
                }
                foreach (var (key, button) in buttons) button.Content = Label(key);
                toggle.Content = Label(_list ? "Cards" : "List");
            }
            finally { _loadingMode = translating = false; }
        }
        Paint();
        Translate();
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedIndex < 0 || !languages.SetLanguage(available[language.SelectedIndex].Code)) return;
            Translate();
            Navigate(Page.Settings);
        };
        appearance.SelectionChanged += (_, _) =>
        {
            if (translating || appearance.SelectedIndex < 0) return;
            try
            {
                var selected = (AppearanceTheme)appearance.SelectedIndex;
                if (selected == theme) return;
                _library.SaveAppearance(selected);
                theme = selected;
                _palette = AppearancePalette.For(theme);
                Paint();
                Navigate(Page.Settings);
            }
            catch (Exception error) when (CredentialError(error))
            {
                appearance.SelectedIndex = (int)theme;
                _status.Text = Label("StorageError");
            }
        };
        Navigate(Page.All);
        RefreshDevices();
        Layout(Width);
        Task refreshLoop = Task.CompletedTask;
        Opened += (_, _) => refreshLoop = RefreshPeriodically();
        async Task RefreshPeriodically()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            try
            {
                do
                {
                    if (AutomaticPresence) await Scan();
                } while (await timer.WaitForNextTickAsync(cancellation));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        bool readyToClose = false;
        Closing += async (_, args) =>
        {
            if (readyToClose || args.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
            args.Cancel = true;
            if (_managerClosing) return;
            _managerClosing = true;
            IsEnabled = false;
            lifetime.Cancel();
            var children = _sessions.Values.ToArray();
            var closed = children.Select(child =>
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                child.Closed += (_, _) => completion.TrySetResult();
                return completion.Task;
            }).ToArray();
            foreach (var child in children) child.Close();
            await Task.WhenAll(closed);
            await Task.WhenAll(refreshLoop, activeScan);
            readyToClose = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); });
        };
        Closed += (_, _) =>
        {
            _managerClosing = true;
            lifetime.Cancel();
            lifetime.Dispose();
            foreach (var child in _sessions.Values.ToArray()) child.Close();
            ClearWallpapers();
            logo.Dispose();
        };
    }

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

    private async Task ChooseWpfDraft()
    {
        try
        {
            var drafts = DesktopLibrary.WpfDrafts();
            if (drafts.Length == 0) { _status.Text = Label("Empty"); return; }
            var list = new ListBox
            {
                ItemsSource = drafts.Select(device => $"{device.Name} · {device.Address}").ToArray(),
                SelectedIndex = 0, MaxHeight = 300
            };
            if (!await Prompt(Strings.Get("Desktop.WpfCopy"), Strings.Get("Desktop.WpfCopyHint"), list,
                CancellationToken.None, Label("Edit")) || list.SelectedIndex < 0) return;
            var draft = drafts[list.SelectedIndex];
            var existing = _library.Load().FirstOrDefault(item => item.TrustKey == draft.TrustKey);
            OpenDevice(existing, edit: true, draft: existing is null ? draft : null);
        }
        catch (Exception error) when (CredentialError(error) || error is NotSupportedException)
        { _status.Text = Label("StorageError"); }
    }

    private void OpenDevice(SavedComputer? entry, bool edit = false, SavedComputer? draft = null)
    {
        if (_managerClosing) return;
        var id = entry?.Id ?? Guid.Empty;
        // A modal editor can coexist with the session it edits. Keep the session keyed by
        // device and use the temporary editor slot until the session ends or the editor closes.
        if (edit && entry is not null && _sessions.GetValueOrDefault(id) is
            { _lifetime: not null, _connectionFailed: false }) id = Guid.Empty;
        if (_sessions.TryGetValue(id, out var existing))
        {
            if (edit && existing._connectionFailed)
            {
                existing.ReopenFailedDevice(true);
                return;
            }
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var child = new SessionWindow(null, _library) { _managerOwner = this, Icon = Icon };
        child._logo.Source = _logo.Source;
        child._editorTitle.Text = Label(entry is null ? "Add" : edit ? "Edit" : "CardConnect");
        child._editorSubtitle.Text = entry?.Name;
        child._editorSubtitle.IsVisible = entry is not null;
        child._status.Text = "";
        child._routes.IsVisible = child._editorOptions.IsVisible = edit || entry is null;
        child._editing = edit || entry is null;
        child._save.IsVisible = child._editing;
        child._credentials.IsExpanded = !child._editing;
        if (child._editing)
        {
            child._save.IsDefault = true;
            child.Opened += (_, _) => child._computerName.Focus();
            child._connect.Content = Label("SaveConnect");
            child._remember.IsChecked = true;
            child._remember.IsVisible = false;
            child.Title = Label(edit ? "Edit" : "Add");
        }
        child._managerId = id;
        _sessions.Add(id, child);
        if (draft is not null) child.FillDraft(draft);
        if (entry is not null)
        {
            child.SelectDevice(entry);
            if (!edit) child.Title = entry.Name + " — RelaxDesk";
            child.Opened += (_, _) =>
            {
                if (!edit && _library.HasPassword(entry))
                    child._connect.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                else if (!edit) child._password.Focus();
            };
        }
        child.Closed += (_, _) =>
        {
            _sessions.Remove(child._managerId);
            if (IsVisible && !_managerClosing) RefreshDevices();
        };
        if (child._editing)
        {
            if (Screens.ScreenFromWindow(this) is { } screen)
            {
                var size = EditorClientSize(screen.WorkingArea.Size, screen.Scaling);
                child.Width = size.Width;
                child.Height = size.Height;
            }
            child.ShowInTaskbar = false;
            child.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _ = child.ShowDialog(this);
        }
        else child.Show();
    }

    // WPF sizes the outer window to 624 × 680 DIP. Avalonia sizes the client area.
    private static Size EditorClientSize(PixelSize workArea, double scaling) =>
        new(Math.Clamp(Math.Floor(workArea.Width / scaling) - 16, 490, 608),
            Math.Clamp(Math.Floor(workArea.Height / scaling) - 39, 390, 641));

    private void DetachEditorForSession()
    {
        if (!_editing || _managerOwner is null || Owner != _managerOwner) return;
        // Keep the validated draft and credential state on the same window.
        Hide();
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Show();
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
