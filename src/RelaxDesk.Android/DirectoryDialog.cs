using System.IO;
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
        var current = defaults?.Relay?.Directory;
        if (current is null)
        {
            current = DeviceDirectorySettings.Parse(prefs.GetString("origin", "") ?? "", prefs.GetString("server_id", "") ?? "");
            string? storedPin = prefs.GetString("certificate_sha256", null);
            if (current is not null && DeviceDirectoryProtocol.IsHash(storedPin))
                current = current with { CertificateSha256 = storedPin };
        }
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var context = builder.Context!;
        var palette = AndroidTheme.GetPalette(this);
        var fields = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        fields.SetPadding(Dp(20), 0, Dp(20), Dp(12));
        bool fromQr = scanned is not null;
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

        var access = Section("Directory.Invite");
        var network = Section("qr_network");
        var initial = scanned?.Server ?? current;
        var aliases = (existing?.AdditionalDirectoryAliases ?? []).ToList();
        var origin = fromQr ? null : AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.Origin"),
            initial?.Origin.AbsoluteUri ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var hint = new TextView(context) { Text = AndroidStrings.Get("Directory.AutoId") };
        hint.SetTextColor(palette.PrimaryText);
        if (!fromQr) fields.AddView(hint);
        string? initialStun = defaults is not null ? defaults.StunHost :
            scanned is null || current?.Origin == scanned.Server.Origin && current.ServerId == scanned.Server.ServerId
                ? prefs.GetString("stun_host", "") : null;
        var stunHost = AddDialogField(context, network, palette, AndroidStrings.Get("Directory.StunHost"),
            initialStun ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var deviceId = fromQr ? null : AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.DeviceId"),
            scanned?.DeviceId ?? existing?.Relay?.DeviceId ?? "", InputTypes.ClassNumber);
        deviceId?.SetFilters([new InputFilterLengthFilter(9)]);
        var extraAddresses = AddAdditionalAddressesField(context, network, palette, existing);
        var path = AddPathPreferenceField(context, network, palette, existing, withRelay: true);
        var invite = AddDialogField(context, access, palette, AndroidStrings.Get("Directory.Invite"), "",
            InputTypes.ClassText | InputTypes.TextVariationPassword);
        if (origin is not null) origin.TextChanged += (_, _) => invite.Text = "";
        var activate = new Button(context) { Text = AndroidStrings.Get("Directory.Activate") };
        AndroidTheme.AddAction(access, activate, palette);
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
        Button? save = null;
        DeviceRelayTarget? target = existing?.Relay;

        DeviceDirectorySettings? Read()
        {
            var address = scanned?.Server.Origin ?? DeviceDirectorySettings.ParseOrigin(origin?.Text ?? "");
            if (address is null) return null;
            if (current?.Origin == address) return current;
            if (initial?.Origin == address) return initial;
            return savedHosts.Select(entry => entry.Relay?.Directory).Concat(aliases.Select(alias => alias.Directory))
                .FirstOrDefault(server => server?.Origin == address);
        }
        void Refresh()
        {
            bool idle = search is null;
            if (origin is not null) origin.Enabled = idle;
            if (deviceId is not null) deviceId.Enabled = idle;
            name.Enabled = stunHost.Enabled = invite.Enabled = activate.Enabled = lookup.Enabled = idle;
            if (save is not null)
            {
                save.Enabled = idle && (fromQr || target is not null);
                if (fromQr) save.Text = AndroidStrings.Get(target is null ? "Directory.Lookup" : "qr_save_connect");
            }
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
            var settings = Read();
            var saved = existing?.Relay;
            target = saved is not null && settings == saved.Directory && deviceId?.Text == saved.DeviceId ? saved : null;
            feedback.Text = target?.HostFingerprint ?? "";
            Refresh();
        }

        if (origin is not null) origin.TextChanged += (_, _) => ResetLookup();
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
                current = original.Directory;
                origin!.Text = original.Directory.Origin.AbsoluteUri;
                deviceId!.Text = original.DeviceId;
                ResetLookup();
                RefreshAliases();
            };
        }
        lookup.Click += async (_, _) => await Query(false);
        activate.Click += async (_, _) => await Query(true);
        async Task Query(bool redeem)
        {
            if (search is not null) return;
            var address = scanned?.Server.Origin ?? DeviceDirectorySettings.ParseOrigin(origin?.Text ?? "");
            if (address is null) { Notice("Directory.InvalidSettings"); return; }
            var settings = Read();
            if (scanned?.Server.Origin == address && settings is not null && settings.ServerId != scanned.Server.ServerId)
            { Notice("Directory.ServerChanged"); return; }
            string id = scanned?.DeviceId ?? deviceId?.Text ?? "";
            if (!redeem && !DeviceDirectoryProtocol.IsDeviceId(id)) { Notice("Directory.InvalidId"); return; }
            string stun = ReadStun();
            if (!ValidStun(stun)) { Notice("Directory.InvalidStun"); return; }
            using var cancellation = new CancellationTokenSource();
            search = cancellation;
            target = null;
            Notice("Directory.CheckingEndpoint");
            Refresh();
            try
            {
                if (settings is null)
                {
                    settings = await DeviceDirectoryClient.Discover(address, true, ConfirmDirectoryCertificate, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (settings is null) { Notice("Directory.CertificateDeclined"); return; }
                    if (!await ConfirmDirectoryPrompt("Directory.Title", AndroidStrings.Format("Directory.ConfirmServer",
                        settings.Origin.AbsoluteUri, settings.ServerId.ToString("D")), "Directory.Save", cancellation.Token))
                    { Notice("Directory.ServerDeclined"); return; }
                }
                else
                {
                    var certificate = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (certificate is not null)
                    {
                        if (!await ConfirmDirectoryCertificate(address, certificate, cancellation.Token))
                        { Notice("Directory.CertificateDeclined"); return; }
                        settings = settings with { CertificateSha256 = certificate.Sha256 };
                        var replacement = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (replacement is not null) { Notice("Directory.Unavailable"); return; }
                    }
                }
                current = settings;
                using (var editor = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!.Edit()!)
                {
                    editor.PutString("origin", settings.Origin.AbsoluteUri);
                    editor.PutString("server_id", settings.ServerId.ToString("D"));
                    editor.PutString("certificate_sha256", settings.CertificateSha256);
                    editor.PutString("stun_host", stun);
                    editor.Apply();
                }
                Notice("Directory.Searching");
                using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(settings) };
                if (redeem)
                {
                    try
                    {
                        await client.Redeem(invite.Text ?? "", cancellation.Token);
                        invite.Text = "";
                        Notice("Directory.Activated");
                    }
                    catch (AuthenticationException) { Notice("Directory.InviteRejected"); }
                    return;
                }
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
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AuthenticationException or
                CryptographicException or JsonException or FormatException or OperationCanceledException)
            { if (!cancellation.IsCancellationRequested) Notice("Directory.Unavailable"); }
            finally
            {
                search = null;
                if (!cancellation.IsCancellationRequested) Refresh();
            }
        }
        dialog.DismissEvent += (_, _) => { search?.Cancel(); directoryDialog = null; };
        dialog.Show();
        if (canEditAliases) RefreshAliases();
        save = dialog.GetButton((int)DialogButtonType.Positive)!;
        save.Click += async (_, _) =>
        {
            if (fromQr && target is null) { await Query(false); return; }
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
                ConnectionStore.SaveOrUpdate(this, entry, existing);
                if (existing?.Relay is { } oldRoute && !ConnectionStore.SameRelayEndpoint(oldRoute, route))
                    PasswordStore.Clear(this, existing.Host, existing.Port, existing.Username, oldRoute);
                RefreshPcList();
                dialog.Dismiss();
                if (scanned is not null) LaunchSession(entry);
            }
            catch (IOException) { Notice("Directory.SaveFailed"); }
        };
        ResetLookup();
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

    protected override void OnDestroy()
    {
        directoryDialog?.Dismiss();
        base.OnDestroy();
    }
}
