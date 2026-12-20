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
    const int IncomingId = 48202;

    internal static void NotifyIncoming(IncomingOffer[] offers)
    {
        var context = Application.Context;
        if (context.GetSystemService(NotificationService) is not NotificationManager manager) return;
        try
        {
            if (offers.Length == 0) { manager.Cancel(IncomingId); return; }
            var tasks = new Intent(context, typeof(FileTasksActivity));
            tasks.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            var pending = PendingIntent.GetActivity(context, 2, tasks,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var notice = new Notification.Builder(context, ChannelId)
                .SetContentTitle(AndroidStrings.Get("tasks_from_pc"))
                .SetContentText(AndroidStrings.Format("tasks_incoming", offers.Sum(item => item.Count)))
                .SetSmallIcon(context.ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatNotifySync)
                .SetContentIntent(pending)
                .SetTimeoutAfter(Math.Max(1, offers[^1].Expires - System.Environment.TickCount64))
                .SetVisibility(NotificationVisibility.Private)
                .SetAutoCancel(true).Build();
            manager.Notify(IncomingId, notice);
        }
        catch (Java.Lang.Exception) { } // The in-app inbox also works without notification permission.
    }

    RemoteSessionManager? owner;

    public override void OnTimeout(int startId, ForegroundService foregroundServiceType)
    {
        StopSelf();
        owner?.ServiceTimedOut();
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            if (RemoteSessionManager.Current is not { } current ||
                current.SessionId.ToString() != intent?.GetStringExtra("rd_session"))
            {
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            owner = current;
            EnsureChannel();
            var launch = current.Launch;
            launch.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            var pending = PendingIntent.GetActivity(this, 0, launch,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            var builder = new Notification.Builder(this, ChannelId)
                .SetContentTitle("RelaxDesk")
                .SetContentText(AndroidStrings.Get("session_keepalive_text"))
                .SetSmallIcon(ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatNotifySync)
                .SetOngoing(true)
                .SetContentIntent(pending);

            var tasks = PendingIntent.GetActivity(this, 1, new Intent(this, typeof(FileTasksActivity)),
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            builder.AddAction(new Notification.Action.Builder(null, AndroidStrings.Get("tasks_title"), tasks).Build());
            var notification = builder.Build();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Java.Lang.Exception)
        {
            StopSelf();
            owner?.ServiceFailed();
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
        if (owner == RemoteSessionManager.Current) owner?.Stop();
        owner = null;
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

    internal static bool Start(Context context, Guid sessionId)
    {
        try
        {
            using var intent = new Intent(context, typeof(SessionKeepAliveService));
            intent.PutExtra("rd_session", sessionId.ToString());
            return context.StartForegroundService(intent) is not null;
        }
        catch (Java.Lang.Exception) { return false; }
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
