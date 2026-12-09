using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.SharedUI;

internal sealed partial class DeviceDirectoryWindow : Window
{
    readonly CheckBox enabled = new();
    readonly CheckBox useSystemProxy = new() { Margin = new(0, 8, 0, 0), IsChecked = true };
    readonly TextBox origin = new() { MaxLength = 256 };
    readonly TextBox namespaceId = new() { MaxLength = 40 };
    readonly TextBox deviceId = new() { MaxLength = 9 };
    readonly TextBox fingerprint = new() { IsReadOnly = true, Visibility = Visibility.Collapsed };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    readonly Button lookup, save, connect;
    readonly ComboBox? serverPicker;
    readonly IReadOnlyList<DeviceDirectorySettings>? knownServers;
    readonly Func<DeviceDirectorySettings, Task>? rememberServer;
    readonly Action<DeviceDirectorySettings?> writeSettings;
    readonly Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>> lookupDevice;
    readonly Action<DeviceDirectorySettings?>? saved;
    readonly Action<DeviceRelayTarget>? selected;
    readonly Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>> verifyEndpoint;
    readonly Func<DeviceDirectorySettings, DirectoryCertificate, bool> confirmCertificate;
    DeviceDirectorySettings? remembered;
    DeviceRelayTarget? relayTarget;
    CancellationTokenSource? query;

