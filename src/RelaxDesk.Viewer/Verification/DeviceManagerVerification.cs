using RelaxDesk.Viewer.Connection;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

public sealed partial class ComputerManagerWindow
{
    internal static void Verify(Application app, string hostExecutable, string output)
    {
        string root = Path.Combine(Path.GetFullPath(output), "device-manager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var info = new ProcessStartInfo(Path.GetFullPath(hostExecutable))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        info.ArgumentList.Add("--status-fixture");
        using var host = Process.Start(info) ?? throw new IOException("Host fixture did not start");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var window = new ComputerManagerWindow(root, periodicStatusRefresh: false);
        var fixtureStore = new SavedComputerStore(Path.Combine(root, "devices.json"));
        const string password = "synthetic-contract-password";
        var credentialIds = new List<Guid>();

        void Check(bool result, string stage)
        {
            if (!result) throw new InvalidOperationException("Device manager contract: " + stage);
        }

        async Task Until(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(20, timeout.Token);
        }

        void Snapshot(string name, Window? source = null)
        {
            source ??= window;
            source.UpdateLayout();
            Render(name, (FrameworkElement)source.Content);
        }

        void Render(string name, FrameworkElement content)
        {
            var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(root, name));
            encoder.Save(stream);
        }

        ComputerEdit? Editor(SavedComputer? device, Action<ViewerWindow> interact)
        {
            var editor = new ViewerWindow(null, managed: true);
            editor.Loaded += (_, _) => _ = editor.Dispatcher.BeginInvoke(() => interact(editor), DispatcherPriority.ApplicationIdle);
            return editor.EditComputer(window, device, device is null ? null : window._library.ReadCredential(device), new());
        }

        static IEnumerable<T> Children<T>(DependencyObject source) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
            {
                var child = VisualTreeHelper.GetChild(source, i);
                if (child is T typed) yield return typed;
                foreach (var nested in Children<T>(child)) yield return nested;
            }
        }

