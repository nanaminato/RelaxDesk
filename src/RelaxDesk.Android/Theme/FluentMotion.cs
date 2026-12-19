using Android.Animation;
using Android.Content;
using Android.Provider;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;

namespace RelaxDesk.Mobile;

/// <summary>
/// Fluent-style motion helpers for RelaxDesk Android screens, bottom sheets,
/// overlays, and file transfer progress indicators.
/// Automatically respects Android's system animator duration scale.
/// </summary>
internal static class FluentMotion
{
    public const long FastMs = 140;
    public const long NormalMs = 200;
    public const long SheetMs = 220;

    static readonly ITimeInterpolator Decelerate = new DecelerateInterpolator(2.1f);
    static readonly ITimeInterpolator Accelerate = new AccelerateInterpolator(1.7f);

    public static bool IsEnabled(Context? context)
    {
        if (context?.ContentResolver is not { } resolver) return true;
        try
        {
            return Settings.Global.GetFloat(resolver, Settings.Global.AnimatorDurationScale, 1f) > 0f;
        }
        catch
        {
            return true;
        }
    }

    static float Dp(View view, float dp) =>
        dp * (view.Resources?.DisplayMetrics?.Density ?? 1f);

    public static void AnimateSheetIn(View sheetBody)
    {
        sheetBody.Animate()?.Cancel();
        if (!IsEnabled(sheetBody.Context))
        {
            sheetBody.Alpha = 1f;
            sheetBody.TranslationY = 0f;
            return;
        }

        sheetBody.Alpha = 0f;
        sheetBody.TranslationY = Dp(sheetBody, 32f);
        sheetBody.Animate()
            ?.Alpha(1f)
            ?.TranslationY(0f)
            ?.SetDuration(SheetMs)
            ?.SetInterpolator(Decelerate)
            ?.Start();
    }

    public static void AnimateEntrance(View view, float offsetDp = 12f, long durationMs = NormalMs)
    {
        view.Animate()?.Cancel();
        view.Visibility = ViewStates.Visible;
        if (!IsEnabled(view.Context))
        {
            view.Alpha = 1f;
            view.TranslationY = 0f;
            return;
        }

        view.Alpha = 0f;
        view.TranslationY = Dp(view, offsetDp);
        view.Animate()
            ?.Alpha(1f)
            ?.TranslationY(0f)
            ?.SetDuration(durationMs)
            ?.SetInterpolator(Decelerate)
            ?.Start();
    }

    public static void AnimateOverlayIn(View overlay, View card)
    {
        overlay.Animate()?.Cancel();
        card.Animate()?.Cancel();
        overlay.Visibility = ViewStates.Visible;
        if (!IsEnabled(overlay.Context))
        {
            overlay.Alpha = 1f;
            card.Alpha = 1f;
            card.ScaleX = 1f;
            card.ScaleY = 1f;
            card.TranslationY = 0f;
            return;
        }

        overlay.Alpha = 0f;
        overlay.Animate()
            ?.Alpha(1f)
            ?.SetDuration(FastMs)
            ?.SetInterpolator(Decelerate)
            ?.Start();

        card.Alpha = 0f;
        card.ScaleX = 0.96f;
        card.ScaleY = 0.96f;
        card.TranslationY = Dp(card, 14f);
        card.Animate()
            ?.Alpha(1f)
            ?.ScaleX(1f)
            ?.ScaleY(1f)
            ?.TranslationY(0f)
            ?.SetDuration(NormalMs)
            ?.SetInterpolator(Decelerate)
            ?.Start();
    }

    public static void AnimateOverlayOut(View overlay, Action? onHidden = null)
    {
        overlay.Animate()?.Cancel();
        if (overlay.Visibility != ViewStates.Visible)
        {
            overlay.Visibility = ViewStates.Gone;
            onHidden?.Invoke();
            return;
        }
        if (!IsEnabled(overlay.Context))
        {
            overlay.Alpha = 1f;
            overlay.Visibility = ViewStates.Gone;
            onHidden?.Invoke();
            return;
        }

        overlay.Animate()
            ?.Alpha(0f)
            ?.SetDuration(FastMs)
            ?.SetInterpolator(Accelerate)
            ?.WithEndAction(new Java.Lang.Runnable(() =>
            {
                overlay.Visibility = ViewStates.Gone;
                overlay.Alpha = 1f;
                onHidden?.Invoke();
            }))
            ?.Start();
    }

    public static void AnimateFadeIn(View view, long durationMs = FastMs)
    {
        view.Animate()?.Cancel();
        view.Visibility = ViewStates.Visible;
        if (!IsEnabled(view.Context))
        {
            view.Alpha = 1f;
            return;
        }

        view.Alpha = 0f;
        view.Animate()
            ?.Alpha(1f)
            ?.SetDuration(durationMs)
            ?.SetInterpolator(Decelerate)
            ?.Start();
    }

    public static void AnimateFadeOut(View view, long durationMs = FastMs, Action? onEnd = null)
    {
        view.Animate()?.Cancel();
        if (view.Visibility != ViewStates.Visible || !IsEnabled(view.Context))
        {
            view.Visibility = ViewStates.Gone;
            view.Alpha = 1f;
            onEnd?.Invoke();
            return;
        }

        view.Animate()
            ?.Alpha(0f)
            ?.SetDuration(durationMs)
            ?.SetInterpolator(Accelerate)
            ?.WithEndAction(new Java.Lang.Runnable(() =>
            {
                view.Visibility = ViewStates.Gone;
                view.Alpha = 1f;
                onEnd?.Invoke();
            }))
            ?.Start();
    }

    public static void AnimateProgress(ProgressBar bar, int target)
    {
        int clamped = Math.Clamp(target, 0, bar.Max);
        if (!IsEnabled(bar.Context) || bar.Indeterminate || clamped < bar.Progress || Math.Abs(clamped - bar.Progress) < 2)
        {
            bar.Progress = clamped;
            return;
        }

        var animator = ObjectAnimator.OfInt(bar, "progress", bar.Progress, clamped);
        animator?.SetDuration(FastMs);
        animator?.SetInterpolator(Decelerate);
        animator?.Start();
    }
}
