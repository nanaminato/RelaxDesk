using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Text;
using Android.Widget;
using Android.Views;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using Orientation = Android.Widget.Orientation;
using Resource = RelaxDesk.Android.Resource;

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

        var fields = new LinearLayout(context) { Orientation = Orientation.Vertical };
        fields.SetPadding(Dp(18), Dp(4), Dp(18), Dp(12));
        var notice = FluentUi.Notice(context, palette);
        fields.AddView(notice, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });

        if (fromQr)
        {
            var summary = new LinearLayout(context) { Orientation = Orientation.Vertical };
            summary.Background = AndroidTheme.MakeRounded(palette.AccentSubtleBg, Dp(12));
            summary.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
            summary.AddView(FluentUi.Text(context, AndroidStrings.Get("Directory.RelayDevice"), 12.5f,
                palette.AccentSubtleText));
            var idText = FluentUi.Text(context, scanned!.DeviceId, 22, palette.AccentSubtleText, semibold: true);
            idText.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
            idText.SetTextIsSelectable(true);
            idText.SetPadding(0, Dp(4), 0, Dp(4));
            summary.AddView(idText);
            var serverLabel = FluentUi.Text(context, scanned!.Server.Origin.GetLeftPart(UriPartial.Authority), 12.5f,
                palette.SecondaryText);
            serverLabel.SetTextIsSelectable(true);
            summary.AddView(serverLabel);
            fields.AddView(summary, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(12) });
        }

        var nameCard = FluentUi.Card(context, palette, radiusDp: 12, padH: 14, padV: 10);
        var name = AddLabeledField(context, nameCard, palette, "hint_name", existing?.Name ?? "");
        fields.AddView(nameCard, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });

        LinearLayout? serverSelector = null;
        TextView? accessStatus = null, serverSelectorTitle = null, serverSelectorSubtitle = null, serverIdView = null;
        LinearLayout? accessRow = null;
        EditText? deviceId = null;
        Button? refreshAccess = null, lookup = null, manage = null, addAlias = null;
        var aliasRows = new LinearLayout(context) { Orientation = Orientation.Vertical };
        var fingerprintBlock = new LinearLayout(context) { Orientation = Orientation.Vertical };
        var fingerprintView = FluentUi.Text(context, "", 12.5f, palette.PrimaryText);
        fingerprintView.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        fingerprintView.SetTextIsSelectable(true);
        fingerprintView.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        fingerprintView.Background = AndroidTheme.MakeRounded(palette.ButtonNeutralBg, Dp(8), palette.CardStroke, Dp(1));
        fingerprintBlock.AddView(FluentUi.Text(context, AndroidStrings.Get("Directory.HostFingerprint"), 12.5f,
            palette.SecondaryText, semibold: true));
        fingerprintBlock.AddView(fingerprintView, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(4) });
        fingerprintBlock.Visibility = ViewStates.Gone;

        TextView SectionTitle(string key)
        {
            var title = FluentUi.Text(context, AndroidStrings.Get(key), 15.5f, palette.PrimaryText, semibold: true);
            title.SetPadding(0, 0, 0, Dp(4));
            return title;
        }

        if (!fromQr)
        {
            var relayCard = FluentUi.Card(context, palette, radiusDp: 12, padH: 14, padV: 14);
            relayCard.AddView(SectionTitle("Directory.RelayDevice"));
            if (servers.Count > 0)
            {
                serverSelector = new LinearLayout(context) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
                serverSelector.SetGravity(GravityFlags.CenterVertical);
                serverSelector.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));
                serverSelector.SetMinimumHeight(Dp(56));
                serverSelector.Background = AndroidTheme.MakeInteractive(palette.ButtonNeutralBg, Dp(8),
                    palette.RippleColor, palette.CardStroke, Dp(1));
                var selectorColumn = new LinearLayout(context) { Orientation = Orientation.Vertical };
                serverSelectorTitle = FluentUi.Text(context, "", 15, palette.PrimaryText, semibold: true);
                serverSelectorTitle.SetSingleLine(true);
                serverSelectorTitle.Ellipsize = TextUtils.TruncateAt.End;
                selectorColumn.AddView(serverSelectorTitle);
                serverSelectorSubtitle = FluentUi.Text(context, "", 12.5f, palette.SecondaryText);
                serverSelectorSubtitle.SetSingleLine(true);
                serverSelectorSubtitle.Ellipsize = TextUtils.TruncateAt.Middle;
                serverSelectorSubtitle.SetPadding(0, Dp(2), 0, 0);
                selectorColumn.AddView(serverSelectorSubtitle);
                serverSelector.AddView(selectorColumn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                serverSelector.AddView(FluentUi.Icon(context, Resource.Drawable.ic_fluent_chevron_down_24,
                    palette.SecondaryText, 22), new LinearLayout.LayoutParams(Dp(22), Dp(22)) { LeftMargin = Dp(6) });
                relayCard.AddView(serverSelector, new LinearLayout.LayoutParams(-1, Dp(56)) { BottomMargin = Dp(4) });

                accessRow = new LinearLayout(context) { Orientation = Orientation.Horizontal };
                accessRow.SetGravity(GravityFlags.CenterVertical);
                accessRow.SetPadding(Dp(2), Dp(4), Dp(2), Dp(4));
                accessStatus = FluentUi.Text(context, "", 12.5f, palette.AccentSubtleText);
                accessStatus.SetTextIsSelectable(true);
                accessRow.AddView(accessStatus, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                refreshAccess = FluentUi.Button(context, palette, AndroidStrings.Get("Directory.RefreshAccess"),
                    heightDp: 36, textSp: 12.5f);
                refreshAccess.SetPadding(Dp(10), 0, Dp(10), 0);
                accessRow.AddView(refreshAccess, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(36))
                {
                    LeftMargin = Dp(8)
                });
                relayCard.AddView(accessRow);
                serverIdView = FluentUi.Text(context, "", 12, palette.SecondaryText);
                serverIdView.SetTextIsSelectable(true);
                serverIdView.SetPadding(Dp(2), Dp(4), Dp(2), Dp(6));
                relayCard.AddView(serverIdView);
            }
            else
            {
                var noServersHint = FluentUi.Text(context, AndroidStrings.Get("Directory.NoServers"), 13,
                    palette.SecondaryText);
                noServersHint.SetPadding(Dp(2), 0, Dp(2), Dp(8));
                relayCard.AddView(noServersHint);
            }
            manage = FluentUi.Button(context, palette, AndroidStrings.Get("Directory.ManageServers"),
                primary: servers.Count == 0, heightDp: 40, textSp: 13.5f);
            relayCard.AddView(manage, new LinearLayout.LayoutParams(-1, Dp(40)) { TopMargin = Dp(4), BottomMargin = Dp(10) });

            var deviceIdInput = AddLabeledField(context, relayCard, palette, "Directory.DeviceId",
                scanned?.DeviceId ?? existing?.Relay?.DeviceId ?? "", InputTypes.ClassNumber);
            deviceIdInput.SetFilters([new InputFilterLengthFilter(9)]);
            deviceId = deviceIdInput;
            lookup = FluentUi.Button(context, palette, AndroidStrings.Get("Directory.Lookup"), heightDp: 42, textSp: 14);
            relayCard.AddView(lookup, new LinearLayout.LayoutParams(-1, Dp(42)) { TopMargin = Dp(2) });
            relayCard.AddView(fingerprintBlock, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(10), BottomMargin = Dp(2) });
        }
        else
        {
            fields.AddView(fingerprintBlock, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });
        }
        if (!fromQr)
        {
            var relayCard = (LinearLayout?)deviceId?.Parent;
            if (relayCard is not null)
                fields.AddView(relayCard, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });
        }

        bool advancedWithData = existing is not null && (
            existing.StunHost is { Length: > 0 } || existing.AdditionalEndpoints is { Length: > 0 } ||
            existing.PathPreference != ConnectionPathPreference.Automatic || existing.RequiredDirectEndpoint is not null);
        var advanced = FluentUi.Card(context, palette, radiusDp: 12, padH: 0, padV: 0);
        var advHeader = new LinearLayout(context) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
        advHeader.SetGravity(GravityFlags.CenterVertical);
        advHeader.SetPadding(Dp(14), Dp(13), Dp(10), Dp(13));
        advHeader.SetMinimumHeight(Dp(52));
        advHeader.Background = AndroidTheme.MakeInteractive(Color.Transparent, Dp(12), palette.RippleColor);
        advHeader.AddView(FluentUi.IconTile(context, palette, Resource.Drawable.ic_fluent_swap_horiz_24, 32, 18),
            new LinearLayout.LayoutParams(Dp(32), Dp(32)) { RightMargin = Dp(10) });
        advHeader.AddView(FluentUi.Text(context, AndroidStrings.Get("Directory.AdvancedRoutes"), 15.5f,
            palette.PrimaryText, semibold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var advChevron = FluentUi.Icon(context, Resource.Drawable.ic_fluent_chevron_down_24, palette.SecondaryText, 22);
        advHeader.AddView(advChevron, new LinearLayout.LayoutParams(Dp(22), Dp(22)));
        advanced.AddView(advHeader);
        var advBody = new LinearLayout(context) { Orientation = Orientation.Vertical };
        advBody.SetPadding(Dp(14), 0, Dp(14), Dp(12));
        advanced.AddView(advBody);
        void ShowAdvanced(bool show)
        {
            advBody.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            advChevron.SetImageResource(show ? Resource.Drawable.ic_fluent_chevron_up_24 : Resource.Drawable.ic_fluent_chevron_down_24);
        }
        ShowAdvanced(advancedWithData);
        advHeader.Click += (_, _) => ShowAdvanced(advBody.Visibility != ViewStates.Visible);

        var stunHost = AddLabeledField(context, advBody, palette, "Directory.StunHost", InitialStun(prefs, defaults, scanned, currentServer),
            InputTypes.ClassText | InputTypes.TextVariationUri);
        var extraAddresses = AddLabeledField(context, advBody, palette, "Devices.AdditionalAddresses",
            string.Join("\n", existing?.AdditionalEndpoints ?? []));
        extraAddresses.SetSingleLine(false);
        extraAddresses.SetMinLines(2);
        extraAddresses.SetMaxLines(4);
        extraAddresses.Gravity = GravityFlags.Top;
        extraAddresses.SetFilters([new InputFilterLengthFilter(DirectEndpointList.MaximumTextLength)]);
        if (existing is not null && RecentDirectAddress(existing) is { } discovered)
        {
            var observed = FluentUi.Text(context, AndroidStrings.Format("Devices.RecentDirectAddress", discovered.ToString()),
                12, palette.SecondaryText);
            observed.SetPadding(Dp(2), 0, Dp(2), Dp(4));
            advBody.AddView(observed);
        }
        var path = AddPathPreferenceField(context, advBody, palette, existing, withRelay: true);
        var pathHint = FluentUi.Text(context, AndroidStrings.Get("Directory.RelayPathHint"), 12, palette.SecondaryText);
        pathHint.SetLineSpacing(0, 1.1f);
        pathHint.SetPadding(Dp(4), 0, Dp(4), 0);
        advBody.AddView(pathHint);
        fields.AddView(advanced, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(10) });

        var canEditAliases = existing?.Relay is { } initialRoute &&
            DeviceDirectoryProtocol.IsHash(existing.Fingerprint) && initialRoute.MatchesFingerprint(existing.Fingerprint);
        if (canEditAliases)
        {
            var aliasCard = FluentUi.Card(context, palette, radiusDp: 12, padH: 14, padV: 14);
            aliasCard.AddView(SectionTitle("Devices.DirectoryAliases"));
            aliasCard.AddView(aliasRows);
            addAlias = FluentUi.Button(context, palette, AndroidStrings.Get("Devices.AddDirectoryAlias"), heightDp: 40, textSp: 13.5f);
            aliasCard.AddView(addAlias, new LinearLayout.LayoutParams(-1, Dp(40)) { TopMargin = Dp(4) });
            fields.AddView(aliasCard, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(4) });
        }
        else
        {
            addAlias = new Button(context);
        }

        var scroll = FluentUi.CreateScrollView(context, padRightDp: 6);
        scroll.AddView(fields);
        builder.SetTitle(AndroidStrings.Get(fromQr || existing is null ? "qr_relay_title" : "dialog_edit_pc"))!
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

        static string ServerLabel(DeviceDirectorySettings server)
        {
            string name = string.IsNullOrWhiteSpace(server.DisplayName)
                ? server.Origin.GetLeftPart(UriPartial.Authority) : server.DisplayName;
            return $"{name} · {server.ServerId:N}"[..Math.Min($"{name} · {server.ServerId:N}".Length, 64)];
        }
        void UpdateServerViews()
        {
            if (serverIdView is not null)
                serverIdView.Text = currentServer is null ? "" :
                    $"{AndroidStrings.Get("Directory.ServerId")}: {currentServer.ServerId:D}";
            if (serverSelectorTitle is not null)
                serverSelectorTitle.Text = currentServer is null ? AndroidStrings.Get("Directory.SavedServers") :
                    (string.IsNullOrWhiteSpace(currentServer.DisplayName)
                        ? currentServer.Origin.GetLeftPart(UriPartial.Authority) : currentServer.DisplayName);
            if (serverSelectorSubtitle is not null)
                serverSelectorSubtitle.Text = currentServer is null || string.IsNullOrWhiteSpace(currentServer.DisplayName)
                    ? "" : currentServer.Origin.AbsoluteUri;
            if (accessRow is not null)
                accessRow.Visibility = currentServer is null ? ViewStates.Gone : ViewStates.Visible;
        }
        bool Cataloged(DeviceDirectorySettings server) => catalog.Any(item => DeviceDirectoryCatalog.Same(item, server));
        void Refresh()
        {
            bool idle = search is null;
            if (serverSelector is not null) serverSelector.Enabled = idle && servers.Count > 0;
            if (deviceId is not null) deviceId.Enabled = idle;
            name.Enabled = stunHost.Enabled = extraAddresses.Enabled = idle;
            if (lookup is not null) lookup.Enabled = idle && currentServer is not null;
            if (manage is not null) manage.Enabled = idle;
            save ??= dialog.GetButton((int)DialogButtonType.Positive);
            if (save is not null)
            {
                save.Enabled = idle && (fromQr || target is not null);
                if (fromQr) save.Text = AndroidStrings.Get(target is null ? "Directory.Lookup" : "qr_save_connect");
            }
            if (refreshAccess is not null) refreshAccess.Enabled = idle && currentServer is not null;
            addAlias!.Enabled = canEditAliases && idle && target is { } found && existing?.Relay is { } original &&
                !ConnectionStore.SameRelayEndpoint(original, found) && aliases.Count < 15;
            if (dialog.GetButton((int)DialogButtonType.Neutral) is { } delete) delete.Enabled = idle;
        }
        void Notice(string key)
        {
            notice.Text = AndroidStrings.Get(key);
            notice.Visibility = ViewStates.Visible;
            scroll.Post(() => scroll.ScrollTo(0, 0));
        }
        void SetFingerprint(string value)
        {
            fingerprintView.Text = value;
            fingerprintBlock.Visibility = value.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        }
        string ReadStun() => (stunHost.Text ?? "").Trim();
        static bool ValidStun(string host) => host.Length == 0 || host.Length <= 253 && Uri.CheckHostName(host) != UriHostNameType.Unknown;
        void ResetLookup()
        {
            var saved = existing?.Relay;
            target = saved is not null && currentServer is not null && currentServer == saved.Directory && deviceId?.Text == saved.DeviceId ? saved : null;
            SetFingerprint(target?.HostFingerprint ?? "");
            Refresh();
        }
        async void RefreshAccessState()
        {
            accessSearch?.Cancel();
            accessSearch = null;
            if (currentServer is not { } server)
            {
                if (accessStatus is not null) accessStatus.Text = "";
                return;
            }
            if (accessStatus is null) return;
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
        void SelectServer(int index)
        {
            if (index < 0 || index >= servers.Count) return;
            var next = servers[index];
            if (currentServer is not null && DeviceDirectoryCatalog.Same(currentServer, next)) return;
            currentServer = next;
            UpdateServerViews();
            ResetLookup();
            RefreshAccessState();
        }
        if (serverSelector is not null)
        {
            serverSelector.Click += (_, _) =>
            {
                if (search is not null || servers.Count == 0) return;
                string[] labels = servers.Select(ServerLabel).ToArray();
                int selectedIndex = currentServer is null ? 0 : Math.Max(0, servers.FindIndex(server => DeviceDirectoryCatalog.Same(server, currentServer)));
                AndroidTheme.CreateDialogBuilder(this)
                    .SetTitle(AndroidStrings.Get("Directory.SavedServers"))!
                    .SetSingleChoiceItems(labels, selectedIndex, (sender, e) =>
                    {
                        (sender as Dialog)?.Dismiss();
                        SelectServer(e.Which);
                    })!
                    .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!
                    .Show();
            };
        }
        if (manage is not null)
            manage.Click += (_, _) =>
            {
                if (search is not null) return;
                directoryDialog?.Dismiss();
                StartActivity(typeof(RelayServersActivity));
            };
        if (refreshAccess is not null) refreshAccess.Click += (_, _) => RefreshAccessState();
        if (deviceId is not null) deviceId.TextChanged += (_, _) => ResetLookup();
        void RefreshAliases()
        {
            aliasRows.RemoveAllViews();
            foreach (var alias in aliases)
            {
                var row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(Dp(2), Dp(6), 0, Dp(6));
                var text = new LinearLayout(context) { Orientation = Orientation.Vertical };
                var idView = FluentUi.Text(context, alias.DeviceId, 14, palette.PrimaryText, semibold: true);
                idView.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
                text.AddView(idView);
                var originView = FluentUi.Text(context, alias.Directory.Origin.GetLeftPart(UriPartial.Authority), 12,
                    palette.SecondaryText);
                originView.SetSingleLine(true);
                originView.Ellipsize = TextUtils.TruncateAt.Middle;
                text.AddView(originView);
                row.AddView(text, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                var remove = FluentUi.IconButton(context, palette, Resource.Drawable.ic_fluent_delete_24,
                    AndroidStrings.Get("Devices.RemoveDirectoryAlias"), palette.DangerSubtleText, 38);
                remove.Click += (_, _) =>
                {
                    if (search is not null) return;
                    aliases.Remove(alias);
                    RefreshAliases();
                };
                row.AddView(remove);
                aliasRows.AddView(row, new LinearLayout.LayoutParams(-1, -2));
            }
            Refresh();
        }
        if (canEditAliases)
        {
            addAlias!.Click += (_, _) =>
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
                UpdateServerViews();
                ResetLookup();
                RefreshAliases();
            };
        }
        if (lookup is not null) lookup.Click += async (_, _) => await Query();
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
            SetFingerprint("");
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
                    SetFingerprint(entry.HostFingerprint);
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
        int dialogWidth = Math.Min(Dp(620), Resources!.DisplayMetrics!.WidthPixels - Dp(24));
        dialog.Window?.SetLayout(Math.Max(1, dialogWidth), ViewGroup.LayoutParams.WrapContent);
        if (dialog.GetButton((int)DialogButtonType.Positive) is { } positiveButton)
        {
            positiveButton.SetTextColor(palette.AccentBg);
            positiveButton.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        }
        if (dialog.GetButton((int)DialogButtonType.Negative) is { } negativeButton)
            negativeButton.SetTextColor(palette.SecondaryText);
        if (dialog.GetButton((int)DialogButtonType.Neutral) is { } neutralButton)
            neutralButton.SetTextColor(palette.DangerSubtleText);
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
                    AddressPreference = path.Family(),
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

    static string InitialStun(ISharedPreferences prefs, SavedHostEntry? defaults, ConnectionQrRelay? scanned,
        DeviceDirectorySettings? currentServer)
    {
        string? value = defaults?.StunHost;
        if (value is null && (scanned is null || currentServer is not null &&
            DeviceDirectoryCatalog.Same(currentServer, scanned.Server)))
            value = prefs.GetString("stun_host", "");
        return value ?? "";
    }

    EditText AddLabeledField(Context context, LinearLayout parent, ThemePalette palette, string labelKey, string value,
        InputTypes type = InputTypes.ClassText)
    {
        string label = AndroidStrings.Get(labelKey);
        var labelView = FluentUi.Text(context, label, 12.5f, palette.SecondaryText);
        labelView.SetPadding(Dp(4), Dp(8), 0, Dp(4));
        parent.AddView(labelView);
        var edit = new EditText(context)
        {
            Text = value,
            InputType = type,
            SaveEnabled = false,
            ImportantForAutofill = ImportantForAutofill.No,
            ContentDescription = label
        };
        edit.SetSingleLine(true);
        AndroidTheme.StyleField(edit, palette);
        parent.AddView(edit, new LinearLayout.LayoutParams(-1, -2) { BottomMargin = Dp(6) });
        return edit;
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
        thumbnailGeneration++;
        DisposeThumbnailCache();
        base.OnDestroy();
    }
}
