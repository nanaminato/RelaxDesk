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
        string? storedPin = prefs.GetString("certificate_sha256", null);
        if (current is not null && DeviceDirectoryProtocol.IsHash(storedPin))
            current = current with { CertificateSha256 = storedPin };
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

        DeviceDirectorySettings? Read()
        {
            var settings = DeviceDirectorySettings.Parse(origin.Text ?? "", serverId.Text ?? "");
            return settings is not null && current?.Origin == settings.Origin && current.ServerId == settings.ServerId
                ? current : settings;
        }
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
        bool SaveSettings(DeviceDirectorySettings? settings, string stun)
        {
            using var local = GetSharedPreferences(DirectoryPrefs, FileCreationMode.Private)!;
            using var edit = local.Edit()!;
            edit.PutString("origin", settings?.Origin.AbsoluteUri);
            edit.PutString("server_id", settings?.ServerId.ToString("D"));
            edit.PutString("certificate_sha256", settings?.CertificateSha256);
            edit.PutString("stun_host", settings is null || stun.Length == 0 ? null : stun);
            if (!edit.Commit()) { Notice("Directory.SaveFailed"); return false; }
            current = settings;
            return true;
        }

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
            if (route.Directory.CertificateSha256 is { } directoryPin)
                intent.PutExtra(RemoteSessionActivity.ExtraRelayDirectoryFingerprint, directoryPin);
            if (stun.Length > 0) intent.PutExtra(RemoteSessionActivity.ExtraStunHost, stun);
            dialog.Dismiss();
            StartActivity(intent);
        };
        lookup.Click += async (_, _) =>
        {
            if (search is not null) return;
            var settings = Read();
            if (settings is null) { Notice("Directory.InvalidSettings"); return; }
            string id = deviceId.Text ?? "";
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
                var certificate = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (certificate is not null)
                {
                    if (!await ConfirmDirectoryCertificate(settings, certificate, cancellation.Token))
                    {
                        Notice("Directory.CertificateDeclined");
                        return;
                    }
                    settings = settings with { CertificateSha256 = certificate.Sha256 };
                    var replacement = await DeviceDirectoryClient.VerifyEndpoint(settings, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (replacement is not null) { Notice("Directory.Unavailable"); return; }
                    if (!SaveSettings(settings, stun)) return;
                }
                Notice("Directory.Searching");
                using var client = new DeviceDirectoryClient(settings);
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
            if (SaveSettings(settings, stun)) dialog.Dismiss();
        };
        Refresh();
    }

    async Task<bool> ConfirmDirectoryCertificate(DeviceDirectorySettings settings, DirectoryCertificate certificate,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var prompt = AndroidTheme.CreateDialogBuilder(this)
            .SetTitle(AndroidStrings.Get("Directory.CertificateTitle"))!
            .SetMessage(AndroidStrings.Format("Directory.CertificatePrompt", settings.Origin.AbsoluteUri,
                certificate.Sha256, certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")))!
            .SetPositiveButton(AndroidStrings.Get("Directory.TrustCertificate"), (_, _) => decision.TrySetResult(true))!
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