    internal DeviceDirectoryWindow(Window owner, Action<DeviceDirectorySettings?> writeSettings, DeviceDirectorySettings? current,
        bool viewer, Action<DeviceDirectorySettings?>? saved = null,
        Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>>? lookupDevice = null,
        Action<DeviceRelayTarget>? selected = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>>? verifyEndpoint = null,
        Func<DeviceDirectorySettings, DirectoryCertificate, bool>? confirmCertificate = null,
        IReadOnlyList<DeviceDirectorySettings>? knownServers = null,
        Func<DeviceDirectorySettings, Task>? rememberServer = null, string? currentDeviceId = null)
    {
        Owner = owner;
        if (viewer)
        {
            // The directory uses the shared defaults instead of the Viewer's control overrides.
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/RelaxDesk.Viewer;component/Themes/ModernTheme.xaml", UriKind.Relative)
            });
        }
        UseLayoutRounding = true;
        this.writeSettings = writeSettings;
        this.saved = saved;
        this.selected = selected;
        this.lookupDevice = lookupDevice ?? LookupOnServer;
        this.verifyEndpoint = verifyEndpoint ?? DeviceDirectoryClient.VerifyEndpoint;
        this.confirmCertificate = confirmCertificate ?? ConfirmCertificate;
        this.knownServers = knownServers;
        this.rememberServer = rememberServer;
        remembered = current;
        LocalizedText.Bind(this, nameof(Title), "Directory.Title");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = (System.Windows.Media.Brush)FindResource("AppBackground");
        Foreground = (System.Windows.Media.Brush)FindResource("ControlText");
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        var content = new StackPanel { Margin = new(20) };
        Content = content;
        enabled.IsChecked = current is not null || rememberServer is not null;
        LocalizedText.Bind(enabled, nameof(Content), "Directory.UseServer");
        if (rememberServer is null) content.Children.Add(enabled);
        if (knownServers is { Count: > 0 })
        {
            serverPicker = new ComboBox { MinHeight = 32 };
            var label = LocalizedText.Bind(new Label { Target = serverPicker }, nameof(Content), "Directory.SavedServers");
            content.Children.Add(label);
            content.Children.Add(serverPicker);
            foreach (var server in knownServers)
                serverPicker.Items.Add(new ComboBoxItem
                {
                    Tag = server,
                    Content = new TextBlock { Text = $"{server.Origin.AbsoluteUri}\n{server.ServerId:D}", TextWrapping = TextWrapping.Wrap }
                });
            serverPicker.SelectionChanged += (_, _) =>
            {
                if (serverPicker.SelectedItem is not ComboBoxItem { Tag: DeviceDirectorySettings selectedServer }) return;
                remembered = selectedServer;
                origin.Text = selectedServer.Origin.AbsoluteUri;
                namespaceId.Text = selectedServer.ServerId.ToString("D");
                useSystemProxy.IsChecked = selectedServer.UseSystemProxy;
            };
            serverPicker.SelectedItem = serverPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current));
        }
        origin.Text = current?.Origin.AbsoluteUri ?? "";
        namespaceId.Text = current?.ServerId.ToString("D") ?? "";
        Field(content, origin, "Directory.Origin");
        Field(content, namespaceId, "Directory.ServerId");
        useSystemProxy.IsChecked = current?.UseSystemProxy ?? true;
        LocalizedText.Bind(useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
        content.Children.Add(useSystemProxy);
        lookup = ActionButton("Directory.Lookup");
        if (viewer)
        {
            deviceId.Text = currentDeviceId ?? "";
            Field(content, deviceId, "Directory.DeviceId");
            content.Children.Add(lookup);
            content.Children.Add(fingerprint);
        }
        content.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        save = ActionButton("Directory.Save");
        connect = ActionButton(rememberServer is null ? "Directory.ConnectRelay" : "Directory.UseDevice");
        if (selected is not null) actions.Children.Add(connect);
        var cancel = ActionButton("Common.Cancel");
        cancel.IsCancel = true;
        actions.Children.Add(save);
        actions.Children.Add(cancel);
        content.Children.Add(actions);

        enabled.Checked += (_, _) => UpdateControls();
        enabled.Unchecked += (_, _) => { ResetLookup(); UpdateControls(); };
        origin.TextChanged += (_, _) => ResetLookup();
        namespaceId.TextChanged += (_, _) => ResetLookup();
        deviceId.TextChanged += (_, _) => ResetLookup();
        useSystemProxy.Checked += (_, _) => ResetLookup();
        useSystemProxy.Unchecked += (_, _) => ResetLookup();
        lookup.Click += async (_, _) => await Lookup();
        save.Click += async (_, _) => await Save();
        connect.Click += (_, _) =>
        {
            if (relayTarget is not { } target) return;
            this.selected?.Invoke(target);
            DialogResult = true;
        };
        Closed += (_, _) => query?.Cancel();
        UpdateControls();
    }

    static void Field(Panel panel, TextBox input, string key)
    {
        var label = new Label { Target = input, Margin = new(0, 5, 0, 0) };
        LocalizedText.Bind(label, nameof(Content), key);
        panel.Children.Add(label);
        panel.Children.Add(input);
    }

    static Button ActionButton(string key) => LocalizedText.Bind(
        new Button { MinWidth = 90, Padding = new(10, 4, 10, 4), Margin = new(0, 8, 6, 0) }, nameof(Content), key);

    void UpdateControls()
    {
        bool idle = query is null;
        enabled.IsEnabled = save.IsEnabled = idle;
        if (serverPicker is not null) serverPicker.IsEnabled = idle;
        origin.IsEnabled = namespaceId.IsEnabled = useSystemProxy.IsEnabled = deviceId.IsEnabled = lookup.IsEnabled = idle && enabled.IsChecked == true;
        connect.IsEnabled = idle && relayTarget is not null;
    }

    void SetStatus(string key) => LocalizedText.Bind(status, nameof(TextBlock.Text), key);

    void ResetLookup()
    {
        status.Text = "";
        relayTarget = null;
        fingerprint.Text = "";
        fingerprint.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    DeviceDirectorySettings? ReadSettings()
    {
        var settings = DeviceDirectorySettings.Parse(origin.Text, namespaceId.Text);
        if (settings is null) return null;
        var match = remembered?.Origin == settings.Origin && remembered.ServerId == settings.ServerId
            ? remembered : knownServers?.FirstOrDefault(server => server.Origin == settings.Origin && server.ServerId == settings.ServerId);
        return settings with
        {
            CertificateSha256 = match?.CertificateSha256,
            UseSystemProxy = useSystemProxy.IsChecked == true
        };
    }

    bool ConfirmCertificate(DeviceDirectorySettings settings, DirectoryCertificate certificate) =>
        MessageBox.Show(this, Strings.Format("Directory.CertificatePrompt", settings.Origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;

    async Task<DeviceDirectorySettings?> VerifySettings(DeviceDirectorySettings settings, CancellationToken cancellation)
    {
        var certificate = await verifyEndpoint(settings, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (certificate is null) return settings;
        if (!confirmCertificate(settings, certificate))
        {
            SetStatus(rememberServer is null ? "Directory.CertificateDeclined" : "Directory.CertificateNotTrusted");
            return null;
        }
        cancellation.ThrowIfCancellationRequested();
        var confirmed = settings with { CertificateSha256 = certificate.Sha256 };
        var replacement = await verifyEndpoint(confirmed, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (replacement is null) return confirmed;
        SetStatus("Directory.EndpointFailed");
        return null;
    }

    bool TrySaveSettings(DeviceDirectorySettings? settings)
    {
        try { writeSettings(settings); }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
        {
            SetStatus("Directory.SaveFailed");
            return false;
        }
        remembered = settings;
        return true;
    }

    async Task Save()
    {
        if (query is not null) return;
        var settings = enabled.IsChecked == true ? ReadSettings() : null;
        if (enabled.IsChecked == true && settings is null) { SetStatus("Directory.InvalidSettings"); return; }
        if (settings is not null && rememberServer is not null)
        {
            using var cancellation = new CancellationTokenSource();
            query = cancellation;
            UpdateControls();
            try
            {
                if (await Remember(settings) && !cancellation.IsCancellationRequested)
                {
                    saved?.Invoke(settings);
                    DialogResult = true;
                }
            }
            finally
            {
                query = null;
                if (!cancellation.IsCancellationRequested) UpdateControls();
            }
            return;
        }
        if (settings is not null)
        {
            using var cancellation = new CancellationTokenSource();
            query = cancellation;
            SetStatus("Directory.CheckingEndpoint");
            UpdateControls();
            try
            {
                settings = await VerifySettings(settings, cancellation.Token);
                if (settings is null) return;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                AuthenticationException or CryptographicException or JsonException or OperationCanceledException)
            { SetStatus("Directory.EndpointFailed"); return; }
            finally
            {
                query = null;
                if (!cancellation.IsCancellationRequested) UpdateControls();
            }
        }
        if (!TrySaveSettings(settings)) return;
        saved?.Invoke(settings);
        DialogResult = true;
    }

    async Task Lookup()
    {
        if (query is not null) return;
        var settings = ReadSettings();
        if (settings is null) { SetStatus("Directory.InvalidSettings"); return; }
        string id = deviceId.Text.Trim();
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) { SetStatus("Directory.InvalidId"); return; }
        using var cancellation = new CancellationTokenSource();
        query = cancellation;
        ResetLookup();
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            if (!await Remember(settings)) return;
            cancellation.Token.ThrowIfCancellationRequested();
            var verified = await VerifySettings(settings, cancellation.Token);
            if (verified is null) return;
            if (verified != settings && !(rememberServer is null ? TrySaveSettings(verified) : await Remember(verified))) return;
            cancellation.Token.ThrowIfCancellationRequested();
            SetStatus("Directory.Searching");
            var entry = await lookupDevice(verified, id, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            SetStatus(entry is null ? "Directory.NotOnline" : "Directory.LookupFound");
            if (entry is not null)
            {
                relayTarget = new(verified, entry.DeviceId, entry.HostFingerprint);
                fingerprint.Text = entry.HostFingerprint;
                fingerprint.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AuthenticationException or
            CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            query = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    async Task<bool> Remember(DeviceDirectorySettings settings)
    {
        if (rememberServer is null) return true;
        try
        {
            await rememberServer(settings);
            remembered = settings;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SecurityException or
            UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            SetStatus("Directory.SaveFailed");
            return false;
        }
    }

    static async Task<DeviceDirectoryEntry?> LookupOnServer(DeviceDirectorySettings settings, string id, CancellationToken cancellation)
    {
        using var client = new DeviceDirectoryClient(settings);
        return await client.Lookup(id, cancellation);
    }
}
