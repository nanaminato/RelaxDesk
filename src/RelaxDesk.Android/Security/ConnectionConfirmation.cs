using Android.App;

namespace RelaxDesk.Mobile;

internal static class ConnectionConfirmation
{
    internal static Task<bool> VerifyHost(Activity activity, string fingerprint, CancellationToken ct) =>
        Show(activity, AndroidStrings.Get("cert_title"), $"{AndroidStrings.Get("cert_msg")}\n\n{fingerprint}",
            AndroidStrings.Get("cert_trust"), ct);

    internal static async Task<bool> Show(Activity activity, string title, string message, string accept, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AlertDialog? dialog = null;
        using var registration = ct.Register(() =>
        {
            completion.TrySetCanceled(ct);
            activity.RunOnUiThread(() => dialog?.Dismiss());
        });
        activity.RunOnUiThread(() =>
        {
            if (ct.IsCancellationRequested || activity.IsDestroyed || activity.IsFinishing)
            {
                completion.TrySetResult(false);
                return;
            }
            dialog = AndroidTheme.CreateDialogBuilder(activity)
                .SetTitle(title)!
                .SetMessage(message)!
                .SetPositiveButton(accept, (_, _) => completion.TrySetResult(true))!
                .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => completion.TrySetResult(false))!
                .Create()!;
            dialog.DismissEvent += (_, _) => completion.TrySetResult(false);
            dialog.Show();
        });
        return await completion.Task;
    }
}
