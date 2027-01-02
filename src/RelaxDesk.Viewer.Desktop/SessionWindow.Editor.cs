using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static void StyleEditorScroll(ScrollViewer scroll)
    {
        // Only the outer form. Multiline addresses and combo popups keep their own scrollbars.
        Selector Bar(Selector? x) => x.OfType<ScrollViewer>().Class("editorForm").Template()
            .OfType<ScrollBar>().Name("PART_VerticalScrollBar");
        scroll.Classes.Add("editorForm");
        foreach (string name in new[] { "PART_LineUpButton", "PART_LineDownButton" })
            scroll.Styles.Add(new Style(x => Bar(x).Template().OfType<RepeatButton>().Name(name))
            {
                Setters = { new Setter(IsVisibleProperty, false) }
            });
        scroll.Styles.Add(new Style(x => Bar(x).Template().OfType<Avalonia.Controls.Shapes.Rectangle>().Name("TrackRect"))
        {
            Setters = { new Setter(OpacityProperty, 0d) }
        });
        scroll.Styles.Add(new Style(x => Bar(x).Template().OfType<Thumb>().Template().OfType<Border>())
        {
            Setters = { new Setter(MarginProperty, new Thickness(2)), new Setter(Border.CornerRadiusProperty, new CornerRadius(3)) }
        });
    }

    private bool _editing;
    private bool _pendingReset;
    private readonly TextBlock _pendingHint = new()
    {
        Text = Strings.Get("Desktop.PendingHint"), TextWrapping = TextWrapping.Wrap, IsVisible = false, FontSize = 12.5
    };

    private void UpdatePendingHint() => _pendingHint.IsVisible = _savePassword.IsChecked == true &&
        (_selectedLogin?.VerifiedHostFingerprint is null || _pendingReset);

    private readonly Button _resetPin = new() { Content = Strings.Get("Viewer.ResetPin"), IsEnabled = false };
    private readonly TabControl _editorTabs = new();
    private readonly TextBlock _editorTitle = new() { Text = "RelaxDesk", FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _editorSubtitle = new() { Text = Strings.Get("Viewer.WindowTitle"), FontSize = 11.5,
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _editorOptions = new() { Spacing = 16 };
    private readonly Button _save = new() { Content = Label("Save"), IsVisible = false };
    private readonly TextBox _computerName = new() { MaxLength = 96 };
    private readonly TextBox _additional = new() { AcceptsReturn = true, MinLines = 2, MaxLines = 4, LineHeight = 20, Padding = new(8, 5), BorderThickness = new(1), MaxHeight = 4 * 20 + 12, MaxLength = DirectEndpointList.MaximumTextLength };
    private readonly TextBox _required = new() { MaxLength = 264 };
    private readonly ComboBox _family = new()
    {
        ItemsSource = Enum.GetNames<AddressFamilyPreference>().Select(Label).ToArray(), SelectedIndex = 0
    };
    private readonly ComboBox _path = new()
    {
        ItemsSource = new[] { Strings.Get("Common.Automatic"), Label("DirectOnly"), Label("RelayOnly"), Label("SpecifiedDirect") }
            .Select(text => new ComboBoxItem { Content = text }).ToArray(),
        SelectedIndex = 0
    };

    private readonly List<DeviceRelayTarget> _aliases = [];
    private readonly StackPanel _aliasPanel = new() { IsVisible = false, Spacing = 8 };
    private readonly ListBox _aliasList = new() { MaxHeight = 104 };
    private readonly Button _addAlias = new() { Content = Label("AddDirectoryAlias") };
    private readonly Button _removeAlias = new() { Content = Label("RemoveDirectoryAlias") };

    private Task<DeviceRelayTarget?> ChooseRelay() => OpenDirectories(true);

    private readonly Dictionary<(Uri, Guid), ViewerAccessState?> _observedAccess = [];

    private StackPanel DirectoryRows(Action refresh)
    {
        var rows = new StackPanel { Spacing = 10 };
        rows.Children.Add(new TextBlock { Text = Strings.Get("Directory.SavedServers"), FontWeight = FontWeight.Bold });
        var servers = _library.Directories();
        if (servers.Length == 0)
            rows.Children.Add(new TextBlock { Text = Strings.Get("Directory.NoServers"), TextWrapping = TextWrapping.Wrap });
        foreach (var server in servers)
        {
            bool named = !string.IsNullOrWhiteSpace(server.DisplayName);
            var labels = new StackPanel { Spacing = 2 };
            labels.Children.Add(new TextBlock { Text = named ? server.DisplayName : server.Origin.AbsoluteUri,
                FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
            if (named) labels.Children.Add(new TextBlock { Text = server.Origin.AbsoluteUri, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            string access = !_observedAccess.TryGetValue((server.Origin, server.ServerId), out var state)
                ? "AccessUnchecked" : "Access" + (state?.ToString() ?? "Unknown");
            labels.Children.Add(new TextBlock { Text = Strings.Get("Directory." + access), FontSize = 12,
                Foreground = Brush.Parse(_palette.Secondary) });
            var arrow = Glyph("\uE76C", 12);
            DockPanel.SetDock(arrow, Dock.Right);
            var row = new Button { Content = new DockPanel { Children = { arrow, labels } }, Padding = new(12, 10),
                Background = Brush.Parse(_palette.Button), BorderBrush = Brush.Parse(_palette.Border),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            row.Click += async (_, _) => { await OpenDirectories(false, server); if (IsVisible) refresh(); };
            rows.Children.Add(row);
        }
        var add = new Button { Content = Strings.Get("Directory.AddServer") };
        add.Classes.Add("accent");
        add.Click += async (_, _) => { await OpenDirectories(false); if (IsVisible) refresh(); };
        rows.Children.Add(add);
        return rows;
    }

    private async Task<DeviceRelayTarget?> OpenDirectories(bool lookup, DeviceDirectorySettings? server = null)
    {
        try
        {
            var dialog = new RelayEditor(_library, lookup, _draftRelay,
                (title, body, accept, owner, ct) => Prompt(title, body, null, ct, accept, owner))
            {
                Icon = Icon, RequestedThemeVariant = RequestedThemeVariant,
                AccessObserved = (item, state) => _observedAccess[(item.Origin, item.ServerId)] = state
            };
            if (!lookup) dialog.Manage(server);
            var selected = await dialog.ShowDialog<DeviceRelayTarget?>(this);
            if (_managerPage.HasValue && IsVisible) RefreshDevices();
            return selected;
        }
        catch (Exception error) when (CredentialError(error) || error is NotSupportedException)
        {
            _status.Text = Label("StorageError");
            return null;
        }
    }

    private void ConfigureAliases()
    {
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _addAlias, _removeAlias } };
        DockPanel.SetDock(actions, Dock.Right);
        _aliasPanel.Children.Add(new Border { Height = 1, Background = Brush.Parse(_palette.Border) });
        _aliasPanel.Children.Add(new DockPanel { Children =
        {
            actions, new TextBlock { Text = Label("DirectoryAliases"), FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }
        } });
        _aliasPanel.Children.Add(_aliasList);
        _aliasList.SelectionChanged += (_, _) => _removeAlias.IsEnabled = _aliasList.SelectedIndex >= 0;
        _removeAlias.Click += (_, _) =>
        {
            if (_aliasList.SelectedIndex < 0) return;
            _aliases.RemoveAt(_aliasList.SelectedIndex);
            RefreshAliases();
        };
        _addAlias.Click += async (_, _) =>
        {
            if (_selectedLogin?.VerifiedHostFingerprint is not { } pin || await ChooseRelay() is not { } alias) return;
            if (!alias.MatchesFingerprint(pin)) { _status.Text = Label("DirectoryAliasMismatch"); return; }
            bool Same(DeviceRelayTarget target) => target.DeviceId == alias.DeviceId &&
                target.Directory.Origin == alias.Directory.Origin && target.Directory.ServerId == alias.Directory.ServerId;
            if (_draftRelay is not null && Same(_draftRelay) || _aliases.Any(Same) || _aliases.Count >= 15) return;
            _aliases.Add(alias);
            RefreshAliases();
        };
    }

    private void RefreshAliases()
    {
        _aliasList.ItemsSource = _aliases.Select(alias =>
            new TextBlock
            {
                Text = $"{alias.DeviceId} · {alias.Directory.Origin.AbsoluteUri}{Environment.NewLine}{alias.Directory.ServerId:D}",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18
            }).ToArray();
        _aliasList.IsVisible = _aliases.Count != 0;
        _removeAlias.IsVisible = _aliasList.IsVisible;
        _addAlias.IsEnabled = _aliases.Count < 15;
        _removeAlias.IsEnabled = false;
    }

    private DeviceRelayTarget? _draftRelay;
    private readonly TextBlock _relayName = new() { FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _relaySummary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19 };
    private readonly Border _relayCard = new() { Padding = new(12, 10), CornerRadius = new(6), BorderThickness = new(1) };
    private readonly Button _clearRelay = new() { Content = Strings.Get("Directory.ClearRelay") };
    private readonly Expander _routes = new() { Header = Strings.Get("Directory.AdvancedRoutes"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Expander _credentials = new() { Header = Label("Credentials"), HorizontalAlignment = HorizontalAlignment.Stretch };

    private readonly TextBlock _recentDirect = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private void ShowRecentDirect(SavedComputer? entry, Func<Guid, string, ConnectionEndpoint?> lookup)
    {
        var endpoint = entry?.VerifiedHostFingerprint is { } pin ? lookup(entry.Id, pin) : null;
        _recentDirect.Text = endpoint is null ? null : Strings.Format("Devices.RecentDirectAddress", endpoint.ToString());
        _recentDirect.IsVisible = endpoint is not null;
    }

    private void SetRelay(DeviceRelayTarget? target)
    {
        _draftRelay = target;
        if (_path.Items[(int)ConnectionPathPreference.RelayOnly] is ComboBoxItem relayOnly)
            relayOnly.IsEnabled = target is not null;
        _clearRelay.IsVisible = _relayCard.IsVisible = target is not null;
        if (target is null) return;
        _relayName.Text = target.Directory.DisplayName?.Trim();
        _relayName.IsVisible = !string.IsNullOrEmpty(_relayName.Text);
        _relaySummary.Text = Strings.Format("Directory.RouteSummary", target.DeviceId,
            target.Directory.Origin.AbsoluteUri, target.Directory.ServerId.ToString("D"));
    }

    private void EndpointChanged()
    {
        _password.Text = "";
        if (!_pendingReset) return;
        _pendingReset = false;
        ShowRecentDirect(_selectedLogin, Core.Transport.ApprovedDirectPathCache.Desktop.Find);
        UpdatePendingHint();
        _resetPin.IsEnabled = _selectedLogin?.VerifiedHostFingerprint is not null;
        _status.Text = "";
    }

    private void ApplyRelaySelection(DeviceRelayTarget target)
    {
        if (target != _draftRelay) EndpointChanged();
        SetRelay(target);
        if (string.IsNullOrWhiteSpace(_computerName.Text)) _computerName.Text = target.DeviceId;
    }

    private Control BuildEditor(Grid address)
    {
        _resetPin.Click += async (_, _) =>
        {
            if (_selectedLogin is not { } selected || !await Prompt(Strings.Get("Ui.ViewerWindow.Text378"),
                selected.Address + Environment.NewLine + Strings.Get("Ui.ViewerWindow.Text376"), null, CancellationToken.None,
                Strings.Get("Ui.ViewerWindow.Text378"))) return;
            _pendingReset = true;
            ShowRecentDirect(null, Core.Transport.ApprovedDirectPathCache.Desktop.Find);
            UpdatePendingHint();
            _resetPin.IsEnabled = false;
            _password.Text = "";
            _password.PlaceholderText = Strings.Get("Desktop.Password");
            _status.Text = Label("PendingTrustReset");
        };
        address.Children.Add(Field(_host, Strings.Get("Directory.DirectRouteTitle")));
        var port = Field(_port, Strings.Get("Common.Port"));
        Grid.SetColumn(port, 2);
        address.Children.Add(port);
        _host.PlaceholderText = Label("HostAddress");
        _user.MaxLength = PasswordVerifier.MaximumUserNameLength;
        _password.MaxLength = PasswordVerifier.MaximumPasswordLength;
        _user.PlaceholderText = null;
        _password.PlaceholderText = null;
        static string Plain(string text) => text.Replace("_", "");
        var password = Field(_password, Plain(Strings.Get("Viewer.Password")));
        Grid.SetColumn(password, 2);
        var credentials = new Grid { ColumnDefinitions = new("*,12,*"), Children =
            { Field(_user, Plain(Strings.Get("Viewer.UserName"))), password } };
        var required = Field(_required, Label("RequiredEndpoint"));
        required.IsVisible = false;
        var help = new TextBlock { Text = Label("AddressHelp"), FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
        _path.SelectionChanged += (_, _) =>
        {
            required.IsVisible = _path.SelectedIndex == (int)ConnectionPathPreference.SpecifiedDirect;
            if (required.IsVisible) _routes.IsExpanded = true;
            _family.IsEnabled = _path.SelectedIndex != (int)ConnectionPathPreference.RelayOnly;
            help.Text = Label(_family.IsEnabled ? "AddressHelp" : "AddressRelay");
        };
        static TabItem Tab(string title, params Control[] fields)
        {
            bool connection = title == Label("ConnectionTab");
            var form = new StackPanel { Spacing = connection ? 0 : 12, Margin = new(4, 8, 4, connection ? 4 : 12) };

            foreach (var field in fields) form.Children.Add(field);
            return new TabItem { Header = new TextBlock { Text = title, FontSize = 13 }, Padding = new(17, 3, 13, 9), Content = form };
        }
        var choose = new Button { Content = Strings.Get("Directory.ViewerEntry") };
        choose.Click += async (_, _) =>
        {
            if (await ChooseRelay() is not { } target) return;
            ApplyRelaySelection(target);
        };
        _clearRelay.Click += (_, _) =>
        {
            EndpointChanged();
            SetRelay(null);
            if (_path.SelectedIndex == (int)ConnectionPathPreference.RelayOnly) _path.SelectedIndex = 0;
            _host.Focus();
        };
        var buttons = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Children = { choose, _clearRelay } };
        DockPanel.SetDock(buttons, Dock.Right);
        var relayHeader = new DockPanel { Children = { buttons, new TextBlock { Text = Strings.Get("Directory.RelayDevice"), TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold } } };
        _relayCard.Background = Brush.Parse(_palette.Button);
        _relayCard.BorderBrush = Brush.Parse(_palette.Border);
        _relayCard.Child = new StackPanel { Spacing = 3, Children = { _relayName, _relaySummary } };
        _recentDirect.Foreground = _relaySummary.Foreground = help.Foreground = Brush.Parse(_palette.Secondary);
        SetRelay(null);
        ScrollViewer.SetVerticalScrollBarVisibility(_additional, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        _routes.Background = _credentials.Background = Brushes.Transparent;
        _routes.BorderThickness = _credentials.BorderThickness = new(0);
        _routes.Padding = _credentials.Padding = new(0, 6, 0, 4);
        _credentials.Margin = new(0, 8, 0, 0);
        _routes.Content = new StackPanel { Spacing = 10, Children = { Field(_additional, Label("AdditionalAddresses")), _recentDirect, required, _aliasPanel } };
        _savePassword.Content = new TextBlock { Text = Plain(Strings.Get("Viewer.RememberCredentials")), TextWrapping = TextWrapping.Wrap };
        _savePassword.IsCheckedChanged += (_, _) => UpdatePendingHint();
        _credentials.Content = new StackPanel { Spacing = 8, Children = { credentials, _remember, _savePassword, _pendingHint } };
        _credentials.IsExpanded = true;
        var family = Field(_family, Label("AddressPreference"));
        Grid.SetColumn(family, 2);
        var preferences = new Grid { ColumnDefinitions = new("*,12,*"), Children =
            { Field(_path, Label("PathPreference")), family } };
        var relay = new StackPanel { Spacing = 6, Children =
        {
            relayHeader, _relayCard,
            new TextBlock { Text = Strings.Get("Directory.DualRouteHint"), TextWrapping = TextWrapping.Wrap,
                FontSize = 12, LineHeight = 18, Foreground = Brush.Parse(_palette.Secondary) }
        } };
        var routing = new StackPanel { Spacing = 6, Children = { preferences, help } };
        foreach (var field in new Control[] { Field(_computerName, Label("Name")), address, routing,
            new Border { Height = 1, Background = Brush.Parse(_palette.Border) }, relay })
            _editorOptions.Children.Add(field);
        ConfigureAliases();
        _editorTabs.Items.Add(Tab(Label("ConnectionTab"), _editorOptions, _credentials, _routes));
        _editorTabs.Items.Add(Tab(Strings.Get("Viewer.TabDisplay"), DisplayOptions()));
        _editorTabs.Items.Add(Tab(Strings.Get("Viewer.TabAdvanced"), AdvancedOptions()));
        var card = new Border { MaxWidth = 760, CornerRadius = new(8), BorderThickness = new(1), Margin = new(20, 14, 20, 14),
            Padding = new(4), Background = Brush.Parse(_palette.Surface), BorderBrush = Brush.Parse(_palette.Border), Child = _editorTabs };
        var scroll = new ScrollViewer { Content = card, AllowAutoHide = true };
        scroll.Resources["ScrollBarSize"] = 10d;
        StyleEditorScroll(scroll);
        var header = new Border { Height = 66, Background = Brush.Parse(_palette.Surface),
            BorderBrush = Brush.Parse(_palette.Border), BorderThickness = new(0, 0, 0, 1), Padding = new(24, 0),
            Child = new DockPanel { Children = { _logo, new StackPanel { Margin = new(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, Children = { _editorTitle, _editorSubtitle } } } } };
        DockPanel.SetDock(header, Dock.Top);
        var cancel = new Button { Content = Strings.Get("Common.Cancel"), MinWidth = 82, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close();
        _save.Click += async (_, _) =>
        {
            if (!await SaveEditor()) return;
            FinishSave();
        };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 4,
            Children = { cancel, _save, _connect } };
        var footerBar = new Border { Padding = new(24, 14), BorderThickness = new(0, 1, 0, 0),
            BorderBrush = Brush.Parse(_palette.Border), Background = Brush.Parse(_palette.Layer), Child = footer };
        foreach (var button in new[] { cancel, _save, _resetPin, choose, _clearRelay })
        {
            button.Padding = new(13, 5);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
        }
        _connect.Padding = new(15, 5);
        _save.MinWidth = cancel.MinWidth = 82;
        _editorTabs.FontSize = 13;
        void UpdateTabLayout()
        {
            scroll.ScrollToHome();
            for (int index = 0; index < _editorTabs.Items.Count; index++)
            {
                if (_editorTabs.Items[index] is not TabItem { Header: TextBlock label }) continue;
                bool selected = index == _editorTabs.SelectedIndex;
                label.FontWeight = selected ? FontWeight.Bold : FontWeight.Normal;
                label.Foreground = Brush.Parse(selected ? _palette.Text : _palette.Secondary);
            }
        }
        _editorTabs.SelectedIndex = 0;
        _editorTabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != _editorTabs) return;
            UpdateTabLayout();
            int index = _editorTabs.SelectedIndex;
            if (index < 0) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsActive || _editorTabs.SelectedIndex != index ||
                    _editorTabs.SelectedItem is TabItem { IsFocused: true }) return;
                Control first = index switch { 1 => _preset, 2 => _rate, _ => _computerName };
                first.Focus();
            });
        };
        UpdateTabLayout();
        _logo.Width = _logo.Height = 34;
        var inputBorder = new SolidColorBrush(Color.Parse(_palette.Surface == "#FFFFFF" ? "#D6D6D6" : _palette.Border));
        var accent = Color.Parse(_palette.Accent);
        var focus = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft, EndPoint = new(0, 1, RelativeUnit.Relative),
            GradientStops = { new(inputBorder.Color, 0.9375), new(accent, 0.9375) }
        };
        card.Styles.Add(new Style(x => x.OfType<TextBox>().Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters = { new Setter(Border.BorderThicknessProperty, new Thickness(1, 1, 1, 2)),
                new Setter(Border.BorderBrushProperty, focus) }
        });
        // Constrain the Fluent glyph grid only. The caption can still wrap at narrow widths.
        card.Styles.Add(new Style(x => x.OfType<CheckBox>().Template().OfType<Grid>().Name("RootGrid").Child().OfType<Grid>())
        {
            Setters = { new Setter(MaxHeightProperty, 20d), new Setter(MaxWidthProperty, 18d),
                new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Left) }
        });
        card.Styles.Add(new Style(x => x.OfType<CheckBox>().Template().OfType<Border>().Name("NormalRectangle"))
        {
            Setters = { new Setter(MaxWidthProperty, 18d), new Setter(MaxHeightProperty, 18d),
                new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Left) }
        });
        card.Styles.Add(new Style(x => x.OfType<CheckBox>().Template().OfType<Viewbox>())
        {
            Setters = { new Setter(MaxWidthProperty, 18d), new Setter(MaxHeightProperty, 18d),
                new Setter(HorizontalAlignmentProperty, HorizontalAlignment.Left) }
        });
        card.Resources["ComboBoxBackgroundDisabled"] = Brush.Parse(_palette.Surface);
        card.Resources["ComboBoxBorderBrushDisabled"] = inputBorder;
        card.Resources["ButtonBorderBrushDisabled"] = inputBorder;
        card.Resources["ButtonBackgroundDisabled"] = Brush.Parse(_palette.Surface);
        _path.BorderBrush = _family.BorderBrush = inputBorder;
        _path.FontWeight = _family.FontWeight = FontWeight.Normal;
        _relaySummary.FontWeight = FontWeight.Normal;
        _computerName.FontWeight = _port.FontWeight = FontWeight.Normal;
        _computerName.Padding = _port.Padding = _host.Padding = new(12, 6, 8, 5);
        _connect.FontWeight = FontWeight.Bold;
        _connect.MinHeight = cancel.MinHeight = _save.MinHeight = choose.MinHeight = _clearRelay.MinHeight = _resetPin.MinHeight = 32;
        _connect.MinWidth = 99;
        _relayName.FontSize = 13;
        _host.BorderBrush = _port.BorderBrush = _computerName.BorderBrush = inputBorder;
        _resetPin.Margin = new(0, 12, 0, 0);
        _host.TextChanging += (_, _) => EndpointChanged();
        _port.TextChanging += (_, _) => EndpointChanged();
        _user.TextChanging += (_, _) =>
        {
            _password.Text = "";
            if (!_editing || _selectedLogin is null || !_library.HasPassword(_selectedLogin)) return;
            bool same = _selectedLogin.UserName == _user.Text?.Trim() && !_pendingReset;
            _password.PlaceholderText = Strings.Get(same ? "Desktop.SavedHint" : "Desktop.Password");
        };
        _editorSubtitle.Foreground = Brush.Parse(_palette.Secondary);
        DockPanel.SetDock(footerBar, Dock.Bottom);
        var editor = new DockPanel { Background = Brush.Parse(_palette.Background), Children = { header, footerBar, scroll } };
        TextOptions.SetTextRenderingMode(editor, TextRenderingMode.Antialias);
        return editor;
    }

    private bool FinishSave()
    {
        if (_selectedLogin is { VerifiedHostFingerprint: not null } selected &&
            _savePassword.IsChecked == true && !string.IsNullOrEmpty(_password.Text))
        {
            try { _library.SetPassword(selected, _password.Text); }
            catch (Exception error) when (CredentialError(error)) { _status.Text = Strings.Get("Desktop.SaveUnconfirmed"); return false; }
        }
        _password.Text = "";
        Close();
        return true;
    }

    private void FillDraft(SavedComputer draft)
    {
        SelectDevice(draft);
        _selectedLogin = null;
        _editorTitle.Text = Label("Edit");
        _editorSubtitle.Text = draft.Name;
        _editorSubtitle.IsVisible = true;
        Title = Label("Edit");
    }

    private async Task<bool> SaveEditor()
    {
        bool Reject(string message, Control field, Expander? section = null)
        {
            _status.Text = message;
            _editorTabs.SelectedIndex = 0;
            if (section is not null) section.IsExpanded = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible) return;
                field.Focus();
                field.BringIntoView();
            });
            return false;
        }

        _save.IsEnabled = _connect.IsEnabled = _routes.IsEnabled = _editorOptions.IsEnabled = false;
        try
        {
            string name = _computerName.Text?.Trim() ?? "";
            if (name.Length == 0) return Reject(Label("NameRequired"), _computerName);
            ConnectionEndpoint? endpoint = null;
            if ((!string.IsNullOrWhiteSpace(_host.Text) || _draftRelay is null) && (!int.TryParse(_port.Text, out int port) ||
                !ConnectionHistory.TryEndpoint(_host.Text?.Trim(), port, out endpoint)))
            {
                bool missing = string.IsNullOrWhiteSpace(_host.Text);
                return Reject(Strings.Get(missing ? "Directory.ChooseConnectionMethod" : "Ui.ConnectionLifecycle.Text461"),
                    !missing && (!int.TryParse(_port.Text, out int value) || value is < 1 or > 65535) ? _port : _host);
            }
            string user = _user.Text?.Trim() ?? "";
            bool invalidUser = !PasswordVerifier.ValidUserName(user);
            int length = _password.Text?.Length ?? 0;
            if (user.Length > 0 && invalidUser || length > 0 && (invalidUser || !PasswordVerifier.ValidPasswordLength(length)))
                return Reject(Strings.Format("Ui.ConnectionLifecycle.Text462", PasswordVerifier.MinimumPasswordLength,
                    PasswordVerifier.MaximumPasswordLength), invalidUser ? _user : _password, _credentials);
            if (!DirectEndpointList.TryParse(_additional.Text ?? "", endpoint, out var additional))
                return Reject(Label("AdditionalAddressesInvalid"), _additional, _routes);
            var family = (AddressFamilyPreference)_family.SelectedIndex;
            var path = (ConnectionPathPreference)_path.SelectedIndex;
            ConnectionEndpoint? required = null;
            if (path == ConnectionPathPreference.SpecifiedDirect)
            {
                if (!DirectEndpointList.TryParseSingle(_required.Text ?? "", out required))
                    return Reject(Label("RequiredEndpointInvalid"), _required, _routes);
                if (System.Net.IPAddress.TryParse(required?.Address, out var ip) && !family.Allows(ip))
                    return Reject(Label("FamilyInvalid"), _required, _routes);
            }
            if (path == ConnectionPathPreference.DirectOnly && endpoint is null && additional.Length == 0 ||
                path == ConnectionPathPreference.RelayOnly && _draftRelay is null)
            {
                return Reject(Label("RequiredPathUnavailable"), _path);
            }
            var previous = _selectedLogin;
            var route = _draftRelay;
            if (!IsVisible) return false;
            var edited = new SavedComputer(previous?.Id ?? Guid.NewGuid(), name, endpoint, route,
                user, ReadDraft(), null, false, DateTimeOffset.UtcNow)
            {
                AdditionalDirectoryAliases = _aliases.Count == 0 ? null : _aliases.ToArray(),
                PathPreference = path, AddressPreference = family,
                RequiredDirectEndpoint = required, AdditionalEndpoints = additional.Length == 0 ? null : additional
            };
            if (previous is not null && !_pendingReset && (previous.TrustKey != edited.TrustKey ||
                previous.Relay?.HostFingerprint != edited.Relay?.HostFingerprint))
            {
                if (!await Prompt(Strings.Get("Ui.ViewerWindow.Text378"),
                    previous.Address + " → " + edited.Address + Environment.NewLine + Strings.Get("Ui.ViewerWindow.Text376"),
                    null, CancellationToken.None, Strings.Get("Ui.ViewerWindow.Text378"))) return false;
                _pendingReset = true;
                ShowRecentDirect(null, Core.Transport.ApprovedDirectPathCache.Desktop.Find);
                _password.Text = "";
            }
            bool forgetPassword = previous is not null && _library.HasPassword(previous) &&
                (_savePassword.IsChecked != true || previous.UserName != user);
            _selectedLogin = _library.SaveProfile(previous, edited, _pendingReset, forgetPassword);
            if (!_pendingReset && _selectedLogin.VerifiedHostFingerprint is null &&
                _savePassword.IsChecked == true && !string.IsNullOrEmpty(_password.Text))
            {
                _library.StagePassword(_selectedLogin, _password.Text);
                _password.Text = "";
            }
            _password.PlaceholderText = Strings.Get(_library.HasPassword(_selectedLogin) ? "Desktop.SavedHint" : "Desktop.Password");
            if (_pendingReset)
            {
                _aliases.Clear();
                RefreshAliases();
                _aliasPanel.IsVisible = false;
            }
            _pendingReset = false;
            ShowRecentDirect(_selectedLogin, Core.Transport.ApprovedDirectPathCache.Desktop.Find);
            UpdatePendingHint();
            // Directory settings may have changed while the editor was open.
            SetRelay(_selectedLogin.Relay);
            _draft = _selectedLogin.Preferences;
            _editorTitle.Text = Title = Label("Edit");
            _editorSubtitle.Text = _selectedLogin.Name;
            _editorSubtitle.IsVisible = true;
            _status.Text = Label("Saved");
            if (_managerOwner is { } owner)
            {
                if (_managerId != _selectedLogin.Id && !owner._sessions.ContainsKey(_selectedLogin.Id))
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
        finally { _save.IsEnabled = _connect.IsEnabled = _routes.IsEnabled = _editorOptions.IsEnabled = true; }
    }
}
