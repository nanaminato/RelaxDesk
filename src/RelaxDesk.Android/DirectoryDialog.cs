using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Text;
using Android.Widget;
using Android.Views;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

public sealed partial class MainActivity
{
    internal const string DirectoryPrefs = "relaxdesk_device_directory_v1";
    AlertDialog? directoryDialog;

    void ShowDirectoryDialog(SavedHostEntry? existing = null, ConnectionQrRelay? scanned = null)
    {
        if (directoryDialog is not null) return;
        using var prefs = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!;
        var savedHosts = ConnectionStore.Load(this);
        var defaults = existing ?? savedHosts.FirstOrDefault(entry => entry.Relay is { } relay &&
            (scanned is null || relay.Directory.Origin == scanned.Server.Origin &&
                relay.Directory.ServerId == scanned.Server.ServerId));
        bool fromQr = scanned is not null;
        var catalog = RelayServerStore.Load(this).ToList();
        var candidates = new List<DeviceDirectorySettings?> { };
        candidates.AddRange(catalog);
        if (existing?.Relay?.Directory is { } existingDirectory) candidates.Add(existingDirectory);
        if (fromQr) candidates.Add(scanned!.Server);
        var servers = DeviceDirectoryCatalog.Merge(candidates).ToList();
        DeviceDirectorySettings? currentServer;
        if (fromQr)
            currentServer = servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, scanned!.Server));
        else if (existing?.Relay?.Directory is { } original)
            currentServer = servers.FirstOrDefault(server => DeviceDirectoryCatalog.Same(server, original)) ?? servers.FirstOrDefault();
        else
            currentServer = servers.FirstOrDefault();
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var context = builder.Context!;
        var palette = AndroidTheme.GetPalette(this);
        var fields = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        fields.SetPadding(Dp(20), 0, Dp(20), Dp(12));
        var feedback = new TextView(context);
        feedback.SetTextColor(palette.PrimaryText);
        feedback.SetTextIsSelectable(true);
        if (scanned is not null)
        {
            var summary = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
            summary.Background = AndroidTheme.MakeRounded(palette.AccentSubtleBg, Dp(12));
            summary.SetPadding(Dp(16), Dp(12), Dp(16), Dp(12));
            var identity = new TextView(context)
            {
                Text = AndroidStrings.Format("Directory.RelaySelected", scanned.DeviceId),
                TextSize = 18
            };
            identity.SetTextColor(palette.AccentSubtleText);
            var serverLabel = new TextView(context) { Text = scanned.Server.Origin.GetLeftPart(UriPartial.Authority), TextSize = 14 };
            serverLabel.SetTextColor(palette.PrimaryText);
            serverLabel.SetPadding(0, Dp(4), 0, 0);
            serverLabel.SetTextIsSelectable(true);
            summary.AddView(identity);
            summary.AddView(serverLabel);
            fields.AddView(summary);
        }
        var name = AddDialogField(context, fields, palette, AndroidStrings.Get("hint_name"), existing?.Name ?? "");
        if (fromQr)
        {
            feedback.SetPadding(Dp(4), Dp(8), Dp(4), Dp(8));
            feedback.Visibility = ViewStates.Gone;
            fields.AddView(feedback);
        }
        Spinner? serverPicker = null;
        TextView? serverIdView = null;
        if (!fromQr)
        {
            var serverLabel = new TextView(context) { Text = AndroidStrings.Get("Directory.SavedServers"), TextSize = 14 };
            serverLabel.SetTextColor(palette.SecondaryText);
            serverLabel.SetPadding(0, Dp(10), 0, Dp(2));
            fields.AddView(serverLabel);
            serverPicker = new Spinner(context);
            var serverLabels = servers.Select(ServerLabel).ToArray();
            var adapter = new PaletteSpinnerAdapter(context, serverLabels, palette.PrimaryText);
            serverPicker.SetPopupBackgroundDrawable(AndroidTheme.MakeRounded(palette.CardBackground, Dp(8), palette.CardStroke, Dp(1)));
            serverPicker.Adapter = adapter;
            if (servers.Count > 0)
            {
                int index = currentServer is null ? 0 : Math.Max(0, servers.FindIndex(server => DeviceDirectoryCatalog.Same(server, currentServer)));
                serverPicker.SetSelection(index);
                var serverBox = new FrameLayout(context)
                {
                    Background = AndroidTheme.MakeRounded(palette.PageBackground, Dp(6), palette.CardStroke, Dp(1))
                };
                serverBox.SetPadding(Dp(6), 0, Dp(6), 0);
                serverBox.AddView(serverPicker, new FrameLayout.LayoutParams(-1, -2));
                fields.AddView(serverBox);
            }
            else
            {
                serverPicker.Visibility = ViewStates.Gone;
                var hint = new TextView(context) { Text = AndroidStrings.Get("Directory.NoServers"), TextSize = 13 };
                hint.SetTextColor(palette.SecondaryText);
                hint.SetPadding(0, Dp(4), 0, Dp(4));
                fields.AddView(hint);
            }
        }
        var accessStatus = new TextView(context) { TextSize = 13.5f };
        accessStatus.SetTextColor(palette.SecondaryText);
        accessStatus.SetPadding(0, Dp(8), 0, 0);
        var accessRow = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Horizontal };
        accessRow.AddView(accessStatus, new LinearLayout.LayoutParams(0, -2, 1f));
        var refreshAccess = SmallButton(context, palette, "Directory.RefreshAccess");
        accessRow.AddView(refreshAccess, new LinearLayout.LayoutParams(-2, Dp(40)));
        fields.AddView(accessRow);
        Button? manage = null;
        if (!fromQr)
        {
            manage = SmallButton(context, palette, "Directory.ManageServers");
            fields.AddView(manage, new LinearLayout.LayoutParams(-1, Dp(44)) { TopMargin = Dp(4) });
            serverIdView = new TextView(context) { TextSize = 12.5f };
            serverIdView.SetTextColor(palette.SecondaryText);
            serverIdView.SetTextIsSelectable(true);
            fields.AddView(serverIdView);
        }
        var deviceId = fromQr ? null : AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.DeviceId"),
            scanned?.DeviceId ?? existing?.Relay?.DeviceId ?? "", InputTypes.ClassNumber);
        deviceId?.SetFilters([new InputFilterLengthFilter(9)]);
        LinearLayout Section(string key)
        {
            if (!fromQr) return fields;
            var panel = new LinearLayout(context)
            {
                Orientation = global::Android.Widget.Orientation.Vertical,
                Visibility = ViewStates.Gone
            };
            var toggle = new Button(context)
            {
                Gravity = GravityFlags.Start | GravityFlags.CenterVertical,
                Background = AndroidTheme.MakeInteractive(palette.CardBackground, Dp(8), palette.RippleColor,
                    palette.CardStroke, Dp(1))
            };
            toggle.SetAllCaps(false);
            toggle.SetTextColor(palette.PrimaryText);
            toggle.SetPadding(Dp(14), 0, Dp(14), 0);
            toggle.SetMinimumHeight(Dp(48));
            void Expand(bool expanded)
            {
                toggle.Text = (expanded ? "−   " : "＋   ") + AndroidStrings.Get(key);
                panel.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
            }
            Expand(false);
            toggle.Click += (_, _) => Expand(panel.Visibility != ViewStates.Visible);
            fields.AddView(toggle, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(8) });
            fields.AddView(panel);
            return panel;
        }
        var network = Section("qr_network");
        string? initialStun = defaults?.StunHost;
        if (initialStun is null && (scanned is null || currentServer is not null &&
            DeviceDirectoryCatalog.Same(currentServer, scanned.Server)))
            initialStun = prefs.GetString("stun_host", "");
        var stunHost = AddDialogField(context, network, palette, AndroidStrings.Get("Directory.StunHost"),
            initialStun ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var extraAddresses = AddAdditionalAddressesField(context, network, palette, existing);
        var path = AddPathPreferenceField(context, network, palette, existing, withRelay: true);
        var lookup = new Button(context) { Text = AndroidStrings.Get("Directory.Lookup") };
        var aliasRows = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        var addAlias = new Button(context) { Text = AndroidStrings.Get("Devices.AddDirectoryAlias") };
        bool canEditAliases = existing?.Relay is { } initialRoute &&
            DeviceDirectoryProtocol.IsHash(existing.Fingerprint) && initialRoute.MatchesFingerprint(existing.Fingerprint);
        if (!fromQr)
        {
            AndroidTheme.AddAction(fields, lookup, palette);
            fields.AddView(feedback);
        }
        if (canEditAliases)
        {
            fields.AddView(new TextView(context) { Text = AndroidStrings.Get("Devices.DirectoryAliases") });
            fields.AddView(aliasRows);
            AndroidTheme.AddAction(fields, addAlias, palette);
        }
        var scroll = new ScrollView(context);
        scroll.AddView(fields);
        builder.SetTitle(AndroidStrings.Get(fromQr ? "qr_relay_title" : existing is null ? "Directory.ViewerEntry" : "dialog_edit_pc"))!
            .SetView(scroll)!.SetPositiveButton(AndroidStrings.Get(scanned is null ? "save" : "qr_save_connect"), (_, _) => { })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { });
        if (existing is not null)
            builder.SetNeutralButton(AndroidStrings.Get("delete"), (_, _) =>
            {
                try
                {
                    ConnectionStore.Delete(this, existing);
                    PasswordStore.Clear(this, existing.Host, existing.Port, existing.Username, existing.Relay);
                    RefreshPcList();
                }
                catch (IOException) { Toast.MakeText(this, AndroidStrings.Get("Directory.SaveFailed"), ToastLength.Long)?.Show(); }
            });
        var dialog = builder.Create()!;
        directoryDialog = dialog;
        CancellationTokenSource? search = null;
        CancellationTokenSource? accessSearch = null;
        Button? save = null;
        DeviceRelayTarget? target = existing?.Relay;
        var aliases = (existing?.AdditionalDirectoryAliases ?? []).ToList();
        static string ServerLabel(DeviceDirectorySettings server) =>
            $"{server.Origin.GetLeftPart(UriPartial.Authority)} · {server.ServerId:N}"[..Math.Min(
                $"{server.Origin.GetLeftPart(UriPartial.Authority)} · {server.ServerId:N}".Length, 64)];
        void UpdateServerViews()
        {
            if (serverIdView is not null)
                serverIdView.Text = currentServer is null ? "" :
                    $"{AndroidStrings.Get("Directory.ServerId")}: {currentServer.ServerId:D}";
        }
        bool Cataloged(DeviceDirectorySettings server) => catalog.Any(item => DeviceDirectoryCatalog.Same(item, server));
        void Refresh()
        {
            bool idle = search is null;
            if (serverPicker is not null) serverPicker.Enabled = idle;
            if (deviceId is not null) deviceId.Enabled = idle;
            name.Enabled = stunHost.Enabled = idle;
            lookup.Enabled = idle && currentServer is not null;
            if (manage is not null) manage.Enabled = idle;
            save ??= dialog.GetButton((int)DialogButtonType.Positive);
            if (save is not null)
            {
                save.Enabled = idle && (fromQr || target is not null);
                if (fromQr) save.Text = AndroidStrings.Get(target is null ? "Directory.Lookup" : "qr_save_connect");
            }
            if (refreshAccess is not null) refreshAccess.Enabled = idle && currentServer is not null;
            addAlias.Enabled = idle && target is { } found && existing?.Relay is { } original &&
                !ConnectionStore.SameRelayEndpoint(original, found) && aliases.Count < 15;
            if (dialog.GetButton((int)DialogButtonType.Neutral) is { } delete) delete.Enabled = idle;
        }
        void Notice(string key)
        {
            feedback.Text = AndroidStrings.Get(key);
            if (!fromQr) return;
            feedback.Visibility = ViewStates.Visible;
            scroll.Post(() => scroll.ScrollTo(0, 0));
        }
        string ReadStun() => (stunHost.Text ?? "").Trim();
        static bool ValidStun(string host) => host.Length == 0 || host.Length <= 253 && Uri.CheckHostName(host) != UriHostNameType.Unknown;
        void ResetLookup()
        {
            var saved = existing?.Relay;
            target = saved is not null && currentServer is not null && currentServer == saved.Directory && deviceId?.Text == saved.DeviceId ? saved : null;
            feedback.Text = target?.HostFingerprint ?? "";
            Refresh();
        }
        async void RefreshAccessState()
        {
            accessSearch?.Cancel();
            accessSearch = null;
            if (currentServer is not { } server)
            {
                accessStatus.Text = "";
                return;
            }
            var cancellation = new CancellationTokenSource();
            accessSearch = cancellation;
            accessStatus.Text = AndroidStrings.Get("Directory.AccessChecking");
            try
            {
                using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(server) };
                var state = await client.Status(cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                accessStatus.Text = AndroidStrings.Get(state switch
                {
                    ViewerAccessState.Active => "Directory.AccessActive",
                    ViewerAccessState.Inactive => "Directory.AccessInactive",
                    ViewerAccessState.Revoked => "Directory.AccessRevoked",
                    _ => "Directory.AccessUnknown"
                });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (ServerIdentityChangedException)
            {
                if (!cancellation.IsCancellationRequested) accessStatus.Text = AndroidStrings.Get("Directory.ServerChanged");
            }
            catch (Exception)
            {
                if (!cancellation.IsCancellationRequested) accessStatus.Text = AndroidStrings.Get("Directory.AccessUnknown");
            }
            finally
            {
                if (ReferenceEquals(accessSearch, cancellation)) accessSearch = null;
                cancellation.Dispose();
            }
        }
        if (serverPicker is not null)
        {
            serverPicker.ItemSelected += (_, e) =>
            {
                if (e.Position < 0 || e.Position >= servers.Count) return;
                var next = servers[e.Position];
                if (currentServer is not null && DeviceDirectoryCatalog.Same(currentServer, next)) return;
                currentServer = next;
                UpdateServerViews();
                ResetLookup();
                RefreshAccessState();
            };
        }
        if (manage is not null)
            manage.Click += (_, _) =>
            {
                if (search is not null) return;
                directoryDialog?.Dismiss();
                StartActivity(typeof(RelayServersActivity));
            };
        refreshAccess.Click += (_, _) => RefreshAccessState();
        if (deviceId is not null) deviceId.TextChanged += (_, _) => ResetLookup();
        void RefreshAliases()
        {
            aliasRows.RemoveAllViews();
            foreach (var alias in aliases)
            {
                var remove = new Button(context)
                {
                    Text = $"{AndroidStrings.Get("Devices.RemoveDirectoryAlias")} · {alias.DeviceId} · {alias.Directory.Origin.AbsoluteUri}"
                };
                remove.Click += (_, _) =>
                {
                    if (search is not null) return;
                    aliases.Remove(alias);
                    RefreshAliases();
                };
                aliasRows.AddView(remove);
            }
            Refresh();
        }
        if (canEditAliases)
        {
            addAlias.Click += (_, _) =>
            {
                if (search is not null || target is not { } found || existing?.Relay is not { } original ||
                    aliases.Count >= 15 || ConnectionStore.SameRelayEndpoint(original, found)) return;
                if (!found.MatchesFingerprint(existing.Fingerprint))
                {
                    Notice("Devices.DirectoryAliasMismatch");
                    return;
                }
                if (!aliases.Any(alias => ConnectionStore.SameRelayEndpoint(alias, found))) aliases.Add(found);
                currentServer = original.Directory;
                if (serverPicker is not null)
                {
                    int index = servers.FindIndex(server => DeviceDirectoryCatalog.Same(server, original.Directory));
                    if (index >= 0) serverPicker.SetSelection(index);
                }
                deviceId?.SetText(original.DeviceId, TextView.BufferType.Editable);
                UpdateServerViews();
                ResetLookup();
                RefreshAliases();
            };
        }
        lookup.Click += async (_, _) => await Query();
        async Task Query()
        {
            if (search is not null) return;
            if (currentServer is not { } selected) { Notice("Directory.InvalidSettings"); return; }
            string id = fromQr ? scanned!.DeviceId : deviceId?.Text ?? "";
            if (!DeviceDirectoryProtocol.IsDeviceId(id)) { Notice("Directory.InvalidId"); return; }
            string stun = ReadStun();
            if (!ValidStun(stun)) { Notice("Directory.InvalidStun"); return; }
            using var cancellation = new CancellationTokenSource();
            search = cancellation;
            target = null;
            Notice("Directory.CheckingEndpoint");
            Refresh();
            try
            {
                var settings = selected;
                bool known = Cataloged(selected);
                bool replacePin = false;
                if (!known)
                {
                    var discovered = await DeviceDirectoryClient.Discover(selected.Origin, selected.UseSystemProxy,
                        ConfirmDirectoryCertificate, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (discovered is null) { Notice("Directory.CertificateDeclined"); return; }
                    if (discovered.ServerId != selected.ServerId) { Notice("Directory.ServerChanged"); return; }
                    if (!await ConfirmDirectoryPrompt("Directory.Title", AndroidStrings.Format("Directory.ConfirmServer",
                        discovered.Origin.AbsoluteUri, discovered.ServerId.ToString("D")), "Directory.Save", cancellation.Token))
                    { Notice("Directory.ServerDeclined"); return; }
                    settings = discovered;
                }
                else
                {
                    var certificate = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (certificate is not null)
                    {
                        if (!await ConfirmDirectoryCertificate(settings.Origin, certificate, cancellation.Token))
                        { Notice("Directory.CertificateDeclined"); return; }
                        settings = settings with { CertificateSha256 = certificate.Sha256 };
                        replacePin = true;
                        var replacement = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (replacement is not null) { Notice("Directory.Unavailable"); return; }
                    }
                }
                try
                {
                    settings = settings with { DisplayName = selected.DisplayName };
                    RelayServerStore.Remember(this, settings, verifiedEdit: replacePin);
                }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    Notice("Directory.SaveFailed");
                    return;
                }
                using (var editor = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!.Edit()!)
                    editor.PutString("stun_host", stun)?.Apply();
                catalog = DeviceDirectoryCatalog.Merge(new DeviceDirectorySettings?[] { settings }.Concat(catalog)).ToList();
                currentServer = settings;
                UpdateServerViews();
                Notice("Directory.Searching");
                using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(settings) };
                var entry = await client.Lookup(id, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                Notice(entry is null ? "Directory.NotOnline" : "Directory.LookupFound");
                if (entry is not null)
                {
                    var saved = existing?.Relay;
                    if (saved is not null && saved.Directory.Origin == settings.Origin &&
                        saved.Directory.ServerId == settings.ServerId && saved.DeviceId == entry.DeviceId &&
                        !saved.MatchesFingerprint(entry.HostFingerprint))
                    {
                        Notice("Directory.HostFingerprintChanged");
                        return;
                    }
                    target = new(settings, entry.DeviceId, entry.HostFingerprint);
                    feedback.Text += "\n" + entry.HostFingerprint;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (ServerIdentityChangedException) { Notice("Directory.ServerChanged"); }
            catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error))
            { if (!cancellation.IsCancellationRequested) Notice("Directory.NotActivated"); }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AuthenticationException or
                CryptographicException or JsonException or FormatException or OperationCanceledException)
            { if (!cancellation.IsCancellationRequested) Notice("Directory.Unavailable"); }
            finally
            {
                search = null;
                if (!cancellation.IsCancellationRequested)
                {
                    Refresh();
                    RefreshAccessState();
                }
            }
        }
        dialog.DismissEvent += (_, _) =>
        {
            search?.Cancel();
            accessSearch?.Cancel();
            directoryDialog = null;
        };
        dialog.Show();
        if (canEditAliases) RefreshAliases();
        save = dialog.GetButton((int)DialogButtonType.Positive)!;
        save.Click += async (_, _) =>
        {
            if (fromQr && target is null) { await Query(); return; }
            if (target is not { } route) return;
            string stun = ReadStun();
            if (!ValidStun(stun)) { Notice("Directory.InvalidStun"); return; }
            string alias = (name.Text ?? "").Trim();
            if (alias.Length == 0) alias = route.DeviceId;
            if (!DirectEndpointList.TryParse(extraAddresses.Text ?? "", null, out var additional))
            {
                extraAddresses.Error = AndroidStrings.Get("Devices.AdditionalAddressesInvalid");
                return;
            }
            if (!TryReadPath(path, out var preference, out var required)) return;
            try
            {
                var entry = new SavedHostEntry(alias, route.DeviceId, 0, "", "", DateTime.UtcNow.Ticks)
                {
                    Relay = route,
                    StunHost = stun,
                    AdditionalEndpoints = additional.Length == 0 ? null : additional,
                    PathPreference = preference,
                    RequiredDirectEndpoint = required
                };
                var previous = ConnectionStore.FindRelay(this, route);
                if (previous is not null)
                    entry = entry with { Fingerprint = previous.Fingerprint, Username = previous.Username,
                        AdditionalDirectoryAliases = route.MatchesFingerprint(previous.Fingerprint)
                            ? canEditAliases && existing?.Relay is { } original && ConnectionStore.SameRelayEndpoint(original, route)
                                ? aliases.Count == 0 ? null : aliases.ToArray()
                                : previous.AdditionalDirectoryAliases
                            : null };
                RelayServerStore.Remember(this, route.Directory);
                ConnectionStore.SaveOrUpdate(this, entry, existing);
                if (existing?.Relay is { } oldRoute && !ConnectionStore.SameRelayEndpoint(oldRoute, route))
                    PasswordStore.Clear(this, existing.Host, existing.Port, existing.Username, oldRoute);
                RefreshPcList();
                dialog.Dismiss();
                if (scanned is not null) LaunchSession(entry);
            }
            catch (Exception error) when (error is IOException or InvalidDataException) { Notice("Directory.SaveFailed"); }
        };
        UpdateServerViews();
        ResetLookup();
        RefreshAccessState();
    }

    Task<bool> ConfirmDirectoryCertificate(Uri origin, DirectoryCertificate certificate, CancellationToken cancellation) =>
        ConfirmDirectoryPrompt("Directory.CertificateTitle", AndroidStrings.Format("Directory.CertificatePrompt",
            origin.AbsoluteUri, certificate.Sha256, certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            "Directory.TrustCertificate", cancellation);

    async Task<bool> ConfirmDirectoryPrompt(string title, string message, string positive,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var prompt = AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get(title))!
            .SetMessage(message)!
            .SetPositiveButton(AndroidStrings.Get(positive), (_, _) => decision.TrySetResult(true))!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => decision.TrySetResult(false))!
            .Create()!;
        prompt.DismissEvent += (_, _) => decision.TrySetResult(false);
        prompt.Show();
        using var registration = cancellation.Register(() => RunOnUiThread(() =>
        {
            if (decision.TrySetCanceled(cancellation)) prompt.Dismiss();
        }));
        bool accepted = await decision.Task;
        cancellation.ThrowIfCancellationRequested();
        return accepted;
    }

    Button SmallButton(Context context, ThemePalette palette, string key)
    {
        var button = new Button(context) { Text = AndroidStrings.Get(key), TextSize = 14f };
        button.SetAllCaps(false);
        button.StateListAnimator = null;
        button.Elevation = 0;
        button.BackgroundTintList = null;
        button.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(6), palette.RippleColor, palette.CardStroke, Dp(1));
        button.SetTextColor(palette.ButtonNeutralText);
        button.SetMinimumHeight(Dp(40));
        button.SetPadding(Dp(10), 0, Dp(10), 0);
        return button;
    }

    protected override void OnDestroy()
    {
        directoryDialog?.Dismiss();
        base.OnDestroy();
    }
}
