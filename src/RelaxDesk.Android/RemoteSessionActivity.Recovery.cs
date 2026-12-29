using Android.Graphics;
using Android.Views;
using Android.Widget;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    ImageView frozenVideo = null!;
    ImageView connectBackdrop = null!;
    View connectBackdropScrim = null!;
    Bitmap? frozenBitmap;
    Bitmap? connectBackdropBitmap;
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
            if (source.SignInGrant.HasValue || source.SupportsSecureAttention || !ReferenceEquals(source, session) || !foreground || IsFinishing || IsDestroyed ||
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
                        frozenVideo.SetImageDrawable(null);
                        frozenBitmap?.Dispose();
                        frozenBitmap = bitmap;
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

    /// <summary>
    /// Captures a compact thumbnail from the active remote desktop Surface and saves it
    /// asynchronously for the home screen PC card and blurred connection backdrop.
    /// </summary>
    void CaptureDesktopThumbnail(RemoteDesktopSession source, bool manual = false)
    {
        var targetId = deviceId;
        var mode = DeviceThumbnailStore.GetMode(this);
        if (targetId == Guid.Empty || mode == ThumbnailSourceMode.Off) return;
        if (!manual && mode != ThumbnailSourceMode.Automatic) return;
        if (source.SignInGrant.HasValue || source.SupportsSecureAttention || !ReferenceEquals(source, session) || !source.HasPresentedFrame || IsDestroyed ||
            activeSurface is not { IsValid: true } || videoSurface.Width <= 0 || videoSurface.Height <= 0)
            return;

        double scale = Math.Min(1d, Math.Min(480d / videoSurface.Width, 270d / videoSurface.Height));
        int width = Math.Max(1, (int)Math.Round(videoSurface.Width * scale));
        int height = Math.Max(1, (int)Math.Round(videoSurface.Height * scale));
        var appContext = ApplicationContext;
        if (appContext is null) return;

        Bitmap? bitmap = null;
        try
        {
            bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
            PixelCopy.Request(videoSurface, bitmap, new FrameCopy(result =>
            {
                if (result == 0)
                {
                    var captured = bitmap;
                    _ = Task.Run(() =>
                    {
                        try { DeviceThumbnailStore.Save(appContext, targetId, captured); }
                        finally { captured.Dispose(); }
                    });
                    if (manual && !IsFinishing && !IsDestroyed)
                        Toast.MakeText(this, AndroidStrings.Get("session_thumbnail_captured"), ToastLength.Short)?.Show();
                }
                else
                {
                    bitmap.Dispose();
                }
            }), uiHandler!);
        }
        catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException or Java.Lang.OutOfMemoryError)
        {
            bitmap?.Dispose();
        }
    }

    void ApplyConnectBackdrop()
    {
        connectBackdrop.SetImageDrawable(null);
        connectBackdropBitmap?.Dispose();
        connectBackdropBitmap = null;

        var raw = deviceId != Guid.Empty ? DeviceThumbnailStore.Load(this, deviceId) : null;
        if (raw is null)
        {
            connectBackdrop.Visibility = ViewStates.Gone;
            connectBackdropScrim.Visibility = ViewStates.Gone;
            UpdateReconnectScrim();
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            connectBackdropBitmap = raw;
            connectBackdrop.SetImageBitmap(raw);
            connectBackdrop.SetRenderEffect(RenderEffect.CreateBlurEffect(28f, 28f, Shader.TileMode.Clamp!));
        }
        else
        {
            // Soft downscale blur fallback for Android 10-11 (API 29-30).
            int smallW = Math.Max(1, raw.Width / 8);
            int smallH = Math.Max(1, raw.Height / 8);
            using var tiny = Bitmap.CreateScaledBitmap(raw, smallW, smallH, filter: true);
            connectBackdropBitmap = tiny is not null
                ? Bitmap.CreateScaledBitmap(tiny, raw.Width, raw.Height, filter: true)
                : raw;
            if (!ReferenceEquals(connectBackdropBitmap, raw)) raw.Dispose();
            connectBackdrop.SetImageBitmap(connectBackdropBitmap);
        }

        connectBackdrop.ScaleX = 1.08f;
        connectBackdrop.ScaleY = 1.08f;
        connectBackdrop.Alpha = 0.48f;
        connectBackdrop.Visibility = ViewStates.Visible;
        connectBackdropScrim.Visibility = ViewStates.Visible;
        UpdateReconnectScrim();
    }

    void UpdateReconnectScrim()
    {
        var palette = AndroidTheme.GetPalette(this);
        bool liveFrozen = reconnecting && frozenVideo.Visibility == ViewStates.Visible;
        if (liveFrozen)
        {
            connectBackdrop.Visibility = ViewStates.Gone;
            connectBackdropScrim.Visibility = ViewStates.Gone;
            connectOverlay.SetBackgroundColor(Color.Argb(140, 0, 0, 0));
            return;
        }

        if (connectBackdropBitmap is not null)
        {
            connectBackdrop.Visibility = ViewStates.Visible;
            connectBackdropScrim.Visibility = ViewStates.Visible;
            connectOverlay.SetBackgroundColor(palette.PageBackground);
            var bg = palette.PageBackground;
            connectBackdropScrim.SetBackgroundColor(Color.Argb(palette.IsLight ? 150 : 165, bg.R, bg.G, bg.B));
        }
        else
        {
            connectBackdrop.Visibility = ViewStates.Gone;
            connectBackdropScrim.Visibility = ViewStates.Gone;
            connectOverlay.SetBackgroundColor(palette.OverlayScrim);
        }
    }

    void ClearFrozenVideo()
    {
        freezeGeneration++;
        frozenVideo.Visibility = ViewStates.Gone;
        frozenVideo.SetImageDrawable(null);
        frozenBitmap?.Dispose();
        frozenBitmap = null;
        UpdateReconnectScrim();
    }
}
