using Avalonia.Threading;
using Avalonia.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Session;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly MenuFlyout _qualityMenu = new();
    private readonly Button _qualityButton = new() { Content = Strings.Get("Desktop.Quality") };
    private Action? _refreshQuality;
    private Action<ViewerPreferences, VideoSettings>? _changeQuality;

    private readonly DispatcherTimer _resizeQuality = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _followWindow;
    private int? _windowHeight;
    private Func<int?>? _preferredHeight;

    private void ScheduleWindowQuality()
    {
        if (!_followWindow) return;
        _resizeQuality.Stop();
        _resizeQuality.Start();
    }

    internal static int? WindowQualityHeight(int width, int height, int frameWidth, int frameHeight)
    {
        double fit = frameWidth > 0 && frameHeight > 0 ? Math.Min(height, (double)width * frameHeight / frameWidth) : height;
        return fit switch { <= 720 => 720, <= 1080 => 1080, <= 1440 => 1440, <= 2160 => 2160, _ => null };
    }

    private int? LimitHeight(int? preferred) => _followWindow && _windowHeight is int limit
        ? Math.Min(preferred ?? limit, limit) : preferred;

    private void ApplyWindowQuality()
    {
        if (_current is not { } attempt || _preferredHeight is null || attempt.Token.IsCancellationRequested)
        {
            _resizeQuality.Stop();
            return;
        }
        if (_followWindow)
        {
            var (width, height) = attempt.PresentationSize;
            if (WindowState == WindowState.Minimized || width <= 0 || height <= 0)
            {
                _resizeQuality.Stop();
                return;
            }
            _windowHeight = WindowQualityHeight(width, height, attempt.FrameWidth, attempt.FrameHeight);
        }
        if (attempt.RequestWindowHeight(LimitHeight(_preferredHeight()))) _resizeQuality.Stop();
    }

    private Button BuildQualityMenu()
    {
        _video.SizeChanged += (_, _) => ScheduleWindowQuality();
        ScalingChanged += (_, _) => ScheduleWindowQuality();
        _resizeQuality.Tick += (_, _) => ApplyWindowQuality();
        _qualityButton.Flyout = _qualityMenu;
        _sessionMenu.Opening += (_, _) => _refreshQuality?.Invoke();
        _qualityMenu.Opening += (_, _) => _refreshQuality?.Invoke();
        return _qualityButton;
    }

    private static bool RequiresReconnect(ViewerPreferences next, ViewerPreferences initial) =>
        DesktopVideoOptions.Profile(next) != DesktopVideoOptions.Profile(initial) ||
        next.Gpu != initial.Gpu || next.DecodeMode != initial.DecodeMode ||
        next.VerticalSync != initial.VerticalSync || next.ScalingFilter != initial.ScalingFilter ||
        VideoExperiencePresets.PictureMode(next) != VideoExperiencePresets.PictureMode(initial);

    private void RefreshQuality(DesktopAttempt attempt, ViewerPreferences saved, ViewerPreferences initial, bool scaling)
    {
        var state = attempt.CurrentQuality;
        bool automatic = saved.AutomaticVideoQuality;
        _qualityButton.IsEnabled = attempt.QualityReady;
        _qualityButton.Content = state is null ? Strings.Get("Ui.SessionToolbar.Text445") :
            attempt.QualityPending ? Strings.Get("Ui.SessionToolbar.Text447") :
            state.Generation == 1_000_000 ? Strings.Get("Ui.SessionToolbar.Text448") :
            !attempt.QualityReady ? Strings.Get("Ui.SessionToolbar.Text446") :
            Strings.Format("Ui.SessionToolbar.Text443", automatic ? Strings.Get("Ui.SessionToolbar.Text430") : "", state.FramesPerSecond);
        var limits = VideoPolicy.DescribeLimits(state, attempt.QualityLimits);
        var reconnect = RequiresReconnect(saved, initial) ? Strings.Get("Viewer.PresetReconnectNotice") : null;
        ToolTip.SetTip(_qualityButton, limits is null ? reconnect : reconnect is null ? limits : limits + Environment.NewLine + reconnect);
        _qualityMenu.Items.Clear();
        if (state is not null)
            PopulateQuality(state, saved, initial, scaling, MediaProtocol.IsStandardVideo(attempt.VideoPath.Read()?.Frame.Codec));
    }

    private void PopulateQuality(VideoSettings state, ViewerPreferences saved, ViewerPreferences initial,
        bool scaling, bool standard)
    {
        bool automatic = saved.AutomaticVideoQuality;
        void Apply(ViewerPreferences next, VideoSettings? target = null)
        {
            _sessionMenu.Hide();
            target ??= DesktopVideoOptions.Settings(next);
            target = target with { MaximumHeight = scaling ? LimitHeight(target.MaximumHeight) : null };
            if (!standard) target = target with { Bitrate = state.Bitrate };
            _changeQuality?.Invoke(VideoExperiencePresets.WithMatchingPreset(next), target);
        }

        static MenuItem Choice(string label, bool selected, Action select, bool enabled = true)
        {
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = selected, IsEnabled = enabled };
            item.Click += (_, _) => select();
            return item;
        }

        MenuItem Group(string key)
        {
            var item = new MenuItem { Header = Strings.Get(key) };
            _qualityMenu.Items.Add(item);
            return item;
        }

        var fps = Group("Viewer.FrameRateLimit");
        foreach (int value in new[] { 15, 30, 60, 120, 144 })
            fps.Items.Add(Choice($"{value} FPS", state.FramesPerSecond == value, () =>
                Apply(saved with { FramesPerSecond = value, Bitrate = standard ? state.Bitrate : saved.Bitrate,
                    AutomaticVideoQuality = false }), automatic || state.FramesPerSecond != value));

        var bitrate = Group(standard ? "Ui.SessionToolbar.Text024" : "Ui.SessionToolbar.Text441");
        bitrate.IsEnabled = standard;
        foreach (int value in VideoBitrateChoices.BitsPerSecond)
            bitrate.Items.Add(Choice(VideoBitrateChoices.Label(value), state.Bitrate == value, () =>
                Apply(saved with { FramesPerSecond = state.FramesPerSecond, Bitrate = value,
                    AutomaticVideoQuality = false }), automatic || state.Bitrate != value));

        if (scaling)
        {
            var resolution = Group("Viewer.VideoResolution");
            resolution.Items.Add(Choice(Strings.Get("Viewer.FollowWindowResolution"), _followWindow, () =>
            {
                _sessionMenu.Hide();
                _followWindow = !_followWindow;
                _windowHeight = null;
                _resizeQuality.Stop();
                _resizeQuality.Start();
                if (!_followWindow) ApplyWindowQuality();
            }));
            foreach (int? height in new int?[] { null, 2160, 1440, 1080, 720 })
            {
                string label = height switch { null => Strings.Get("Viewer.OriginalResolution"), 2160 => "4K", _ => $"{height}p" };
                resolution.Items.Add(Choice(label, !_followWindow && state.MaximumHeight == height, () =>
                {
                    _followWindow = false;
                    _resizeQuality.Stop();
                    _windowHeight = null;
                    Apply(saved with { VideoMaximumHeight = height, AutomaticVideoQuality = false },
                        state with { MaximumHeight = height });
                }, _followWindow || automatic || state.MaximumHeight != height));
            }
        }
        _qualityMenu.Items.Add(Choice(Strings.Get("Viewer.AutomaticQuality"), automatic,
            () => Apply(saved with { AutomaticVideoQuality = !automatic })));
        var presets = Group("Viewer.ExperiencePreset");
        foreach (var preset in Enum.GetValues<VideoExperiencePreset>())
        {
            var next = VideoExperiencePresets.Apply(saved, preset);
            // At 1:1 an adaptive 1080p stream occupies only part of a larger desktop.
            if (preset == VideoExperiencePreset.Office && (saved.Zoom == 0 || scaling && next.AutomaticResolutionReduction))
                next = next with { Zoom = 0 };
            string label = Strings.Get($"Viewer.Preset.{preset}");
            if (RequiresReconnect(next, initial)) label = Strings.Format("Viewer.PresetReconnectOption", label);
            presets.Items.Add(Choice(label, saved.ExperiencePreset == preset, () => Apply(next)));
        }
    }
}
