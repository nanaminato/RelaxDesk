using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Dictionary<(Uri, Guid), (ViewerAccessState State, DateTimeOffset At)> _confirmedAccess = [];

    private async Task ManageRelayServers(Window owner)
    {
        var close = new Button { Content = Strings.Get("Common.Close"), IsCancel = true, MinWidth = 90,
            MinHeight = 32, HorizontalContentAlignment = HorizontalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 24, 6, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        var list = new ScrollViewer();
        var window = new Window
        {
            Icon = Icon, Title = Strings.Get("Directory.ServerManagerTitle"), Width = 544, CanResize = false,
            CanMinimize = false, CanMaximize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            MaxHeight = (owner.Screens.ScreenFromWindow(owner)?.WorkingArea.Height ?? 800) / owner.RenderScaling * .95 - 32,
            SizeToContent = SizeToContent.Height, RequestedThemeVariant = owner.RequestedThemeVariant,
            Background = Brush.Parse(_palette.Background), Foreground = Brush.Parse(_palette.Text),
            Content = new Border { Background = Brush.Parse(_palette.Background), Padding = new(20),
                Child = new DockPanel { Children = { close, list } } }
        };
        void Refresh()
        {
            try { list.Content = DirectoryRows(Refresh, window); }
            catch (Exception error) when (CredentialError(error)) { list.Content = new TextBlock { Text = Label("StorageError") }; }
        }
        Refresh();
        close.Click += (_, _) => window.Close();
        await window.ShowDialog(owner);
    }

    private readonly Dictionary<(Uri, Guid), ViewerAccessState?> _observedAccess = [];

    private StackPanel DirectoryRows(Action refresh, Window? owner = null)
    {
        owner ??= this;
        var rows = new StackPanel { Spacing = 6 };
        rows.Children.Add(new TextBlock { Text = Strings.Get("Directory.SavedServers"), FontWeight = FontWeight.SemiBold });
        var servers = _library.Directories();
        if (servers.Length == 0)
            rows.Children.Add(new TextBlock { Text = Strings.Get("Directory.NoServers"), TextWrapping = TextWrapping.Wrap });
        foreach (var server in servers)
        {
            bool named = !string.IsNullOrWhiteSpace(server.DisplayName);
            var labels = new StackPanel { Spacing = 2 };
            labels.Children.Add(new TextBlock { Text = named ? server.DisplayName : server.Origin.AbsoluteUri,
                FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (named) labels.Children.Add(new TextBlock { Text = server.Origin.AbsoluteUri, FontSize = 12, Foreground = Brush.Parse(_palette.Secondary), TextWrapping = TextWrapping.Wrap });
            string access = !_observedAccess.TryGetValue((server.Origin, server.ServerId), out var state)
                ? "AccessUnchecked" : "Access" + (state?.ToString() ?? "Unknown");
            labels.Children.Add(new TextBlock { Text = Strings.Get("Directory." + access), FontSize = 12,
                Foreground = Brush.Parse(_palette.Secondary) });
            var arrow = Glyph("\uE76C", 11);
            arrow.Foreground = Brush.Parse(_palette.Secondary);
            DockPanel.SetDock(arrow, Dock.Right);
            var row = new Button { Content = new DockPanel { Children = { arrow, labels } }, Padding = new(12, 9),
                Background = Brush.Parse(_palette.Button), BorderBrush = Brush.Parse(_palette.Border),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            row.Click += async (_, _) => { await OpenDirectories(false, server, owner); if (owner.IsVisible) refresh(); };
            rows.Children.Add(row);
        }
        var add = new Button { Content = Strings.Get("Directory.AddServer"), MinWidth = 90, MinHeight = 32,
            Margin = new(0, 2, 0, 0), Padding = new(10, 4), Background = Brush.Parse(_palette.Accent),
            HorizontalContentAlignment = HorizontalAlignment.Center };
        RelayEditor.ApplyAccent(add, _palette);
        add.Classes.Add("accent");
        add.Click += async (_, _) => { await OpenDirectories(false, owner: owner); if (owner.IsVisible) refresh(); };
        rows.Children.Add(add);
        return rows;
    }

    private async Task<DeviceRelayTarget?> OpenDirectories(bool lookup, DeviceDirectorySettings? server = null, Window? owner = null)
    {
        try
        {
            var dialog = new RelayEditor(_library, lookup, lookup ? _draftRelay : null,
                (title, body, accept, parent, ct) => ConfirmDialog.ForRelay(title, body, accept, _palette).ShowAsync(parent, ct))
            {
                Icon = Icon, RequestedThemeVariant = RequestedThemeVariant,
                Confirmed = _confirmedAccess, ManageServers = ManageRelayServers,
                AccessObserved = (item, state) => _observedAccess[(item.Origin, item.ServerId)] = state
            };
            if (!lookup) dialog.Manage(server);
            var selected = await dialog.ShowDialog<DeviceRelayTarget?>(owner ?? this);
            if (_managerPage.HasValue && IsVisible) RefreshDevices();
            return selected;
        }
        catch (Exception error) when (CredentialError(error) || error is NotSupportedException)
        {
            _status.Text = Label("StorageError");
            return null;
        }
    }
}
