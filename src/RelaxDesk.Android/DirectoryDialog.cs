using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Text;
using Android.Widget;
using RelaxDesk.Core;

namespace RelaxDesk.Mobile;

public sealed partial class MainActivity
{
    const string DirectoryPrefs = "relaxdesk_device_directory_v1";
    AlertDialog? directoryDialog;

    void ShowDirectoryDialog()
    {
        if (directoryDialog is not null) return;
        using var prefs = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!;
        var current = DeviceDirectorySettings.Parse(prefs.GetString("origin", "") ?? "", prefs.GetString("server_id", "") ?? "");
        var builder = AndroidTheme.CreateDialogBuilder(this);
        var context = builder.Context!;
        var palette = AndroidTheme.GetPalette(this);
        var fields = new LinearLayout(context) { Orientation = global::Android.Widget.Orientation.Vertical };
        fields.SetPadding(Dp(20), 0, Dp(20), Dp(12));
        var enabled = new CheckBox(context) { Text = AndroidStrings.Get("Directory.UseServer"), Checked = current is not null };
        enabled.SetTextColor(palette.PrimaryText);
        fields.AddView(enabled);
        var origin = AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.Origin"),
            current?.Origin.AbsoluteUri ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var serverId = AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.ServerId"), current?.ServerId.ToString("D") ?? "");
        var stunHost = AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.StunHost"),
            prefs.GetString("stun_host", "") ?? "", InputTypes.ClassText | InputTypes.TextVariationUri);
        var deviceId = AddDialogField(context, fields, palette, AndroidStrings.Get("Directory.DeviceId"), "", InputTypes.ClassNumber);
        deviceId.SetFilters([new InputFilterLengthFilter(9)]);
        var lookup = new Button(context) { Text = AndroidStrings.Get("Directory.Lookup") };
        var connect = new Button(context) { Text = AndroidStrings.Get("Directory.ConnectRelay") };
        var feedback = new TextView(context);
        feedback.SetTextColor(palette.PrimaryText);
        feedback.SetTextIsSelectable(true);
        fields.AddView(lookup);
        fields.AddView(feedback);
        fields.AddView(connect);
        var scroll = new ScrollView(context);
        scroll.AddView(fields);
        var dialog = builder.SetTitle(AndroidStrings.Get("Directory.Title"))!
            .SetView(scroll)!.SetPositiveButton(AndroidStrings.Get("Directory.Save"), (_, _) => { })!
            .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => { })!.Create()!;
        directoryDialog = dialog;
        CancellationTokenSource? search = null;
        Button? save = null;
        DeviceRelayTarget? target = null;

        DeviceDirectorySettings? Read() => DeviceDirectorySettings.Parse(origin.Text ?? "", serverId.Text ?? "");
        void Refresh()
        {
            bool idle = search is null;
            enabled.Enabled = idle;
            origin.Enabled = serverId.Enabled = stunHost.Enabled = deviceId.Enabled = lookup.Enabled = idle && enabled.Checked;
            if (save is not null) save.Enabled = idle;
            connect.Enabled = idle && target is not null;
        }
        void Notice(string key) => feedback.Text = AndroidStrings.Get(key);
        string ReadStun() => (stunHost.Text ?? "").Trim();
        static bool ValidStun(string host) => host.Length == 0 || host.Length <= 253 && Uri.CheckHostName(host) != UriHostNameType.Unknown;
        void ResetLookup() { target = null; feedback.Text = ""; Refresh(); }

        enabled.CheckedChange += (_, _) => ResetLookup();
        origin.TextChanged += (_, _) => ResetLookup();
        serverId.TextChanged += (_, _) => ResetLookup();
        stunHost.TextChanged += (_, _) => ResetLookup();
        deviceId.TextChanged += (_, _) => ResetLookup();
        connect.Click += (_, _) =>
        {
            if (target is not { } route || openingSession) return;
            string stun = ReadStun();
            if (!ValidStun(stun)) { Notice("Directory.InvalidStun"); return; }
            openingSession = true;
            var intent = new Intent(this, typeof(RemoteSessionActivity));
            intent.PutExtra(RemoteSessionActivity.ExtraRelayOrigin, route.Directory.Origin.AbsoluteUri);
            intent.PutExtra(RemoteSessionActivity.ExtraRelayNamespace, route.Directory.ServerId.ToString("D"));
            intent.PutExtra(RemoteSessionActivity.ExtraRelayDevice, route.DeviceId);
            intent.PutExtra(RemoteSessionActivity.ExtraRelayFingerprint, route.HostFingerprint);
            if (stun.Length > 0) intent.PutExtra(RemoteSessionActivity.ExtraStunHost, stun);
            dialog.Dismiss();
            StartActivity(intent);
        };
        lookup.Click += async (_, _) =>
        {
            var settings = Read();
            if (settings is null) { Notice("Directory.InvalidSettings"); return; }
            string id = deviceId.Text ?? "";
            if (!DeviceDirectoryProtocol.IsDeviceId(id)) { Notice("Directory.InvalidId"); return; }
            using var cancellation = new CancellationTokenSource();
            search = cancellation;
            target = null;
            Notice("Directory.Searching");
            Refresh();
            try
            {
                using var client = new DeviceDirectoryClient(settings.Origin, settings.ServerId);
                var entry = await client.Lookup(id, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                Notice(entry is null ? "Directory.NotOnline" : "Directory.LookupFound");
                if (entry is not null)
                {
                    target = new(settings, entry.DeviceId, entry.HostFingerprint);
                    feedback.Text += "\n" + entry.HostFingerprint;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AuthenticationException or
                CryptographicException or JsonException or FormatException or OperationCanceledException)
            { if (!cancellation.IsCancellationRequested) Notice("Directory.Unavailable"); }
            finally
            {
                search = null;
                if (!cancellation.IsCancellationRequested) Refresh();
            }
        };
        dialog.DismissEvent += (_, _) => { search?.Cancel(); directoryDialog = null; };
        dialog.Show();
        save = dialog.GetButton((int)DialogButtonType.Positive)!;
        save.Click += (_, _) =>
        {
            var settings = enabled.Checked ? Read() : null;
            if (enabled.Checked && settings is null) { Notice("Directory.InvalidSettings"); return; }
            string stun = ReadStun();
            if (enabled.Checked && !ValidStun(stun)) { Notice("Directory.InvalidStun"); return; }
            using var local = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!;
            using var edit = local.Edit()!;
            edit.PutString("origin", settings?.Origin.AbsoluteUri);
            edit.PutString("server_id", settings?.ServerId.ToString("D"));
            edit.PutString("stun_host", settings is null || stun.Length == 0 ? null : stun);
            if (!edit.Commit()) { Notice("Directory.SaveFailed"); return; }
            dialog.Dismiss();
        };
        Refresh();
    }

    protected override void OnDestroy()
    {
        directoryDialog?.Dismiss();
        base.OnDestroy();
    }
}
