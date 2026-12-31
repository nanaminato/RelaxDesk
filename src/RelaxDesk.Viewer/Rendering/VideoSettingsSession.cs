using System.IO;
using System.Windows;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private NetworkRefreshAdvisor _refreshAdvisor = new();
    private ViewerVideoSettings? _videoSettingsSession;
    private MediaCodec? _settingsCodec;
    private bool _restoreVideoPreferences;
    private RelayVideoBudget? _relayBudget;
    private bool _allowVideoScaling;
    private bool _followWindowResolution;
    private bool _windowResolutionPending;
    private int? _windowResolutionLimit;
    private int? _automaticResolutionLimit;
    private System.Windows.Threading.DispatcherTimer? _windowResolutionTimer;
    private ViewerPreferences? _sessionVideoPreferences;
    private bool AllowAutomaticScaling => _allowVideoScaling && _preferences.AutomaticResolutionReduction;
    private VideoQualityRecovery _qualityRecovery = new();
    private AutomaticVideoQuality _automaticQuality = new();

    private (VideoSettings? State,bool Pending,bool Ready,MediaCodec? Codec,bool Automatic,VideoPolicyLimits Limits,
        VideoExperiencePreset Preset,bool ReconnectRequired,bool FollowWindow)? _videoMenuState;

    private void BeginVideoSettings(SessionClient connection, ViewerPreferences videoPreferences, int? initialAutomaticHeight)
    {
        _refreshAdvisor = new();
        _videoSettingsSession = connection.VideoVersion == VideoSettingsProtocol.Version
            ? new(connection.VideoSettings!, initialLimits: connection.VideoLimits, allowScaling: connection.SupportsVideoScaling) : null;
        _allowVideoScaling = connection.SupportsVideoScaling;
        _sessionVideoPreferences = videoPreferences;
        _settingsCodec = null;
        _videoMenuState = null;
        _relayBudget = connection.RelayBootstrap ? new() : null;
        _restoreVideoPreferences = connection.RequestedInitialVideoSettings is null;
        _automaticResolutionLimit = _allowVideoScaling ? initialAutomaticHeight : null;
        _qualityRecovery = new();
        _automaticQuality = new(videoPreferences.AutomaticQualityPreference);
    }

    private static VideoSettings PreferredVideoSettings(ViewerPreferences desired, int generation, bool allowScaling,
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

    private void EndVideoSettings(){refreshSuggestion.Visibility = Visibility.Collapsed;_videoSettingsSession=null;_allowVideoScaling=false;_sessionVideoPreferences=null;_settingsCodec=null;_videoMenuState=null;_restoreVideoPreferences=false;_qualityRecovery=new();_automaticQuality=new();_followWindowResolution=false;_windowResolutionPending=false;_windowResolutionLimit=null;_automaticResolutionLimit=null;_windowResolutionTimer?.Stop();}

    private bool AcceptVideoFrame(MediaFrame frame)
    {
        int? maximumHeight = null;
        if (_videoSettingsSession is { } settings && !settings.Accept(frame, out maximumHeight)) return false;
        return _displaySession?.AcceptFrame(frame, maximumHeight) ?? true;
    }

    private void VideoSettingsPresented(MediaFrame frame)
    {
        _videoSettingsSession?.Presented(frame);_settingsCodec=VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        RefreshIndependentDisplaySettings(frame.VideoGeneration);
        TryRestoreVideoPreferences();
        ApplyPendingWindowResolution();
        RefreshVideoSettingsMenu();
    }

    private bool VideoPresetRequiresReconnect(ViewerPreferences desired) => _sessionVideoPreferences is { } active &&
                                                                            (desired.CodecPreference != active.CodecPreference ||
                                                                             desired.RgbLossless != active.RgbLossless || desired.H264444 != active.H264444 ||
                                                                             desired.EncoderPreference != active.EncoderPreference || desired.DecodeMode != active.DecodeMode ||
                                                                             desired.Gpu != active.Gpu || desired.VerticalSync != active.VerticalSync || desired.ScalingFilter != active.ScalingFilter ||
                                                                             desired.VideoGopSeconds != active.VideoGopSeconds ||
                                                                             desired.QsvIntraRefresh != active.QsvIntraRefresh ||
                                                                             desired.VideoRateControl != active.VideoRateControl || desired.VideoQualityQp != active.VideoQualityQp);

    private void ChangeSessionPreset(VideoExperiencePreset preset)
    {
        if (_videoSettingsSession is not { Ready: true } || _session is null || _session.IsCancellationRequested) return;
        ApplyExperiencePreset(preset);
        if (preset != VideoExperiencePreset.Custom) AutomaticVideoModeChanged();
        else RefreshVideoSettingsMenu();
    }

    private void RefreshVideoSettingsMenu()
    {
        if(_sessionToolbar is null)return;
        var model=_videoSettingsSession;
        var state=(model?.Current,model?.Pending??false,model?.Ready??false,settingsCodec: _settingsCodec,_preferences.AutomaticVideoQuality,
            model?.Limits??VideoPolicyLimits.None,_preferences.ExperiencePreset,VideoPresetRequiresReconnect(_preferences),followWindowResolution: _followWindowResolution);
        if(_videoMenuState==state)return;_videoMenuState=state;
        _sessionToolbar.SetVideoSettings(state.Item1,state.Item3,state.Item2,MediaProtocol.IsStandardVideo(_settingsCodec),ChangeVideoSettings,
            _preferences.AutomaticVideoQuality,SetAutomaticVideoQuality, _allowVideoScaling ? ChangeVideoResolution : null, state.Item6,
            new(state.Item7, state.Item8, ChangeSessionPreset,
                preset => VideoPresetRequiresReconnect(VideoExperiencePresets.Apply(_preferences, preset))),
            _allowVideoScaling ? SetFollowWindowResolution : null, _followWindowResolution);
    }
    internal void ChangeVideoSettings(int fps,int bitrate)
    {
        var model = _videoSettingsSession;
        if (model is null || !model.Ready || _session is null || _session.IsCancellationRequested) return;
        if (!MediaProtocol.IsStandardVideo(_settingsCodec) && bitrate != model.Current.Bitrate) return;
        VideoSettingsProtocol.Validate(new(fps, bitrate, model.Current.Generation));
        _preferences = _preferences with { FramesPerSecond=fps, Bitrate=MediaProtocol.IsStandardVideo(_settingsCodec)?bitrate:_preferences.Bitrate, AutomaticVideoQuality=false };
        _qualityRecovery = new(); _automaticQuality = new(); _videoMenuState = null;
        ApplyVideoPreferenceValues(); SavePreferences();
        RequestVideoSettings(fps, bitrate, _allowVideoScaling ? _preferences.VideoMaximumHeight : null);
    }

    private void ChangeVideoResolution(int? maximumHeight)
    {
        if (!_allowVideoScaling || _videoSettingsSession is not { Ready: true } model || _session is null || _session.IsCancellationRequested) return;
        VideoSettingsProtocol.Validate(model.Current with { MaximumHeight = maximumHeight });
        _followWindowResolution = false;
        _windowResolutionPending = false;
        _windowResolutionTimer?.Stop();
        _preferences = _preferences with { VideoMaximumHeight = maximumHeight, AutomaticVideoQuality = false };
        _qualityRecovery = new(); _automaticQuality = new(); _videoMenuState = null;
        ApplyVideoPreferenceValues(); SavePreferences();
        RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, maximumHeight);
    }

    private void RequestVideoSettings(int fps, int bitrate, int? maximumHeight = null, bool automaticAdjustment = false, NetworkRefresh? refresh = null)
    {
        var model=_videoSettingsSession;if(model is null||!model.Ready||_session is null||_session.IsCancellationRequested)return;
        var current = model.Current;
        if(!MediaProtocol.IsStandardVideo(_settingsCodec))bitrate=current.Bitrate;
        if (_allowVideoScaling && _preferences.AutomaticVideoQuality && _preferences.VideoMaximumHeight is int cap)
            maximumHeight = Math.Min(maximumHeight ?? cap, cap);
        if (_followWindowResolution && _windowResolutionLimit is int windowLimit)
            maximumHeight = Math.Min(maximumHeight ?? windowLimit, windowLimit);
        var desired = new VideoSettings(fps, bitrate, current.Generation, maximumHeight, refresh ?? current.Refresh);
        var projected = automaticAdjustment ? model.ApplyKnownHostLimits(desired) : desired;
        if (projected != current)
        {
            var request=model.Request(fps,bitrate,maximumHeight,desired.Refresh);
            model.BindRequestSequence(++_sequence);
            if(!_outgoing.TryWrite(new(VideoSettingsProtocol.RequestKind,_sequence,VideoVersion:VideoSettingsProtocol.Version,VideoSettings:request)))_session.Cancel();
        }
        RefreshFileLinkRateCeiling();
        RefreshVideoSettingsMenu();
    }

    private void SetFollowWindowResolution(bool enabled)
    {
        _followWindowResolution = enabled;
        _windowResolutionLimit = null;
        _windowResolutionPending = false;
        _windowResolutionTimer?.Stop();
        if (enabled) ScheduleWindowResolution();
        else
        {
            _windowResolutionPending = true;
            ApplyPendingWindowResolution();
        }
        RefreshVideoSettingsMenu();
    }

    private void ScheduleWindowResolution()
    {
        if (!_followWindowResolution) return;
        if (_windowResolutionTimer is null)
        {
            _windowResolutionTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
            _windowResolutionTimer.Tick += (_, _) =>
            {
                _windowResolutionTimer.Stop();
                _windowResolutionPending = true;
                ApplyPendingWindowResolution();
            };
        }
        _windowResolutionPending = false;
        _windowResolutionTimer.Stop();
        _windowResolutionTimer.Start();
    }

    private int? WindowResolutionLimit()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(videoPanel);
        double height = videoPanel.ActualHeight * dpi.DpiScaleY;
        if (_viewportVideoWidth > 0 && _viewportVideoHeight > 0)
            height = Math.Min(height, videoPanel.ActualWidth * dpi.DpiScaleX * _viewportVideoHeight / _viewportVideoWidth);
        return height switch { <= 720 => 720, <= 1080 => 1080, <= 1440 => 1440, <= 2160 => 2160, _ => null };
    }

    private void ApplyPendingWindowResolution()
    {
        if (!_windowResolutionPending || _videoSettingsSession is not { Ready: true } model ||
            _followWindowResolution && (WindowState == System.Windows.WindowState.Minimized || videoPanel.ActualHeight <= 0))
            return;
        _windowResolutionPending = false;
        if (_followWindowResolution)
        {
            int? limit = WindowResolutionLimit();
            if (limit == _windowResolutionLimit) return;
            _windowResolutionLimit = limit;
        }
        int? height = _preferences.VideoMaximumHeight;
        if (_preferences.AutomaticVideoQuality && AllowAutomaticScaling && _automaticResolutionLimit is int automaticHeight)
            height = Math.Min(height ?? automaticHeight, automaticHeight);
        if (_qualityRecovery.Active && model.Current.MaximumHeight is int protectedHeight)
            height = Math.Min(height ?? protectedHeight, protectedHeight);
        RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, height, automaticAdjustment: true);
    }

    private void SetAutomaticVideoQuality(bool enabled)
    {
        autoConnectionQuality.IsChecked=enabled; // Same save/apply path as the Advanced checkbox.
    }

    private void AutomaticVideoModeChanged()
    {
        _qualityRecovery = new();
        _automaticQuality=new(_preferences.AutomaticQualityPreference);_videoMenuState=null;_restoreVideoPreferences=true;
        RefreshFileLinkRateCeiling();
        TryRestoreVideoPreferences();
        RefreshVideoSettingsMenu();
    }

    private void TryRestoreVideoPreferences()
    {
        if (!_restoreVideoPreferences || _videoSettingsSession is not { Ready: true } model || _settingsCodec is null) return;
        _restoreVideoPreferences = false;
        var target = PreferredVideoSettings(_preferences, model.Current.Generation, _allowVideoScaling, out _automaticResolutionLimit);
        RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight);
    }

    private bool CanProtectVideo => AllowAutomaticScaling && !_restoreVideoPreferences &&
        MediaProtocol.IsStandardVideo(_settingsCodec);

    private void ApplyRecoveryTarget(VideoSettings? target)
    {
        if (target is null) return;
        RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight, automaticAdjustment: true);
    }

    private void ProtectLargeVideoFrames(double seconds)
    {
        if (CanProtectVideo && _videoSettingsSession is { } model)
            ApplyRecoveryTarget(_qualityRecovery.OnLargeFrameLoss(model, seconds));
    }

    private void RestoreRelayQuality()
    {
        if (_relayBudget is not { StartupPending: true } budget || _restoreVideoPreferences ||
            _videoSettingsSession is not { Ready: true } model || !MediaProtocol.IsStandardVideo(_settingsCodec)) return;
        var ceiling = model.ApplyKnownHostLimits(new(_preferences.FramesPerSecond, _preferences.Bitrate,
            model.Current.Generation, _allowVideoScaling ? _preferences.VideoMaximumHeight : null));
        if (budget.RestoreQuality(model.Current, ceiling) is { } target)
            RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight, automaticAdjustment: true);
    }

    private void PumpQualityRecovery(double seconds)
    {
        if (!_qualityRecovery.Active || !CanProtectVideo || _videoSettingsSession is not { Ready: true } model) return;
        var desired = PreferredVideoSettings(_preferences, model.Current.Generation, true, out var automaticHeight);
        ApplyRecoveryTarget(_qualityRecovery.Pump(model, seconds, desired));
        if (!_qualityRecovery.Active)
        {
            _automaticResolutionLimit = automaticHeight;
            _automaticQuality = new(_preferences.AutomaticQualityPreference);
        }
    }

    private void ReduceVideoAfterStall(double seconds)
    {
        if (_relayBudget is not null) return;
        if (CanProtectVideo && _videoSettingsSession is { } protectedModel && _qualityRecovery.ShouldReduceAfterStall(seconds))
        {
            ApplyRecoveryTarget(_qualityRecovery.BackOff(protectedModel, seconds));
            return;
        }
        if (!_preferences.AutomaticVideoQuality || _restoreVideoPreferences ||
            _videoSettingsSession is not { Ready: true } model || !MediaProtocol.IsStandardVideo(_settingsCodec)) return;
        var target = _automaticQuality.ReduceAfterStall(seconds, model.Current, AllowAutomaticScaling);
        if (target is null) return;
        if (AllowAutomaticScaling) _automaticResolutionLimit = target.MaximumHeight;
        RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight, automaticAdjustment: true);
    }

    private void DismissRefresh(object sender, RoutedEventArgs e)
    {
        _refreshAdvisor.Dismiss();
        refreshSuggestion.Visibility = Visibility.Collapsed;
    }

    private void ApplyRefresh(object sender, RoutedEventArgs e)
    {
        if (_preferences.NetworkRecommendations && _refreshAdvisor.Offer is { } offer &&
            _videoSettingsSession is { Ready: true } model && MediaProtocol.IsStandardVideo(_settingsCodec))
        {
            var current = model.Current;
            RequestVideoSettings(current.FramesPerSecond, current.Bitrate, current.MaximumHeight,
                automaticAdjustment: true, refresh: offer);
            DismissRefresh(sender, e);
        }
    }

    private void ObserveRefreshSuggestion(ConnectionQualitySample sample)
    {
        if (!_preferences.NetworkRecommendations || _videoSettingsSession is not { } model ||
            _sessionVideoPreferences is not { } profile || !MediaProtocol.IsStandardVideo(_settingsCodec))
        {
            refreshSuggestion.Visibility = Visibility.Collapsed;
            return;
        }
        _refreshAdvisor.Observe(sample, model.Current.GopSeconds(profile.VideoGopSeconds));
        if (model.Ready && _refreshAdvisor.Offer is { } offer)
        {
            refreshSuggestionText.Text = Strings.Get(offer == NetworkRefresh.Weak ? "Viewer.RefreshWeak" : "Viewer.RefreshStable");
            refreshSuggestion.Visibility = Visibility.Visible;
        }
        else refreshSuggestion.Visibility = Visibility.Collapsed;
    }

    private void ObserveAutomaticVideoQuality(ConnectionQualitySample sample)
    {
        ObserveRefreshSuggestion(sample);
        if (sample.Relay && _allowVideoScaling && MediaProtocol.IsStandardVideo(_settingsCodec))
        {
            _relayBudget ??= new(startup: false);
            if (!_restoreVideoPreferences && _videoSettingsSession is { Ready: true } relayModel)
            {
                var cap = relayModel.ApplyKnownHostLimits(new(_preferences.FramesPerSecond, _preferences.Bitrate,
                    relayModel.Current.Generation, _preferences.VideoMaximumHeight));
                if (_relayBudget.Observe(sample, relayModel.Current, cap,
                        allowResolutionReduction: _preferences.AutomaticVideoQuality && AllowAutomaticScaling) is { } next)
                    RequestVideoSettings(next.FramesPerSecond, next.Bitrate, next.MaximumHeight, automaticAdjustment: true);
            }
            return;
        }
        if (!sample.Relay && _relayBudget is not null)
        {
            _relayBudget = null;
            _restoreVideoPreferences = true;
            TryRestoreVideoPreferences();
            return;
        }
        _qualityRecovery.ObservePath(sample.TransportRevision);
        if (_preferences.AutomaticVideoQuality && _fileClient is { } files)
            files.SetLinkRateCeiling(_fileBudget.Observe(sample.RttMilliseconds,
                sample.ViewerDrops + (sample.HostQueue?.Dropped ?? 0), files.UploadedBytes + files.DownloadedBytes));
        if (_qualityRecovery.Active && _videoSettingsSession is { } protectedModel)
        {
            if (CanProtectVideo) ApplyRecoveryTarget(_qualityRecovery.Observe(protectedModel, sample));
            return;
        }
        if(!_preferences.AutomaticVideoQuality||_restoreVideoPreferences||_videoSettingsSession is not { Ready:true } model||_settingsCodec is null)return;
        var current = model.Current;
        sample = sample with { CpuLimitedHeight = _sessionToolbar?.CpuLimitedHeight(current.Generation) ?? 0 };
        var ceilings = model.ApplyKnownHostLimits(new(_preferences.FramesPerSecond, _preferences.Bitrate, current.Generation));
        var currentAdaptiveSettings = current with { MaximumHeight = _automaticResolutionLimit };
        var target = _automaticQuality.Observe(sample, currentAdaptiveSettings, ceilings.FramesPerSecond, ceilings.Bitrate, AllowAutomaticScaling);
        if (target is not null)
        {
            _automaticResolutionLimit = target.MaximumHeight;
            RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight, automaticAdjustment: true);
        }
    }

    private bool ReceiveVideoSettings(Packet packet,CancellationToken ct)
    {
        var model=_videoSettingsSession;
        if(model is null)throw new InvalidDataException("Invalid video settings state");
        bool refreshKeyFrame = model.Receive(packet);
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_videoSettingsSession, model) || ct.IsCancellationRequested) return;
            RefreshFileLinkRateCeiling();
            if (_displayWindows.FirstOrDefault(view => view.IndependentOnly && view.Window.IsActive &&
                view.IndependentVideoGeneration != CurrentIndependentVideoGeneration) is { } stale)
                ReleaseDisplayWindowInputs(stale);
            RefreshVideoSettingsMenu();
            _ = RefreshVideoSettingsAfterCooldown(model, ct);
        });
        return refreshKeyFrame;
    }

    private async Task RefreshVideoSettingsAfterCooldown(ViewerVideoSettings model,CancellationToken ct)
    {
        try
        {
            await Task.Delay(1050, ct);
            if (ReferenceEquals(_videoSettingsSession, model))
            {
                TryRestoreVideoPreferences();
                ApplyPendingWindowResolution();
                RefreshVideoSettingsMenu();
            }
        }
        catch (OperationCanceledException) { }
    }
}
