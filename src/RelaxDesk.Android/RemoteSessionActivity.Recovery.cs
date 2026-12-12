using Android.Graphics;
using Android.Views;
using Android.Widget;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    ImageView frozenVideo = null!;
    int freezeGeneration;
    bool reconnecting;

    sealed class FrameCopy(Action<int> completed) : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
    {
        public void OnPixelCopyFinished(int result) => completed(result);
    }

    // Only copy the video Surface, never local dialogs. A late copy cannot
    // replace a new session's first frame or reappear after backgrounding.
    Task FreezeVideoAsync(RemoteDesktopSession source)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (!ReferenceEquals(source, session) || !foreground || IsFinishing || IsDestroyed ||
                activeSurface is not { IsValid: true } || videoSurface.Width <= 0 || videoSurface.Height <= 0)
            {
                done.TrySetResult();
                return;
            }
            int generation = ++freezeGeneration;
            double scale = Math.Min(1, 1920d / Math.Max(videoSurface.Width, videoSurface.Height));
            Bitmap? bitmap = null;
            try
            {
                bitmap = Bitmap.CreateBitmap(Math.Max(1, (int)(videoSurface.Width * scale)),
                    Math.Max(1, (int)(videoSurface.Height * scale)), Bitmap.Config.Argb8888!);
                PixelCopy.Request(videoSurface, bitmap, new FrameCopy(result =>
                {
                    if (result == 0 && generation == freezeGeneration && foreground && !IsFinishing && !IsDestroyed)
                    {
                        frozenVideo.LayoutParameters = videoSurface.LayoutParameters;
                        frozenVideo.SetImageBitmap(bitmap);
                        if (DiagnosticLogPreference.Enabled)
                            global::Android.Util.Log.Info("RelaxDesk", "weak_network snapshot=ready");
                        frozenVideo.Visibility = ViewStates.Visible;
                        UpdateReconnectScrim();
                    }
                    else bitmap.Dispose();
                    done.TrySetResult();
                }), uiHandler!);
            }
            catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException or Java.Lang.OutOfMemoryError)
            {
                bitmap?.Dispose();
                done.TrySetResult();
            }
        });
        return done.Task;
    }

    void UpdateReconnectScrim() => connectOverlay.SetBackgroundColor(
        reconnecting && frozenVideo.Visibility == ViewStates.Visible
            ? Color.Argb(140, 0, 0, 0) : AndroidTheme.GetPalette(this).OverlayScrim);

    void ClearFrozenVideo()
    {
        freezeGeneration++;
        frozenVideo.Visibility = ViewStates.Gone;
        frozenVideo.SetImageDrawable(null);
        UpdateReconnectScrim();
    }
}
