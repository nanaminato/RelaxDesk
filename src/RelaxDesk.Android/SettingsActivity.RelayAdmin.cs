using Android.App;
using Android.Content;
using Android.Text;
using Android.Widget;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

public sealed partial class SettingsActivity
{
    AlertDialog? adminDialog;

    void ShowRelayAdmin()
    {
        if (adminDialog is not null) return;
        var prefs = GetSharedPreferences(MainActivity.DirectoryPrefs, FileCreationMode.Private)!;
        var current = DeviceDirectorySettings.Parse(prefs.GetString("origin", "") ?? "", prefs.GetString("server_id", "") ?? "");
        if (current is not null && prefs.GetString("certificate_sha256", null) is { } pin && DeviceDirectoryProtocol.IsHash(pin))
            current = current with { CertificateSha256 = pin };
        var servers = ConnectionStore.Load(this)
            .SelectMany(entry => (entry.AdditionalDirectoryAliases ?? []).Prepend(entry.Relay))
            .Select(route => route?.Directory).Prepend(current).OfType<DeviceDirectorySettings>()
            .DistinctBy(ViewerAccess.KeyName).ToArray();
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var context = builder.Context!;
        var fields = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        fields.SetPadding(Dp(20), Dp(8), Dp(20), Dp(12));
        var palette = AndroidTheme.GetPalette(this);
        void Label(string key, int top)
        {
            var label = new TextView(context) { Text = AndroidStrings.Get(key), TextSize = 14 };
            label.SetTextColor(palette.SecondaryText);
            label.SetPadding(0, Dp(top), 0, Dp(6));
            fields.AddView(label);
        }
        var choices = new Spinner(context);
        if (servers.Length > 0)
        {
            var adapter = new ArrayAdapter<string>(context, global::Android.Resource.Layout.SimpleSpinnerItem,
                servers.Select(server => server.Origin.GetLeftPart(UriPartial.Authority)).ToArray());
            adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
            choices.Adapter = adapter;
            Label("Directory.Origin", 0);
            var serverBox = new FrameLayout(context)
            {
                Background = AndroidTheme.MakeRounded(palette.PageBackground, Dp(6), palette.CardStroke, Dp(1))
            };
            serverBox.SetPadding(Dp(6), 0, Dp(6), 0);
            choices.SetMinimumHeight(Dp(48));
            serverBox.AddView(choices, new FrameLayout.LayoutParams(-1, -2));
            fields.AddView(serverBox);
        }
        var custom = new CheckBox(context) { Text = AndroidStrings.Get("Directory.CustomAdmin") };
        if (servers.Length > 0)
            fields.AddView(custom, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(8) });
        else Label("Directory.Origin", 0);
        var address = new EditText(context)
        {
            Hint = "https://",
            InputType = InputTypes.ClassText | InputTypes.TextVariationUri
        };
        address.SetSingleLine(true);
        AndroidTheme.StyleField(address, palette);
        fields.AddView(address);
        var open = new Button(context) { Text = AndroidStrings.Get("Directory.AdminOpen") };
        var approve = new Button(context) { Text = AndroidStrings.Get("Directory.AdminApprove"), Enabled = servers.Length > 0 };
        var status = new TextView(context);
        status.SetTextIsSelectable(true);
        if (servers.Length == 0) status.Text = AndroidStrings.Get("relay_admin_setup");
        AndroidTheme.AddAction(fields, open, palette, primary: true);
        if (servers.Length > 0) AndroidTheme.AddAction(fields, approve, palette);
        status.SetTextColor(palette.SecondaryText);
        status.SetPadding(0, Dp(8), 0, 0);
        status.Visibility = string.IsNullOrEmpty(status.Text) ? global::Android.Views.ViewStates.Gone : global::Android.Views.ViewStates.Visible;
        status.TextChanged += (_, _) => status.Visibility = string.IsNullOrEmpty(status.Text)
            ? global::Android.Views.ViewStates.Gone : global::Android.Views.ViewStates.Visible;
        fields.AddView(status);
        var scroll = new ScrollView(context);
        scroll.AddView(fields);
        var dialog = builder.SetTitle(AndroidStrings.Get("relay_admin"))!.SetView(scroll)!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!.Create()!;
        adminDialog = dialog;
        var server = servers.FirstOrDefault();
        string Key() => server is null ? "admin:standalone" : "admin:" + ViewerAccess.KeyName(server);
        void ShowAddress() => address.Visibility = custom.Checked || server is null
            ? global::Android.Views.ViewStates.Visible : global::Android.Views.ViewStates.Gone;
        void ResetAddress()
        {
            address.Text = prefs.GetString(Key(), "");
            address.Error = null;
            custom.Checked = server is not null && !string.IsNullOrWhiteSpace(address.Text) &&
                ViewerAccess.AdminPage(address.Text) != ViewerAccess.AdminPage(server.Origin.AbsoluteUri);
            ShowAddress();
        }
        string AdminOrigin() => custom.Checked || server is null ? address.Text ?? "" : server.Origin.AbsoluteUri;
        custom.CheckedChange += (_, _) => ShowAddress();
        ResetAddress();
        choices.ItemSelected += (_, e) =>
        {
            if (server == servers[e.Position]) return;
            server = servers[e.Position];
            ResetAddress();
            status.Text = "";
        };
        void Open(bool approval)
        {
            var page = ViewerAccess.AdminPage(AdminOrigin(), approval);
            if (page is null) { address.Error = AndroidStrings.Get("Directory.InvalidSettings"); return; }
            try
            {
                StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(page.AbsoluteUri)));
                prefs.Edit()!.PutString(Key(), page.GetLeftPart(UriPartial.Authority))!.Apply();
            }
            catch (ActivityNotFoundException) { status.Text = AndroidStrings.Get("Directory.Unavailable"); }
        }
        open.Click += (_, _) => Open(false);
        CancellationTokenSource? pending = null;
        approve.Click += async (_, _) =>
        {
            if (server is not { } selected || pending is not null) return;
            if (ViewerAccess.AdminPage(AdminOrigin()) is null)
            { address.Error = AndroidStrings.Get("Directory.InvalidSettings"); return; }
            using var cancellation = new CancellationTokenSource();
            pending = cancellation;
            choices.Enabled = custom.Enabled = address.Enabled = open.Enabled = approve.Enabled = false;
            status.Text = AndroidStrings.Get("Directory.CheckingEndpoint");
            try
            {
                using var client = new DeviceDirectoryClient(selected) { OpenViewerKey = () => AndroidDeviceKey.OpenViewer(selected) };
                bool ok = await client.RequestApproval(item =>
                {
                    if (cancellation.IsCancellationRequested) return;
                    status.Text = AndroidStrings.Get("Directory.AdminWaiting") + "\n" + item.Code + "\n" + item.Fingerprint;
                    Open(true);
                }, cancellation.Token);
                if (!cancellation.IsCancellationRequested)
                    status.Text = AndroidStrings.Get(ok ? "relay_admin_done" : "Directory.AdminDenied");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException or
                System.Text.Json.JsonException or FormatException or OperationCanceledException)
            {
                if (!cancellation.IsCancellationRequested) status.Text = AndroidStrings.Get("Directory.Unavailable");
            }
            finally
            {
                pending = null;
                if (!cancellation.IsCancellationRequested) choices.Enabled = custom.Enabled = address.Enabled = open.Enabled = approve.Enabled = true;
            }
        };
        dialog.DismissEvent += (_, _) => { pending?.Cancel(); adminDialog = null; };
        dialog.Show();
    }

    protected override void OnDestroy()
    {
        adminDialog?.Dismiss();
        base.OnDestroy();
    }
}