        window.Loaded += async (_, _) =>
        {
            try
            {
                await Until(() => window._collection is not null);
                Check(window.devices.Items.Count == 0 && window.empty.IsVisible, "first launch displays the empty device list");
                Snapshot("empty.png");
                double originalWidth = window.Width, originalHeight = window.Height;
                window.settings.IsChecked = true;
                window.Render();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(Math.Abs(window.settingsCard.ActualWidth - 540) < 1,
                    $"wide settings card is capped at 540 DIP (card {window.settingsCard.ActualWidth}, viewport {window.settingsPanel.ViewportWidth})");
                Check(Children<Label>(window.settingsCard).Any(label => label.Target == window.diagnostics &&
                        Equals(label.Content, Strings.Get("Diagnostics.LogLevel"))),
                    "the log level label targets the dropdown");
                Snapshot("settings.png");
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(window.settingsCard.ActualWidth < 540 &&
                    Math.Abs(window.settingsCard.ActualWidth - window.settingsPanel.ViewportWidth) < 1,
                    "compact settings card fills the available width");
                Snapshot("settings-compact.png");
                window.Width = originalWidth;
                window.Height = originalHeight;
                window.all.IsChecked = true;
                window.Render();
                var directory = new DeviceDirectorySettings(new Uri("https://fixture.example/"), Guid.NewGuid(), new string('C', 64));
                var otherDirectory = directory with { ServerId = Guid.NewGuid(), CertificateSha256 = null };
                await window.Write(() => window._library.RememberDirectory(directory));
                await window.Write(() => window._library.RememberDirectory(otherDirectory));
                await window.Write(() => window._library.RememberDirectory(directory with { CertificateSha256 = null }));
                Check(ComputerLibrary.DirectoryChoices(fixtureStore.Load()!).SequenceEqual([directory, otherDirectory]),
                    "saved servers persist with separate UUIDs and keep a confirmed certificate pin");
                string? listening;
                do
                {
                    listening = await host.StandardOutput.ReadLineAsync(timeout.Token) ??
                        throw new IOException("Host fixture closed: " + await host.StandardError.ReadToEndAsync(timeout.Token));
                }
                while (!listening.StartsWith("RD_EVENT ", StringComparison.Ordinal));
                using var payload = JsonDocument.Parse(listening["RD_EVENT ".Length..]);
                int port = payload.RootElement.GetProperty("port").GetInt32();
                string fingerprint = payload.RootElement.GetProperty("serverFingerprint").GetString()!;

                var created = Editor(null, editor =>
                {
                    Snapshot("editor-add.png", editor);
                    double initialWidth = editor.Width;
                    editor.Width += 1100 - ((FrameworkElement)editor.Content).ActualWidth;
                    editor.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Snapshot("editor-wide.png", editor);
                    var card = (Border)editor.FindName("connectionCard");
                    Check(Math.Abs(card.ActualWidth - 760) < 1, "wide editor card is capped at 760 DIP");
                    editor.Width = initialWidth;
                    var hostField = (TextBox)editor.FindName("host");
                    Check(hostField.IsVisible && hostField.Text.Length == 0,
                        "new computer shows optional direct address fields without a mode switch");
                    Check(!Children<Button>(editor).Any(button => button.IsVisible &&
                            Equals(button.Content, Strings.Get("Directory.UseDirect"))),
                        "direct and Relay routes are not exclusive modes");
                    Check(Children<Button>(editor).Any(button => button.IsVisible &&
                            Equals(button.Content, Strings.Get("Directory.ViewerEntry"))),
                        "new computer can look up a Relay device");
                    Children<TextBox>((DependencyObject)editor.FindName("signInForm")).First().Text = "Office PC";
                    ((TextBox)editor.FindName("host")).Text = "127.0.0.1";
                    ((TextBox)editor.FindName("port")).Text = port.ToString();
                    ((TextBox)editor.FindName("loginName")).Text = "fixture-user";
                    ((PasswordBox)editor.FindName("token")).Password = password;
                    ((CheckBox)editor.FindName("rememberCredentials")).IsChecked = true;
                    ((ComboBox)editor.FindName("experiencePreset")).SelectedValue = VideoExperiencePreset.LowBandwidth;
                    var save = Children<Button>(editor).Single(button => Equals(button.Content, Strings.Get("Devices.Save")));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }) ?? throw new IOException("Add editor did not save");
                await window.Write(() => window._library.Save(created.Device, created.Password, created.Remember));
                var device = fixtureStore.Load()!.Entries.Single();
                credentialIds.Add(device.CredentialId!.Value);
                Check(device.Endpoint?.Port == port && window._library.ReadCredential(device)?.Password == password, "save and Credential Manager round trip");
                await window.ChangeDevice(device.Id, entry => entry with
                {
                    VerifiedHostFingerprint = fingerprint,
                    AdditionalDirectoryAliases = [new(directory, "100000001", fingerprint), new(otherDirectory, "100000002", fingerprint)]
                });
                await window.Write(() => window._library.RememberDirectory(directory with { CertificateSha256 = null, UseSystemProxy = false, DisplayName = "Renamed Relay" }));
                var updated = fixtureStore.Load()!;
                Check(updated.DirectoryServers![0] == directory with { UseSystemProxy = false, DisplayName = "Renamed Relay" } &&
                    updated.Entries.Single().AdditionalDirectoryAliases is
                    [{ Directory: { UseSystemProxy: false, DisplayName: "Renamed Relay" } },
                     { Directory: { UseSystemProxy: true, DisplayName: null } }],
                    "proxy policy persists on matching aliases while retaining the directory certificate pin");
                Editor(updated.Entries.Single(), editor =>
                {
                    var routes = Children<Expander>(editor).Single(panel => Equals(panel.Header, Strings.Get("Directory.AdvancedRoutes")));
                    routes.IsExpanded = true;
                    editor.UpdateLayout();
                    var field = Children<Label>(routes).Single(label => Equals(label.Content, Strings.Get("Devices.DirectoryAliases")));
                    var list = (ListBox)field.Target;
                    var remove = Children<Button>(editor).Single(button => Equals(button.Content, Strings.Get("Devices.RemoveDirectoryAlias")));
                    var add = Children<Button>(editor).Single(button => Equals(button.Content, Strings.Get("Devices.AddDirectoryAlias")));
                    Check(list.Visibility == Visibility.Visible && list.Items.Count == 2 && !remove.IsEnabled,
                        "populated aliases are visible and require a selection to remove");
                    for (int remaining = 2; remaining > 0; remaining--)
                    {
                        Check(list.Items.Count == remaining, "each removal removes one alias");
                        list.SelectedIndex = 0;
                        Check(remove.IsEnabled, "selected alias enables removal");
                        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    Check(list.Visibility == Visibility.Collapsed && add.IsEnabled && remove.Visibility == Visibility.Collapsed &&
                        !Children<TextBlock>(routes).Any(text => text.Text == Strings.Get("Devices.NoDirectoryAliases")),
                        "empty alias section keeps only the add action");
                    editor.Close();
                });
                await window.ChangeDevice(device.Id, entry => entry with { AdditionalDirectoryAliases = null, VerifiedHostFingerprint = null });
                Check(device.Preferences is { ExperiencePreset: VideoExperiencePreset.LowBandwidth, FramesPerSecond: 15,
                    Bitrate: 2_000_000, VideoMaximumHeight: 720 }, "device experience preset persisted");
                var displayIdentity = new string('A', 64);
                await window.ChangeDevice(device.Id, entry => entry with { PreferredDisplay = displayIdentity });
                device = fixtureStore.Load()!.Entries.Single();
                Check(device.PreferredDisplay == displayIdentity, "preferred physical display persists in the device library");
                var pendingPreset = VideoExperiencePresets.Apply(device.Preferences, VideoExperiencePreset.Compatibility);
                var merged = MergeSessionPreferences(device.Preferences with { Network = 1 }, device.Preferences, pendingPreset);
                Check(merged is { ExperiencePreset: VideoExperiencePreset.Compatibility, Network: 1, Gpu: false,
                    DecodeMode: VideoDecodeMode.Software, EncoderPreference: VideoEncoderPreference.SoftwareOnly },
                    "session preset merge carries deferred video settings while preserving unrelated edits");
                Check(!File.ReadAllText(Path.Combine(root, "devices.json")).Contains(password, StringComparison.Ordinal), "no plaintext password");
                Check(Editor(device, editor =>
                {
                    var editorHost = (TextBox)editor.FindName("host");
                    Check(editorHost.Text == "127.0.0.1", "editor loads saved address");
                    Check(Equals(((ComboBox)editor.FindName("experiencePreset")).SelectedValue, VideoExperiencePreset.LowBandwidth),
                        "editor loads saved experience preset");
                    editorHost.Text = "localhost";
                    editor.Close();
                }) is null && fixtureStore.Load()!.Entries.Single().Endpoint?.Address == "127.0.0.1", "cancel leaves saved configuration intact");

                var dualRelay = new DeviceRelayTarget(directory with { DisplayName = "Aliyun" }, "123456789", fingerprint);
                var relayOnly = device with
                {
                    Endpoint = null, Relay = dualRelay, VerifiedHostFingerprint = fingerprint,
                    AdditionalEndpoints = null, AdditionalDirectoryAliases = null,
                    PathPreference = ConnectionPathPreference.Automatic, RequiredDirectEndpoint = null
                };
                var dualEdited = Editor(relayOnly, editor =>
                {
                    var editorHost = (TextBox)editor.FindName("host");
                    Check(editorHost.IsVisible && editorHost.Text.Length == 0,
                        "Relay-only device exposes the optional direct host without a mode switch");
                    Check(Children<TextBlock>(editor).Any(text => text.IsVisible &&
                            text.Text.Contains(dualRelay.DeviceId, StringComparison.Ordinal)) &&
                        Children<TextBlock>(editor).Any(text => text.IsVisible && text.Text == "Aliyun"),
                        "Relay device remains visible beside the direct address fields");
                    editorHost.Text = "127.0.0.1";
                    ((TextBox)editor.FindName("port")).Text = port.ToString();
                    var save = Children<Button>(editor).Single(button => Equals(button.Content, Strings.Get("Devices.Save")));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }) ?? throw new IOException("Dual-route editor did not save");
                Check(dualEdited.Device.Endpoint?.Address == "127.0.0.1" && dualEdited.Device.Relay == dualRelay &&
                    dualEdited.Device.Address.Contains(dualRelay.DeviceId, StringComparison.Ordinal) &&
                    dualEdited.Device.Address.Contains("127.0.0.1", StringComparison.Ordinal),
                    "saving a Relay device with a LAN address keeps both routes");
                var dualFile = ComputerConnectionFile.Decode(ComputerConnectionFile.From(dualEdited.Device, null).Encode());
                Check(dualFile.Endpoint?.Address == "127.0.0.1" && dualFile.Directory?.DeviceId == dualRelay.DeviceId,
                    "dual-route device can be exported without dropping either route");

                var offline = device with { Id = Guid.NewGuid(), Name = "Offline Workstation", Endpoint = new("127.0.0.1", 1),
                    Preferences = device.Preferences with { FramesPerSecond = 60, Network = 1, Gpu = false, VideoMaximumHeight = 720,
                        AdaptiveVideoReorder = false, PredictionParityBudgetPercent = 0 }, Favorite = true };
                await window.Write(() => window._library.Save(offline, password, true));
                var second = fixtureStore.Load()!.Entries.Single(entry => entry.Id == offline.Id);
                credentialIds.Add(second.CredentialId!.Value);
                Check(second.Preferences.FramesPerSecond == 60 && device.Preferences.FramesPerSecond != 60 &&
                    second.Preferences.VideoMaximumHeight == 720, "independent settings survive reloading");
                var probeClock = Stopwatch.StartNew();
                await window.Refresh();
                Console.WriteLine(FormattableString.Invariant($"initial_status_scan_ms={probeClock.Elapsed.TotalMilliseconds:F1} devices=2"));
                Check(window._presence.State(device) == ComputerReachability.Online, "actual production admission endpoint answers probe");
                Check(window._presence.State(second) != ComputerReachability.Offline, "first connection failure is debounced");
                await window.Refresh();
                Check(window._presence.State(second) == ComputerReachability.Offline, "second failure marks unreachable");
                var unreachableDirectory = new DeviceDirectorySettings(new Uri("https://127.0.0.1:1/"), Guid.NewGuid())
                    { UseSystemProxy = false };
                var fallback = device with
                {
                    Endpoint = null,
                    Relay = new(unreachableDirectory, "123456789", fingerprint),
                    VerifiedHostFingerprint = fingerprint,
                    AdditionalEndpoints = [new("127.0.0.1", 1), device.Endpoint!]
                };
                var fallbackPresence = new ComputerPresence();
                await fallbackPresence.Refresh([fallback], () => { }, timeout.Token);
                Check(fallbackPresence.State(fallback) == ComputerReachability.Online,
                    "directory offline but a pinned alternate answers the Host status request");
                var measured = fallbackPresence.RoundTrip(fallback);
                var card = new Card(fallback, null);
                card.SetStatus("Online", measured);
                Check(measured is { } rtt && rtt > TimeSpan.Zero && card.Status.Contains("RTT", StringComparison.Ordinal),
                    "the card displays a measured round trip for a pinned alternate address");
                Check(fallbackPresence.RoundTrip(fallback with { AdditionalEndpoints = [] }) is null,
                    "changing the fallback address invalidates its previous round trip");
                await fallbackPresence.Refresh([fallback], fallbackPresence.Invalidate, timeout.Token);
                Check(fallbackPresence.RoundTrip(fallback) is null && fallbackPresence.State(fallback) == ComputerReachability.Unknown,
                    "a network change clears measured presence and invalidates its scan");
                await fallbackPresence.Refresh([fallback], () => { }, timeout.Token);
                Check(fallbackPresence.State(fallback) == ComputerReachability.Online && fallbackPresence.RoundTrip(fallback) is not null,
                    "the next network generation can publish a fresh status and RTT");
                Check(fallbackPresence.State(fallback with { AdditionalEndpoints = [new("127.0.0.1", 1)] }) == ComputerReachability.Unknown,
                    "editing alternate addresses invalidates the previous status");
                Check(await ComputerPresence.Probe(fallback with { VerifiedHostFingerprint = null }, timeout.Token) == ComputerReachability.Unknown,
                    "an address without an approved profile fingerprint cannot establish presence");
                Check(await ComputerPresence.Probe(fallback with { PathPreference = ConnectionPathPreference.RelayOnly }, timeout.Token) == ComputerReachability.Unknown &&
                    await ComputerPresence.Probe(fallback with { PathPreference = ConnectionPathPreference.DirectOnly }, timeout.Token) == ComputerReachability.Online,
                    "forced paths also constrain device status probes");
                TimeSpan? relayOnlyRtt = null;
                var relayOnlyPresence = await ComputerPresence.Probe(fallback with
                {
                    Endpoint = device.Endpoint,
                    PathPreference = ConnectionPathPreference.RelayOnly
                }, timeout.Token, observeRoundTrip: rtt => relayOnlyRtt = rtt);
                Check(relayOnlyPresence == ComputerReachability.Unknown && relayOnlyRtt is null,
                    $"Relay-only presence ignores even a reachable pinned primary direct address (status {relayOnlyPresence})");
                Check(await ComputerPresence.Probe(fallback with
                {
                    PathPreference = ConnectionPathPreference.SpecifiedDirect,
                    RequiredDirectEndpoint = new("127.0.0.1", 1)
                }, timeout.Token) == ComputerReachability.Offline,
                    "specified address status does not count the reachable alternate");
                string wrongPin = fingerprint[0] == 'A' ? new('B', 64) : new('A', 64);
                Check(await ComputerPresence.Probe(fallback with
                {
                    Relay = fallback.Relay with { HostFingerprint = wrongPin },
                    VerifiedHostFingerprint = wrongPin
                }, timeout.Token) == ComputerReachability.Unverified, "wrong TLS certificate never marks the Host online");
                Check(window.devices.Items.Count == 2, "both devices shown");
                Check(window.importConnection.IsEnabled && window.importConnection.IsVisible, "connection file import is available");
                window._detailId = device.Id;
                window.UpdateDetails();
                var example = (Card)window.devices.Items[0];
                example.Thumbnail = new DrawingImage(new GeometryDrawing(
                    new LinearGradientBrush(Colors.Teal, Colors.MidnightBlue, 35), null,
                    new RectangleGeometry(new Rect(0, 0, 320, 240))));
                example.SetStatus("Online", TimeSpan.FromMilliseconds(12));
                Check(example.Badge == Strings.Get("Devices.CardOnline") && example.Status.Contains("RTT"),
                    "compact device status retains detailed latency");
                Snapshot("cards.png");
                var previews = Children<DevicePreview>(window.devices).ToArray();
                Check(previews.Length == 2 && previews.All(p => p.ActualWidth > 0 &&
                    Math.Abs(p.ActualHeight - p.ActualWidth * 9 / 16) <= 1 && p.Clip is not null),
                    "device previews are 16:9 with clipped corners");
                Check(Children<Image>(window.devices).Any(i => i.Source == example.Thumbnail &&
                    i.Stretch == Stretch.UniformToFill), "thumbnail fills the preview without distortion");
                var anchor = Children<Button>(window.devices).First(button => button.Style == window.FindResource("DeviceMoreButton"));
                Render("device-card.png", (FrameworkElement)anchor.Parent);
                var flyout = window.ShowDeviceMenu(anchor, System.Windows.Controls.Primitives.PlacementMode.Bottom, keyboard: true)
                    ?? throw new IOException("Device flyout did not open");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(flyout.IsOpen, "device flyout stays open");
                Check(flyout.Template.FindName("FlyoutBorder", flyout) is Border border &&
                    border.IsVisible && border.CornerRadius == new CornerRadius(8),
                    "device flyout displays the 8-DIP rounded border");
                Render("device-menu.png", flyout);
                var menuActions = flyout.Items.OfType<MenuItem>().ToArray();
                Check(menuActions.Length > 0 && menuActions.All(item => item.Icon is TextBlock { Text.Length: > 0 }),
                    "device flyout actions have icon glyphs");
                Check(menuActions.Any(item => Equals(item.Header, Strings.Get("Devices.ExportConnection"))),
                    "device flyout offers connection file export");
                flyout.IsOpen = false;
                window.search.Text = "Office";
                await Until(() => !window._searchDebounce.IsEnabled);
                Check(window.devices.Items.Count == 1, "search matches one device");
                window.search.Clear();
                window.favorites.IsChecked = true;
                window.Render();
                Check(window.devices.Items.Count == 1, "favorites filters devices");
                window.all.IsChecked = true;
                await window.Write(() => window._library.Change(current => current with { ListView = true }));
                window.Width = 650;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Snapshot("list-compact.png");
                Check(window.ListView && !window.detailPanel.IsVisible, "list preference and compact layout");
                await host.StandardInput.WriteLineAsync("STOP");
                await host.StandardInput.FlushAsync();
                await host.WaitForExitAsync(timeout.Token);
                string events = await host.StandardOutput.ReadToEndAsync(timeout.Token);
                Check(host.ExitCode == 0 && !events.Contains("RD_EVENT", StringComparison.Ordinal), "status probe emitted no approval, capture or session events");
                await window.Refresh();
                Check(window._presence.State(device) == ComputerReachability.Online, "brief outage retains reachable state");
                await window.Refresh();
                Check(window._presence.State(device) == ComputerReachability.Offline, "stopped Host becomes unreachable");
                var edited = Editor(second, editor =>
                {
                    var reorder = (CheckBox)editor.FindName("adaptiveVideoReorder");
                    var parity = (ComboBox)editor.FindName("predictionParityBudget");
                    Check(reorder.IsChecked == false && Equals(parity.SelectedValue, 0), "editor loads saved disabled UDP options");
                    reorder.IsChecked = true;
                    parity.SelectedValue = 6;
                    ((TextBox)editor.FindName("port")).Text = "2";
                    ((PasswordBox)editor.FindName("token")).Password = password;
                    ((ComboBox)editor.FindName("videoFrameRate")).SelectedValue = 120;
                    var save = Children<Button>(editor).Single(button => Equals(button.Content, Strings.Get("Devices.Save")));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }) ?? throw new IOException("Edit did not save");
                await window.Write(() => window._library.Save(edited.Device, edited.Password, edited.Remember));
                second = fixtureStore.Load()!.Entries.Single(entry => entry.Id == second.Id);
                credentialIds.Add(second.CredentialId!.Value);
                Check(second.Endpoint?.Port == 2 && second.Preferences.FramesPerSecond == 120 &&
                    second.Preferences.VideoMaximumHeight == 720, "edit saves changed settings and preserves unrelated options");
                Check(second.Preferences is { AdaptiveVideoReorder: true, PredictionParityBudgetPercent: 6 },
                    "per-device UDP preferences survive reloading");
                Check(MergeSessionPreferences(second.Preferences, device.Preferences, device.Preferences with
                    { PredictionParityBudgetPercent = 3 }) is { AdaptiveVideoReorder: true, PredictionParityBudgetPercent: 3 },
                    "session merge applies only changed UDP preferences");
                var pendingDevice = second with { Id = Guid.NewGuid(), Name = "Prompt", Endpoint = new("127.0.0.1", 3) };
                await window.Write(() => window._library.Save(pendingDevice, "", false));
                var pendingConnection = window.Connect(pendingDevice.Id);
                await Until(() => window._prompts.ContainsKey(pendingDevice.Id));
                window._sessions.Close(pendingDevice.Id);
                await pendingConnection;
                Check(!window._prompts.ContainsKey(pendingDevice.Id) && window._sessions.Phase(pendingDevice.Id) == ConnectionPhase.Idle,
                    "cancel during credential prompt clears the pending session");
                var failedPromptConnection = window.Connect(pendingDevice.Id);
                await Until(() => window._prompts.ContainsKey(pendingDevice.Id));
                var prompt = window._prompts[pendingDevice.Id];
                Snapshot("credential.png", prompt);
                var connectButton = Children<Button>(prompt).Single(button => button.IsDefault);
                Check(connectButton.Style == prompt.FindResource("PrimaryButton") &&
                    Equals(connectButton.Content, Strings.Get("Viewer.Connect")) &&
                    connectButton.Foreground is SolidColorBrush foreground && foreground.Color == Colors.White,
                    "credential prompt has a readable primary connect action");
                var rememberPrompt = Children<CheckBox>(prompt).Single();
                Check(rememberPrompt.IsChecked != true, "connection prompt requires explicit consent to remember");
                rememberPrompt.IsChecked = true;
                Children<PasswordBox>(prompt).Single().Password = password;
                connectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await failedPromptConnection;
                Check(window._sessions.Phase(pendingDevice.Id) == ConnectionPhase.Failed &&
                    fixtureStore.Load()!.Entries.Single(entry => entry.Id == pendingDevice.Id).CredentialId is null,
                    "failed connection leaves the prompted credential unsaved");
                window._sessions.Close(pendingDevice.Id);
                var original = fixtureStore.Load()!.Entries.Single(entry => entry.Id == pendingDevice.Id);
                await window.Write(() => window._library.Save(original with { UserName = "updated-user" },
                    password, remember: true, expected: original));
                var remembered = fixtureStore.Load()!.Entries.Single(entry => entry.Id == pendingDevice.Id);
                credentialIds.Add(remembered.CredentialId!.Value);
                Check(window._library.ReadCredential(remembered) == new ViewerCredential("updated-user", password),
                    "remembering a prompted credential persists the submitted username and protected password");
                await window.Write(() => window._library.Save(original, password, remember: true, expected: original));
                Check(fixtureStore.Load()!.Entries.Single(entry => entry.Id == pendingDevice.Id).CredentialId == remembered.CredentialId,
                    "stale prompt cannot replace a newer credential");
                await window.Write(() => window._library.Delete(pendingDevice.Id));
                await window.Connect(second.Id);
                Check(window._sessions.Phase(second.Id) == ConnectionPhase.Failed && window.IsVisible, "failed direct connection leaves manager open");
                window._sessions.Close(second.Id);
                await window.Connect(second.Id);
                Check(window._sessions.Phase(second.Id) == ConnectionPhase.Failed, "direct connection can be retried");
                window._sessions.Close(second.Id);
                await window.Write(() => window._library.Delete(second.Id));
                Check(fixtureStore.Load()!.Entries is [{ Name: "Office PC" }] && window._library.ReadCredential(second) is null,
                    "delete removes configuration and protected credential");
                File.WriteAllText(Path.Combine(root, "devices.json"), "{broken");
                Check(fixtureStore.Load()?.Entries is [{ Name: "Office PC" }], "backup recovery does not resurrect a deleted device");
                Console.WriteLine("PASS device manager WPF, storage, credential isolation, TLS Host presence, debounce and retry; fixtures=" + root);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                var store = new ViewerCredentialStore("RelaxDesk.Viewer.Device");
                foreach (var key in credentialIds) store.Delete(key.ToString("N"));
                window.Close();
            }
        };
        try { app.Run(window); }
        finally { if (!host.HasExited) host.Kill(entireProcessTree: true); }
    }
}
