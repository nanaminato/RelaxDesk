using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace RelaxDesk.SharedUI;

/// <summary>
/// Shared Windows 11 Fluent Motion primitives for Viewer and HostShell.
/// Automatically respects Windows "Animation effects" accessibility setting
/// and skips motion when verification/smoke mode suppresses animations.
/// </summary>
internal static class FluentMotion
{
    public static bool SuppressAnimations { get; set; }

    public static bool IsEnabled => !SuppressAnimations && SystemParameters.ClientAreaAnimation;

    public static readonly Duration Fast = new(TimeSpan.FromMilliseconds(120));
    public static readonly Duration Normal = new(TimeSpan.FromMilliseconds(180));
    public static readonly Duration Slow = new(TimeSpan.FromMilliseconds(240));

    public static readonly IEasingFunction Decelerate = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction Entrance = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction Accelerate = Freeze(new CubicEase { EasingMode = EasingMode.EaseIn });

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    /// <summary>
    /// Win11 NavigationView / page entrance: decelerated upward slide + fade in.
    /// </summary>
    public static void PlayEntrance(UIElement element, double offsetY = 16, int durationMs = 210)
    {
        if (!IsEnabled)
        {
            ClearMotionState(element);
            return;
        }

        var transform = EnsureTranslateTransform(element);
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));

        element.BeginAnimation(UIElement.OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);

        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(Math.Min(durationMs, 170))))
        {
            EasingFunction = Decelerate
        };
        var slide = new DoubleAnimation(offsetY, 0, duration)
        {
            EasingFunction = Entrance
        };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>
    /// Win11 floating card / toast slide-in from below or above.
    /// </summary>
    public static void PlaySlideIn(UIElement element, double offsetY = 14, int durationMs = 180)
    {
        if (!IsEnabled)
        {
            ClearMotionState(element);
            return;
        }

        var transform = EnsureTranslateTransform(element);
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));

        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = Decelerate };
        var slide = new DoubleAnimation(offsetY, 0, duration) { EasingFunction = Decelerate };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>
    /// Win11 dismiss slide-out + fade-out. Invokes onCompleted immediately when motion is disabled.
    /// </summary>
    public static void PlaySlideOut(UIElement element, double offsetY = 10, int durationMs = 140, Action? onCompleted = null)
    {
        if (!IsEnabled)
        {
            onCompleted?.Invoke();
            return;
        }

        var transform = EnsureTranslateTransform(element);
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));

        var fade = new DoubleAnimation(element.Opacity, 0, duration) { EasingFunction = Accelerate };
        var slide = new DoubleAnimation(transform.Y, offsetY, duration) { EasingFunction = Accelerate };
        if (onCompleted is not null)
        {
            fade.Completed += (_, _) => onCompleted();
        }

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>
    /// Win11 dialog / overlay pop-in: subtle scale 0.95 -> 1.0 + fade in.
    /// </summary>
    public static void PlayPopIn(UIElement element, double fromScale = 0.95, int durationMs = 170)
    {
        if (!IsEnabled)
        {
            ClearMotionState(element);
            return;
        }

        var scale = EnsureCenteredScaleTransform(element);
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));

        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = Decelerate };
        var scaleX = new DoubleAnimation(fromScale, 1.0, duration) { EasingFunction = Decelerate };
        var scaleY = new DoubleAnimation(fromScale, 1.0, duration) { EasingFunction = Decelerate };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    /// <summary>
    /// Subtle fade-out + slight scale-down for dismissing overlays.
    /// </summary>
    public static void PlayPopOut(UIElement element, double toScale = 0.97, int durationMs = 130, Action? onCompleted = null)
    {
        if (!IsEnabled)
        {
            onCompleted?.Invoke();
            return;
        }

        var scale = EnsureCenteredScaleTransform(element);
        var duration = new Duration(TimeSpan.FromMilliseconds(durationMs));

        var fade = new DoubleAnimation(element.Opacity, 0, duration) { EasingFunction = Accelerate };
        var scaleX = new DoubleAnimation(scale.ScaleX, toScale, duration) { EasingFunction = Accelerate };
        var scaleY = new DoubleAnimation(scale.ScaleY, toScale, duration) { EasingFunction = Accelerate };
        if (onCompleted is not null)
        {
            fade.Completed += (_, _) => onCompleted();
        }

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    /// <summary>
    /// Smoothly interpolates a ProgressBar's value without jumpy polling steps.
    /// </summary>
    public static void AnimateProgress(ProgressBar bar, double targetValue, int durationMs = 150)
    {
        double clamped = Math.Clamp(targetValue, bar.Minimum, bar.Maximum);
        if (!IsEnabled || bar.IsIndeterminate || Math.Abs(bar.Value - clamped) < 0.05 || clamped < bar.Value)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, null);
            bar.Value = clamped;
            return;
        }

        var anim = new DoubleAnimation(clamped, new Duration(TimeSpan.FromMilliseconds(durationMs)))
        {
            EasingFunction = Decelerate
        };
        bar.BeginAnimation(RangeBase.ValueProperty, anim);
    }

    /// <summary>
    /// Attaches a subtle Win11 pop-in entrance to a modal dialog's content on load.
    /// </summary>
    public static void AttachDialogEntrance(Window dialog)
    {
        dialog.Loaded += (_, _) =>
        {
            if (dialog.Content is UIElement content)
                PlayPopIn(content, fromScale: 0.96, durationMs: 160);
        };
    }

    /// <summary>
    /// Starts or stops a gentle Win11 breathing pulse on a circular status halo.
    /// </summary>
    public static void SetStatusPulse(UIElement halo, bool active)
    {
        var scale = EnsureCenteredScaleTransform(halo);
        if (!active || !IsEnabled)
        {
            halo.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            halo.Opacity = 1.0;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            return;
        }

        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(1400));

        var pulseX = new DoubleAnimation(0.95, 1.14, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        var pulseY = new DoubleAnimation(0.95, 1.14, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        var pulseOpacity = new DoubleAnimation(0.95, 0.45, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulseY);
        halo.BeginAnimation(UIElement.OpacityProperty, pulseOpacity);
    }

    /// <summary>
    /// Creates a lightweight Win11 Fluent spinning ProgressRing that only animates while visible.
    /// </summary>
    public static FrameworkElement CreateProgressRing(double size = 16, double strokeThickness = 2)
    {
        double radius = (size - strokeThickness) / 2.0;
        double center = size / 2.0;

        var track = new Ellipse
        {
            Width = size,
            Height = size,
            StrokeThickness = strokeThickness,
            Opacity = 0.18
        };
        track.SetResourceReference(Shape.StrokeProperty, "ControlText");

        var startPoint = new Point(center, strokeThickness / 2.0);
        var endPoint = new Point(size - strokeThickness / 2.0, center);
        var arcSegment = new ArcSegment(endPoint, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true);
        var figure = new PathFigure { StartPoint = startPoint, Segments = { arcSegment } };
        var geometry = new PathGeometry { Figures = { figure } };

        var rotate = new RotateTransform(0, center, center);
        var arc = new Path
        {
            Data = geometry,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = rotate
        };
        arc.SetResourceReference(Shape.StrokeProperty, "ControlAccent");

        var host = new Grid
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { track, arc }
        };

        void UpdateSpin()
        {
            if (host.IsVisible && IsEnabled)
            {
                var spin = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            else
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                rotate.Angle = 0;
            }
        }

        host.IsVisibleChanged += (_, _) => UpdateSpin();
        host.Loaded += (_, _) => UpdateSpin();
        host.Unloaded += (_, _) => rotate.BeginAnimation(RotateTransform.AngleProperty, null);

        return host;
    }

    public static readonly DependencyProperty TrackIndeterminateProgressProperty =
        DependencyProperty.RegisterAttached(
            "TrackIndeterminateProgress",
            typeof(bool),
            typeof(FluentMotion),
            new PropertyMetadata(false, OnTrackIndeterminateProgressChanged));

    public static bool GetTrackIndeterminateProgress(DependencyObject element) =>
        (bool)element.GetValue(TrackIndeterminateProgressProperty);

    public static void SetTrackIndeterminateProgress(DependencyObject element, bool value) =>
        element.SetValue(TrackIndeterminateProgressProperty, value);

    private static void OnTrackIndeterminateProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel host) return;
        if ((bool)e.NewValue)
        {
            host.IsVisibleChanged += OnIndeterminateHostChanged;
            host.SizeChanged += OnIndeterminateHostSizeChanged;
            host.Loaded += OnIndeterminateHostLoaded;
            host.Unloaded += OnIndeterminateHostUnloaded;
            UpdateIndeterminateHost(host);
        }
        else
        {
            host.IsVisibleChanged -= OnIndeterminateHostChanged;
            host.SizeChanged -= OnIndeterminateHostSizeChanged;
            host.Loaded -= OnIndeterminateHostLoaded;
            host.Unloaded -= OnIndeterminateHostUnloaded;
            StopIndeterminateHost(host);
        }
    }

    private static void OnIndeterminateHostChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Panel host) UpdateIndeterminateHost(host);
    }

    private static void OnIndeterminateHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Panel host) UpdateIndeterminateHost(host);
    }

    private static void OnIndeterminateHostLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Panel host) UpdateIndeterminateHost(host);
    }

    private static void OnIndeterminateHostUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Panel host) StopIndeterminateHost(host);
    }

    private static void StopIndeterminateHost(Panel host)
    {
        if (host.Children.Count == 0 || host.Children[0] is not FrameworkElement bar) return;
        if (bar.RenderTransform is TranslateTransform translate && !translate.IsFrozen)
            translate.BeginAnimation(TranslateTransform.XProperty, null);
    }

    private static void UpdateIndeterminateHost(Panel host)
    {
        if (host.Children.Count == 0 || host.Children[0] is not FrameworkElement bar) return;
        var translate = EnsureTranslateTransform(bar);
        double trackWidth = host.ActualWidth;
        if (!host.IsVisible || trackWidth <= 0)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            return;
        }

        double barWidth = Math.Clamp(trackWidth * 0.35, 36, 120);
        bar.Width = barWidth;

        if (!IsEnabled)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = Math.Max(0, (trackWidth - barWidth) * 0.5);
            return;
        }

        double startX = -barWidth;
        double endX = trackWidth + 8;
        var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(startX, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(endX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1250)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(startX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1450))));
        translate.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    public static void ClearMotionState(UIElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;
        if (element.RenderTransform is TranslateTransform t)
        {
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.BeginAnimation(TranslateTransform.XProperty, null);
            t.X = 0;
            t.Y = 0;
        }
        else if (element.RenderTransform is ScaleTransform s)
        {
            s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            s.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            s.ScaleX = 1.0;
            s.ScaleY = 1.0;
        }
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            return existing;
        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }

    private static ScaleTransform EnsureCenteredScaleTransform(UIElement element)
    {
        if (element is FrameworkElement fe)
            fe.RenderTransformOrigin = new Point(0.5, 0.5);
        if (element.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            return existing;
        var created = new ScaleTransform(1.0, 1.0);
        element.RenderTransform = created;
        return created;
    }
}
