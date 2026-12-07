using System.IO;
using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    ViewerVideoSettings? videoSettingsSession;MediaCodec? settingsCodec;
    bool restoreVideoPreferences;
    bool allowVideoScaling;
    bool followWindowResolution;
    bool windowResolutionPending;
    int? windowResolutionLimit;
    int? automaticResolutionLimit;
    System.Windows.Threading.DispatcherTimer? windowResolutionTimer;
    ViewerPreferences? sessionVideoPreferences;
    bool AllowAutomaticScaling => allowVideoScaling && preferences.AutomaticResolutionReduction;
    AutomaticVideoQuality automaticQuality = new();
    (VideoSettings? State,bool Pending,bool Ready,MediaCodec? Codec,bool Automatic,VideoPolicyLimits Limits,
        VideoExperiencePreset Preset,bool ReconnectRequired,bool FollowWindow)? videoMenuState;
    void BeginVideoSettings(SessionClient connection, ViewerPreferences videoPreferences, int? initialAutomaticHeight)
    {
        videoSettingsSession = connection.VideoVersion == VideoSettingsProtocol.Version
            ? new(connection.VideoSettings!, initialLimits: connection.VideoLimits, allowScaling: connection.SupportsVideoScaling) : null;
        allowVideoScaling = connection.SupportsVideoScaling;
        sessionVideoPreferences = videoPreferences;
        settingsCodec = null;
        videoMenuState = null;
        restoreVideoPreferences = connection.RequestedInitialVideoSettings is null;
        automaticResolutionLimit = allowVideoScaling ? initialAutomaticHeight : null;
        automaticQuality = new(videoPreferences.AutomaticQualityPreference);
    }

    static VideoSettings PreferredVideoSettings(ViewerPreferences desired, int generation, bool allowScaling,
        out int? automaticHeight)
    {
        var target = desired.AutomaticVideoQuality
            ? AutomaticVideoQuality.Initial(desired.FramesPerSecond, desired.Bitrate, generation,
                allowScaling && desired.AutomaticResolutionReduction, desired.AutomaticQualityPreference)
            : new VideoSettings(desired.FramesPerSecond, desired.Bitrate, generation);
        automaticHeight = target.MaximumHeight;
        return allowScaling && desired.VideoMaximumHeight is int cap
            ? target with { MaximumHeight = Math.Min(automaticHeight ?? cap, cap) }
            : target;
    }
    void EndVideoSettings(){videoSettingsSession=null;allowVideoScaling=false;sessionVideoPreferences=null;settingsCodec=null;videoMenuState=null;restoreVideoPreferences=false;automaticQuality=new();followWindowResolution=false;windowResolutionPending=false;windowResolutionLimit=null;automaticResolutionLimit=null;windowResolutionTimer?.Stop();}
    bool AcceptVideoFrame(MediaFrame frame)
    {
        int? maximumHeight = null;
        if (videoSettingsSession is { } settings && !settings.Accept(frame, out maximumHeight)) return false;
        return displaySession?.AcceptFrame(frame, maximumHeight) ?? true;
    }
    void VideoSettingsPresented(MediaFrame frame)
    {
        videoSettingsSession?.Presented(frame);settingsCodec=VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        RefreshIndependentDisplaySettings(frame.VideoGeneration);
        TryRestoreVideoPreferences();
        ApplyPendingWindowResolution();
        RefreshVideoSettingsMenu();
    }
    bool VideoPresetRequiresReconnect(ViewerPreferences desired) => sessionVideoPreferences is { } active &&
        (desired.RgbLossless != active.RgbLossless || desired.H264444 != active.H264444 ||
         desired.EncoderPreference != active.EncoderPreference || desired.DecodeMode != active.DecodeMode ||
         desired.Gpu != active.Gpu || desired.VerticalSync != active.VerticalSync || desired.ScalingFilter != active.ScalingFilter ||
         desired.VideoGopSeconds != active.VideoGopSeconds ||
         desired.VideoRateControl != active.VideoRateControl || desired.VideoQualityQp != active.VideoQualityQp);

    void ChangeSessionPreset(VideoExperiencePreset preset)
    {
        if (videoSettingsSession is not { Ready: true } || session is null || session.IsCancellationRequested) return;
        ApplyExperiencePreset(preset);
        if (preset != VideoExperiencePreset.Custom) AutomaticVideoModeChanged();
        else RefreshVideoSettingsMenu();
    }

    void RefreshVideoSettingsMenu()
    {
        if(sessionToolbar is null)return;
        var model=videoSettingsSession;
        var state=(model?.Current,model?.Pending??false,model?.Ready??false,settingsCodec,preferences.AutomaticVideoQuality,
            model?.Limits??VideoPolicyLimits.None,preferences.ExperiencePreset,VideoPresetRequiresReconnect(preferences),followWindowResolution);
        if(videoMenuState==state)return;videoMenuState=state;
        sessionToolbar.SetVideoSettings(state.Item1,state.Item3,state.Item2,settingsCodec==MediaCodec.H264,ChangeVideoSettings,
            preferences.AutomaticVideoQuality,SetAutomaticVideoQuality, allowVideoScaling ? ChangeVideoResolution : null, state.Item6,
            new(state.Item7, state.Item8, ChangeSessionPreset,
                preset => VideoPresetRequiresReconnect(VideoExperiencePresets.Apply(preferences, preset))),
            allowVideoScaling ? SetFollowWindowResolution : null, followWindowResolution);
    }
    internal void ChangeVideoSettings(int fps,int bitrate)
    {
        var model = videoSettingsSession;
        if (model is null || !model.Ready || session is null || session.IsCancellationRequested) return;
        if (settingsCodec != MediaCodec.H264 && bitrate != model.Current.Bitrate) return;
        VideoSettingsProtocol.Validate(new(fps, bitrate, model.Current.Generation));
        preferences = preferences with { FramesPerSecond=fps, Bitrate=settingsCodec==MediaCodec.H264?bitrate:preferences.Bitrate, AutomaticVideoQuality=false };
        automaticQuality = new(); videoMenuState = null;
        ApplyVideoPreferenceValues(); SavePreferences();
        RequestVideoSettings(fps, bitrate, allowVideoScaling ? preferences.VideoMaximumHeight : null);
    }
    void ChangeVideoResolution(int? maximumHeight)
    {
        if (!allowVideoScaling || videoSettingsSession is not { Ready: true } model || session is null || session.IsCancellationRequested) return;
        VideoSettingsProtocol.Validate(model.Current with { MaximumHeight = maximumHeight });
        followWindowResolution = false;
        windowResolutionPending = false;
        windowResolutionTimer?.Stop();
        preferences = preferences with { VideoMaximumHeight = maximumHeight, AutomaticVideoQuality = false };
        automaticQuality = new(); videoMenuState = null;
        ApplyVideoPreferenceValues(); SavePreferences();
        RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, maximumHeight);
    }
    void RequestVideoSettings(int fps, int bitrate, int? maximumHeight = null, bool automaticAdjustment = false)
    {
        var model=videoSettingsSession;if(model is null||!model.Ready||session is null||session.IsCancellationRequested)return;
        var current = model.Current;
        if(settingsCodec!=MediaCodec.H264)bitrate=current.Bitrate;
        if (allowVideoScaling && preferences.AutomaticVideoQuality && preferences.VideoMaximumHeight is int cap)
            maximumHeight = Math.Min(maximumHeight ?? cap, cap);
        if (followWindowResolution && windowResolutionLimit is int windowLimit)
            maximumHeight = Math.Min(maximumHeight ?? windowLimit, windowLimit);
        var desired = new VideoSettings(fps, bitrate, current.Generation, maximumHeight);
        var projected = automaticAdjustment ? model.ApplyKnownHostLimits(desired) : desired;
        if (projected != current)
        {
            var request=model.Request(fps,bitrate,maximumHeight);
            model.BindRequestSequence(++sequence);
            if(!outgoing.TryWrite(new(VideoSettingsProtocol.RequestKind,sequence,VideoVersion:VideoSettingsProtocol.Version,VideoSettings:request)))session.Cancel();
        }
        RefreshFileLinkRateCeiling();
        RefreshVideoSettingsMenu();
    }
    void SetFollowWindowResolution(bool enabled)
    {
        followWindowResolution = enabled;
        windowResolutionLimit = null;
        windowResolutionPending = false;
        windowResolutionTimer?.Stop();
        if (enabled) ScheduleWindowResolution();
        else
        {
            windowResolutionPending = true;
            ApplyPendingWindowResolution();
        }
        RefreshVideoSettingsMenu();
    }

    void ScheduleWindowResolution()
    {
        if (!followWindowResolution) return;
        if (windowResolutionTimer is null)
        {
            windowResolutionTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
            windowResolutionTimer.Tick += (_, _) =>
            {
                windowResolutionTimer.Stop();
                windowResolutionPending = true;
                ApplyPendingWindowResolution();
            };
        }
        windowResolutionPending = false;
        windowResolutionTimer.Stop();
        windowResolutionTimer.Start();
    }

    int? WindowResolutionLimit()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(videoPanel);
        double height = videoPanel.ActualHeight * dpi.DpiScaleY;
        if (viewportVideoWidth > 0 && viewportVideoHeight > 0)
            height = Math.Min(height, videoPanel.ActualWidth * dpi.DpiScaleX * viewportVideoHeight / viewportVideoWidth);
        return height switch { <= 720 => 720, <= 1080 => 1080, <= 1440 => 1440, <= 2160 => 2160, _ => null };
    }

    void ApplyPendingWindowResolution()
    {
        if (!windowResolutionPending || videoSettingsSession is not { Ready: true } model ||
            followWindowResolution && (WindowState == System.Windows.WindowState.Minimized || videoPanel.ActualHeight <= 0))
            return;
        windowResolutionPending = false;
        if (followWindowResolution)
        {
            int? limit = WindowResolutionLimit();
            if (limit == windowResolutionLimit) return;
            windowResolutionLimit = limit;
        }
        int? height = preferences.VideoMaximumHeight;
        if (preferences.AutomaticVideoQuality && AllowAutomaticScaling && automaticResolutionLimit is int automaticHeight)
            height = Math.Min(height ?? automaticHeight, automaticHeight);
        RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, height, automaticAdjustment: true);
    }
    void SetAutomaticVideoQuality(bool enabled)
    {
        autoConnectionQuality.IsChecked=enabled; // Same save/apply path as the Advanced checkbox.
    }
    void AutomaticVideoModeChanged()
    {
        automaticQuality=new(preferences.AutomaticQualityPreference);videoMenuState=null;restoreVideoPreferences=true;
        RefreshFileLinkRateCeiling();
        TryRestoreVideoPreferences();
        RefreshVideoSettingsMenu();
    }
    void TryRestoreVideoPreferences()
    {
        if (!restoreVideoPreferences || videoSettingsSession is not { Ready: true } model || settingsCodec is null) return;
        restoreVideoPreferences = false;
        var target = PreferredVideoSettings(preferences, model.Current.Generation, allowVideoScaling, out automaticResolutionLimit);
        RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight);
    }
    void ObserveAutomaticVideoQuality(ConnectionQualitySample sample)
    {
        if(!preferences.AutomaticVideoQuality||restoreVideoPreferences||videoSettingsSession is not { Ready:true } model||settingsCodec is null)return;
        var current = model.Current;
        sample = sample with { CpuLimitedHeight = sessionToolbar?.CpuLimitedHeight(current.Generation) ?? 0 };
        var ceilings = model.ApplyKnownHostLimits(new(preferences.FramesPerSecond, preferences.Bitrate, current.Generation));
        var currentAdaptiveSettings = current with { MaximumHeight = automaticResolutionLimit };
        var target = automaticQuality.Observe(sample, currentAdaptiveSettings, ceilings.FramesPerSecond, ceilings.Bitrate, AllowAutomaticScaling);
        if (target is not null)
        {
            automaticResolutionLimit = target.MaximumHeight;
            RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight, automaticAdjustment: true);
        }
    }
    bool ReceiveVideoSettings(Packet packet,CancellationToken ct)
    {
        var model=videoSettingsSession;
        if(model is null)throw new InvalidDataException("Invalid video settings state");
        bool refreshKeyFrame = model.Receive(packet);
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(videoSettingsSession, model) || ct.IsCancellationRequested) return;
            RefreshFileLinkRateCeiling();
            if (displayWindows.FirstOrDefault(view => view.IndependentOnly && view.Window.IsActive &&
                view.IndependentVideoGeneration != CurrentIndependentVideoGeneration) is { } stale)
                ReleaseDisplayWindowInputs(stale);
            RefreshVideoSettingsMenu();
            _ = RefreshVideoSettingsAfterCooldown(model, ct);
        });
        return refreshKeyFrame;
    }
    async Task RefreshVideoSettingsAfterCooldown(ViewerVideoSettings model,CancellationToken ct)
    {
        try
        {
            await Task.Delay(1050, ct);
            if (ReferenceEquals(videoSettingsSession, model))
            {
                TryRestoreVideoPreferences();
                ApplyPendingWindowResolution();
                RefreshVideoSettingsMenu();
            }
        }
        catch (OperationCanceledException) { }
    }
}
