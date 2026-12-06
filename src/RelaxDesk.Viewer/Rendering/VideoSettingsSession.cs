using System.IO;
using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    ViewerVideoSettings? videoSettingsSession;MediaCodec? settingsCodec;
    bool restoreVideoPreferences;
    bool allowVideoScaling;
    ViewerPreferences? sessionVideoPreferences;
    bool AllowAutomaticScaling => allowVideoScaling && preferences.AutomaticResolutionReduction;
    AutomaticVideoQuality automaticQuality = new();
    (VideoSettings? State,bool Pending,bool Ready,MediaCodec? Codec,bool Automatic,VideoPolicyLimits Limits,
        VideoExperiencePreset Preset,bool ReconnectRequired)? videoMenuState;
    void BeginVideoSettings(SessionClient connection, ViewerPreferences videoPreferences)
    {videoSettingsSession=connection.VideoVersion==VideoSettingsProtocol.Version?new(connection.VideoSettings!, initialLimits: connection.VideoLimits):null;allowVideoScaling=connection.SupportsVideoScaling;sessionVideoPreferences=videoPreferences;settingsCodec=null;videoMenuState=null;restoreVideoPreferences=true;automaticQuality=new(preferences.AutomaticQualityPreference);}
    void EndVideoSettings(){videoSettingsSession=null;allowVideoScaling=false;sessionVideoPreferences=null;settingsCodec=null;videoMenuState=null;restoreVideoPreferences=false;automaticQuality=new();}
    bool AcceptVideoFrame(MediaFrame frame)
    {
        int? maximumHeight = null;
        if (videoSettingsSession is { } settings && !settings.Accept(frame, out maximumHeight)) return false;
        return displaySession?.AcceptFrame(frame, maximumHeight) ?? true;
    }
    void VideoSettingsPresented(MediaFrame frame)
    {
        videoSettingsSession?.Presented(frame);settingsCodec=frame.Codec;
        foreach (var window in displayWindows.Where(view => view.IndependentOnly &&
            view.IndependentVideoGeneration != 0 && view.IndependentVideoGeneration != frame.VideoGeneration &&
            !view.Closing).ToArray())
            window.Window.Close();
        TryRestoreVideoPreferences();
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
            model?.Limits??VideoPolicyLimits.None,preferences.ExperiencePreset,VideoPresetRequiresReconnect(preferences));
        if(videoMenuState==state)return;videoMenuState=state;
        sessionToolbar.SetVideoSettings(state.Item1,state.Item3,state.Item2,settingsCodec==MediaCodec.H264,ChangeVideoSettings,
            preferences.AutomaticVideoQuality,SetAutomaticVideoQuality, allowVideoScaling ? ChangeVideoResolution : null, state.Item6,
            new(state.Item7, state.Item8, ChangeSessionPreset,
                preset => VideoPresetRequiresReconnect(VideoExperiencePresets.Apply(preferences, preset))));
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
        preferences = preferences with { VideoMaximumHeight = maximumHeight, AutomaticVideoQuality = false };
        automaticQuality = new(); videoMenuState = null;
        ApplyVideoPreferenceValues(); SavePreferences();
        RequestVideoSettings(model.Current.FramesPerSecond, model.Current.Bitrate, maximumHeight);
    }
    void RequestVideoSettings(int fps,int bitrate,int? maximumHeight=null)
    {
        var model=videoSettingsSession;if(model is null||!model.Ready||session is null||session.IsCancellationRequested)return;
        if(settingsCodec!=MediaCodec.H264)bitrate=model.Current.Bitrate;
        if (allowVideoScaling && preferences.AutomaticVideoQuality && preferences.VideoMaximumHeight is int cap)
            maximumHeight = Math.Min(maximumHeight ?? cap, cap);
        if(fps!=model.Current.FramesPerSecond||bitrate!=model.Current.Bitrate||maximumHeight!=model.Current.MaximumHeight)
        {
            var request=model.Request(fps,bitrate,maximumHeight);
            model.BindRequestSequence(++sequence);
            if(!outgoing.TryWrite(new(VideoSettingsProtocol.RequestKind,sequence,VideoVersion:VideoSettingsProtocol.Version,VideoSettings:request)))session.Cancel();
        }
        fileClient?.SetLinkRateCeiling(preferences.AutomaticVideoQuality ? FileTransferClient.LinkRateForVideoBitrate(bitrate) : 0);
        RefreshVideoSettingsMenu();
    }
    void SetAutomaticVideoQuality(bool enabled)
    {
        autoConnectionQuality.IsChecked=enabled; // Same save/apply path as the Advanced checkbox.
    }
    void AutomaticVideoModeChanged()
    {
        automaticQuality=new(preferences.AutomaticQualityPreference);videoMenuState=null;restoreVideoPreferences=true;
        TryRestoreVideoPreferences();
        RefreshVideoSettingsMenu();
    }
    void TryRestoreVideoPreferences()
    {
        if (!restoreVideoPreferences || videoSettingsSession is not { Ready: true } model || settingsCodec is null) return;
        restoreVideoPreferences = false;
        var target = preferences.AutomaticVideoQuality
            ? AutomaticVideoQuality.Initial(preferences.FramesPerSecond, preferences.Bitrate, model.Current.Generation, AllowAutomaticScaling, preferences.AutomaticQualityPreference)
            : new VideoSettings(preferences.FramesPerSecond, preferences.Bitrate, model.Current.Generation,
                allowVideoScaling ? preferences.VideoMaximumHeight : null);
        RequestVideoSettings(target.FramesPerSecond, target.Bitrate, target.MaximumHeight);
    }
    void ObserveAutomaticVideoQuality(ConnectionQualitySample sample)
    {
        if(!preferences.AutomaticVideoQuality||restoreVideoPreferences||videoSettingsSession is not { Ready:true } model||settingsCodec is null)return;
        var target=automaticQuality.Observe(sample,model.Current,preferences.FramesPerSecond,preferences.Bitrate,AllowAutomaticScaling);
        if(target is not null)RequestVideoSettings(target.FramesPerSecond,target.Bitrate,target.MaximumHeight);
    }
    bool ReceiveVideoSettings(Packet packet,CancellationToken ct)
    {
        var model=videoSettingsSession;
        if(model is null)throw new InvalidDataException("Invalid video settings state");
        bool refreshKeyFrame = model.Receive(packet);
        Dispatcher.BeginInvoke(()=>{if(!ReferenceEquals(videoSettingsSession,model)||ct.IsCancellationRequested)return;RefreshVideoSettingsMenu();_=RefreshVideoSettingsAfterCooldown(model,ct);});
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
                RefreshVideoSettingsMenu();
            }
        }
        catch (OperationCanceledException) { }
    }
}
