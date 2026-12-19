using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace RelaxDesk.Mobile;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class SessionKeepAliveService : Service
{
    const string ChannelId = "relaxdesk_session_keepalive";
    const int NotificationId = 48201;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            EnsureChannel();
            var launch = new Intent(this, typeof(RemoteSessionActivity));
            launch.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            var pending = PendingIntent.GetActivity(this, 0, launch,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            var builder = new Notification.Builder(this, ChannelId)
                .SetContentTitle("RelaxDesk")
                .SetContentText(AndroidStrings.Get("session_keepalive_text"))
                .SetSmallIcon(ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatNotifySync)
                .SetOngoing(true)
                .SetContentIntent(pending);

            var notification = builder.Build();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Java.Lang.Exception)
        {
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                StopForeground(StopForegroundFlags.Remove);
            else
#pragma warning disable CA1422
                StopForeground(true);
#pragma warning restore CA1422
        }
        catch (Java.Lang.Exception) { }
        base.OnDestroy();
    }

    void EnsureChannel()
    {
        if (GetSystemService(NotificationService) is not NotificationManager manager) return;
        if (manager.GetNotificationChannel(ChannelId) is not null) return;
        var channel = new NotificationChannel(ChannelId, AndroidStrings.Get("session_keepalive_channel"), NotificationImportance.Low)
        {
            LockscreenVisibility = NotificationVisibility.Private
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        manager.CreateNotificationChannel(channel);
    }

    internal static void Start(Context context)
    {
        try
        {
            using var intent = new Intent(context, typeof(SessionKeepAliveService));
            context.StartForegroundService(intent);
        }
        catch (Java.Lang.Exception) { }
    }

    internal static void Stop(Context context)
    {
        try
        {
            using var intent = new Intent(context, typeof(SessionKeepAliveService));
            context.StopService(intent);
        }
        catch (Java.Lang.Exception) { }
    }
}
