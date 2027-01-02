using System.IO;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed class QualityClock : TimeProvider
    {
        private long _value;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _value;
        public void Advance() => _value += 1100;
    }
    internal static void VerifyAutomaticQuality(Application app, string fixtures)
    {
        var window = new ViewerWindow { ShowActivated = false };
        int checks = 0;
        void Check(bool value) { if (!value) throw new IOException($"Automatic quality UI check {checks + 1}"); checks++; }
        window.Loaded += async (_, _) =>
        {
            using var lifetime = new CancellationTokenSource();
            try
            {
                string fixtureDirectory = Path.Combine(Path.GetFullPath(fixtures), Guid.NewGuid().ToString("N"));
                var store = new ViewerPreferencesStore(Path.Combine(fixtureDirectory, "viewer.json"));
                window._preferencesStore = store;
                Check(store.Load() is { ExperiencePreset: VideoExperiencePreset.Office, AutomaticVideoQuality: true });
                Check(store.Load() is { VideoGopSeconds: 120, QsvIntraRefresh: true, NetworkRecommendations: true });
                window.qsvIntraRefresh.IsChecked = false;
                window.networkRecommendations.IsChecked = false;
                window.videoGopSeconds.SelectedValue = 60;
                await window._preferencesOperation;
                Check(store.Load() is { VideoGopSeconds: 60, QsvIntraRefresh: false, NetworkRecommendations: false });
                window.networkRecommendations.IsChecked = true;
                window.experiencePreset.SelectedValue = VideoExperiencePreset.Office;
                foreach (var (index, codec) in new[] { (1, VideoCodecPreference.Av1), (2, VideoCodecPreference.Hevc), (3, VideoCodecPreference.H264) })
                {
                    window.pictureMode.SelectedIndex = index;
                    await window._preferencesOperation;
                    Check(store.Load().CodecPreference == codec);
                }
                window.pictureMode.SelectedIndex = 6;
                window.experiencePreset.SelectedValue = VideoExperiencePreset.TextClarity;
                Check(window._preferences.CodecPreference == VideoCodecPreference.Auto && window.pictureMode.SelectedIndex == 5);
                Check(window._preferences is { ExperiencePreset: VideoExperiencePreset.TextClarity, H264444: true, Hevc444: false, HybridTextRefinement: false, Bitrate: 16_000_000, Zoom: 100 });
                window.experiencePreset.SelectedValue = VideoExperiencePreset.Motion;
                Check(window._preferences is { H264444: false, FramesPerSecond: 60, Bitrate: 30_000_000,
                    EncoderPreference: VideoEncoderPreference.HardwarePreferred, VideoRateControl: VideoRateControlPreference.Auto });
                window.experiencePreset.SelectedValue = VideoExperiencePreset.Compatibility;
                Check(window._preferences is { Gpu: false, DecodeMode: VideoDecodeMode.Software,
                    EncoderPreference: VideoEncoderPreference.SoftwareOnly, VideoMaximumHeight: 1080 });
                window.videoGopSeconds.SelectedValue = 4;
                Check(window._preferences is { ExperiencePreset: VideoExperiencePreset.Custom, VideoGopSeconds: 4 });
                window.videoRateControl.SelectedIndex = (int)VideoRateControlPreference.ConstantQuality;
                window.videoQualityQp.SelectedValue = 28;
                Check(window._preferences is { ExperiencePreset: VideoExperiencePreset.Custom, VideoQualityQp: 28 });
                window.videoRateControl.SelectedIndex = (int)VideoRateControlPreference.Auto;
                Check(window._preferences.VideoQualityQp == 0 && !window.videoQualityQp.IsEnabled);
                window.videoMaximumHeight.SelectedValue = 1440;
                Check(window._preferences is { ExperiencePreset: VideoExperiencePreset.Custom, VideoMaximumHeight: 1440,
                    DecodeMode: VideoDecodeMode.Software });
                window.experiencePreset.SelectedValue = VideoExperiencePreset.LowBandwidth;
                await window._preferencesOperation;
                Check(store.Load() is { ExperiencePreset: VideoExperiencePreset.LowBandwidth, FramesPerSecond: 15,
                    Bitrate: 2_000_000, VideoMaximumHeight: 720, VideoGopSeconds: 120, QsvIntraRefresh: true, HybridTextRefinement: true, AutomaticVideoQuality: true });
                window.experiencePreset.SelectedValue = VideoExperiencePreset.Office;
                window.SetOptionsExpanded(true); window.connectionOptions.SelectedIndex = 2;
                window.videoFrameRate.SelectedValue = 144; window.videoBitrate.SelectedValue = 100_000_000;
                window.videoEncoderPreference.SelectedIndex = (int)VideoEncoderPreference.SoftwareOnly;
                window.autoConnectionQuality.IsChecked = true;
                await window._preferencesOperation;
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Check(window.videoFrameRate.IsVisible && window.autoConnectionQuality.IsVisible);
                Check(store.Load() is { FramesPerSecond:144, Bitrate:100_000_000, AutomaticVideoQuality:true });
                window.automaticQualityPreference.SelectedIndex = (int)AutomaticQualityPreference.Bandwidth;
                window.automaticResolutionReduction.IsChecked = false;
                await window._preferencesOperation;
                Check(store.Load() is { AutomaticQualityPreference: AutomaticQualityPreference.Bandwidth, AutomaticResolutionReduction: false });
                window.automaticQualityPreference.SelectedIndex = (int)AutomaticQualityPreference.Smoothness;
                window.automaticResolutionReduction.IsChecked = true;
                var capped = window._preferences with { VideoMaximumHeight = 720 };
                Check(PreferredVideoSettings(capped, 1, true, out int? adaptiveHeight) is
                    { FramesPerSecond: 30, Bitrate: 8_000_000, MaximumHeight: 720 } && adaptiveHeight == 1080);
                Check(PreferredVideoSettings(capped, 1, false, out adaptiveHeight).MaximumHeight is null && adaptiveHeight is null);
                var devices = new SavedComputerStore(Path.Combine(fixtureDirectory, "devices.json"));
                devices.Update(_ => new(SavedComputerStore.CurrentFormat, [
                    new(Guid.NewGuid(), "Software encoder", new("127.0.0.1", 45830), null, "", window._preferences, null, false, DateTimeOffset.UtcNow)
                ]));
                Check(devices.Load()?.Entries.Single().Preferences.EncoderPreference == VideoEncoderPreference.SoftwareOnly);
                var clock = new QualityClock(); var host = new HostVideoSettings(clock);
                window._session = lifetime; window._settingsCodec = MediaCodec.H264;
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock);
                MediaFrame Frame(int generation) => new(MediaCodec.H264, 1, 0, 1, 1, true, false, 0, 0, [], [1], VideoGeneration:generation);
                window.VideoSettingsPresented(Frame(1));
                Check(!window._restoreVideoPreferences && window._outgoing.Depth == 0); // Initial 30/8, within saved caps.
                window.ShowConnectedView(true); window.RefreshVideoSettingsMenu();
                Check(window._sessionToolbar!.VideoSettingsAction.Items.Count == 4);
                ConnectionQualitySample Sample(int i, double rtt) => new(i * 5, rtt, i * 100, i * 1_000_000, 0, 0);
                window.ObserveAutomaticVideoQuality(Sample(0,20)); window.ObserveAutomaticVideoQuality(Sample(1,150));
                Check(window._outgoing.Depth == 0);
                window.ObserveAutomaticVideoQuality(Sample(2,150));
                Check(window._outgoing.TryRead(out var command) && command?.VideoSettings is { FramesPerSecond:22, Bitrate:6_000_000, Generation:1 });
                host.Request(command!);
                window.ObserveAutomaticVideoQuality(Sample(3,150)); Check(window._outgoing.Depth == 0); // Pending barrier.
                window.ReceiveVideoSettings(host.Commit(host.Pending!), lifetime.Token);
                window.VideoSettingsPresented(Frame(2)); clock.Advance();
                Check(window._videoSettingsSession.Ready && window._videoSettingsSession.Current == host.Current);
                Check(window._preferences is { FramesPerSecond:144, Bitrate:100_000_000, AutomaticVideoQuality:true });
                Check(Equals(window.videoFrameRate.SelectedValue,144) && Equals(window.videoBitrate.SelectedValue,100_000_000));
                window.RefreshVideoSettingsMenu();
                var fps = (MenuItem)window._sessionToolbar.VideoSettingsAction.Items[0];
                fps.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"60 FPS")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is { FramesPerSecond:60, Bitrate:6_000_000, Generation:2 });
                await window._preferencesOperation;
                Check(store.Load() is { FramesPerSecond:60, Bitrate:6_000_000, AutomaticVideoQuality:false });
                Check(window.autoConnectionQuality.IsChecked == false && Equals(window.videoFrameRate.SelectedValue,60));
                window._allowVideoScaling = true;
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window.ReduceVideoAfterStall(20);
                Check(window._outgoing.Depth == 0); // Preserve manual quality.
                window._videoMenuState = null;
                window.RefreshVideoSettingsMenu();
                var resolution = (MenuItem)window._sessionToolbar.VideoSettingsAction.Items[2];
                resolution.Items.OfType<MenuItem>().Single(item => Equals(item.Header,"720p"))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is { MaximumHeight: 720, Generation: 1 });
                await window._preferencesOperation;
                Check(store.Load() is { VideoMaximumHeight: 720, AutomaticVideoQuality: false });
                window._videoSettingsSession = null;
                window.autoConnectionQuality.IsChecked = true;
                window.ObserveAutomaticVideoQuality(Sample(20,2000)); Check(window._outgoing.Depth == 0); // Older Host.
                window.EndVideoSettings(); Check(window._videoSettingsSession is null);
                window._preferences = VideoExperiencePresets.Apply(window._preferences, VideoExperiencePreset.LowBandwidth);
                window._settingsCodec = MediaCodec.H264;
                window._allowVideoScaling = true;
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window.RequestVideoSettings(15, 2_000_000, 1080);
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is { MaximumHeight: 720 });
                window.EndVideoSettings();
                window._preferences = VideoExperiencePresets.Apply(window._preferences, VideoExperiencePreset.Office) with
                {
                    AutomaticQualityPreference = AutomaticQualityPreference.Bandwidth,
                    AutomaticResolutionReduction = false
                };
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock);
                window._settingsCodec = MediaCodec.H264;
                window._allowVideoScaling = true;
                window._videoSettingsSession.Presented(Frame(1));
                window.AutomaticVideoModeChanged();
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is { Bitrate: 4_000_000, MaximumHeight: null });
                window.EndVideoSettings();
                window._allowVideoScaling = true;
                window._settingsCodec = MediaCodec.H264;
                window._preferences = window._preferences with { AutomaticResolutionReduction = true, VideoMaximumHeight = null };
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window.ReduceVideoAfterStall(20);
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { FramesPerSecond: 22, Bitrate: 4_000_000, MaximumHeight: 720 });
                window.ReduceVideoAfterStall(40);
                Check(window._outgoing.Depth == 0);
                window.EndVideoSettings();
                window._allowVideoScaling = true;
                window._settingsCodec = MediaCodec.H264;
                window._videoSettingsSession = new(new(22, 2_000_000, 1, 720), clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window._followWindowResolution = true;
                window._windowResolutionLimit = 720;
                window._automaticResolutionLimit = 1080;
                window.SetFollowWindowResolution(false);
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { FramesPerSecond: 22, Bitrate: 2_000_000, MaximumHeight: 1080, Generation: 1 });
                window.EndVideoSettings();

                window._preferences = window._preferences with { AutomaticQualityPreference = AutomaticQualityPreference.Smoothness };
                window._allowVideoScaling = true;
                window._settingsCodec = MediaCodec.H264;
                var followed = new VideoSettings(30, 8_000_000, 1, 720);
                var followedHost = new HostVideoSettings(clock, initialRequest: followed);
                window._videoSettingsSession = new(followed, clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window._followWindowResolution = true;
                window._windowResolutionLimit = 720;
                window._automaticResolutionLimit = 1080;
                window.ObserveAutomaticVideoQuality(Sample(0, 20));
                window.ObserveAutomaticVideoQuality(Sample(1, 150));
                window.ObserveAutomaticVideoQuality(Sample(2, 150));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { FramesPerSecond: 22, Bitrate: 6_000_000, MaximumHeight: 720, Generation: 1 });
                followedHost.Request(command!);
                window.ReceiveVideoSettings(followedHost.Commit(followedHost.Pending!), lifetime.Token);
                window.VideoSettingsPresented(Frame(2));
                clock.Advance();
                window.SetFollowWindowResolution(false);
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { FramesPerSecond: 22, Bitrate: 6_000_000, MaximumHeight: 1080, Generation: 2 });
                window.EndVideoSettings();

                window._allowVideoScaling = true;
                window._settingsCodec = MediaCodec.H264;
                window._videoSettingsSession = new(new(30, 8_000_000, 1, 1080), clock, allowScaling: true);
                window._videoSettingsSession.Presented(Frame(1));
                window._sessionToolbar.SetEncoderStatus(1, new(MediaCodec.H264, false, "Software MFT", 1920, 1080, 1,
                    15, 8_000_000, EncoderRateMode.ConstantBitrate, 90, EncoderFallbackReason.None, SoftwarePacingLimited: true));
                window._sessionToolbar.SetMediaPath(Frame(1) with { Sequence = 1, Width = 1920, Height = 1080 }, false);
                window.ObserveAutomaticVideoQuality(Sample(0, 20));
                window.ObserveAutomaticVideoQuality(Sample(1, 20));
                Check(window._outgoing.Depth == 0);
                window.ObserveAutomaticVideoQuality(Sample(2, 20));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { FramesPerSecond: 30, Bitrate: 8_000_000, MaximumHeight: 720, Generation: 1 });
                window.EndVideoSettings();
                // Exercise the desktop adapter against the real settings ACK and presentation barrier.
                var initial = new VideoSettings(30, 30_000_000, 1, 1440);
                var recoveryHost = new HostVideoSettings(clock, initialRequest: initial);
                window._videoSettingsSession = new(initial, clock, allowScaling: true);
                window._settingsCodec = MediaCodec.Hevc;
                window._allowVideoScaling = true;
                window._preferences = window._preferences with { AutomaticVideoQuality = false,
                    AutomaticResolutionReduction = false, VideoMaximumHeight = 1440, Bitrate = 30_000_000, FramesPerSecond = 30 };
                window._videoSettingsSession.Presented(Frame(1));
                window.ProtectLargeVideoFrames(0);
                window.ProtectLargeVideoFrames(1);
                Check(!window._qualityRecovery.Active && window._outgoing.Depth == 0);
                window._preferences = window._preferences with { AutomaticResolutionReduction = true };
                window.ProtectLargeVideoFrames(2);
                Check(!window._qualityRecovery.Active);
                window.ProtectLargeVideoFrames(3);
                Check(window._qualityRecovery.Active);
                void CommitRecovery(int height, int bitrate)
                {
                    Check(window._outgoing.TryRead(out var request) &&
                        request?.VideoSettings?.MaximumHeight == height && request.VideoSettings.Bitrate == bitrate);
                    recoveryHost.Request(request!);
                    window.ReceiveVideoSettings(recoveryHost.Commit(recoveryHost.Pending!), lifetime.Token);
                    window.VideoSettingsPresented(Frame(recoveryHost.Current.Generation) with { Codec = MediaCodec.Hevc });
                    clock.Advance();
                }
                CommitRecovery(1080, 5_000_000);
                window.ProtectLargeVideoFrames(4);
                CommitRecovery(720, 4_000_000);
                void Healthy(int second) => window.ObserveAutomaticVideoQuality(new(second, 30, second * 10,
                    second * 10000L, 0, 0, HostSend: new((ulong)second * 100, 0), UsesDatagramVideo: true));
                foreach (int second in new[] { 9, 14, 19, 24 }) Healthy(second);
                window.PumpQualityRecovery(24);
                CommitRecovery(1080, 5_000_000);
                foreach (int second in new[] { 25, 30, 35, 40 }) Healthy(second);
                window.PumpQualityRecovery(40);
                CommitRecovery(1440, 6_000_000);
                window.ProtectLargeVideoFrames(41);
                CommitRecovery(1080, 5_000_000);
                foreach (int second in new[] { 46, 51, 56, 61 }) Healthy(second);
                window.PumpQualityRecovery(61);
                Check(window._outgoing.Depth == 0 && window._preferences.Bitrate == 30_000_000);
                window.ChangeVideoResolution(720);
                Check(!window._qualityRecovery.Active);
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings?.MaximumHeight == 720);
                window.EndVideoSettings();
                // A locked console declines resolution changes even when the relay offer had a cap.
                window._settingsCodec = MediaCodec.H264;
                window._preferences = window._preferences with { VideoMaximumHeight = 1440, Bitrate = 4_000_000 };
                window._videoSettingsSession = new(new(15, 1_500_000, 1), clock, allowScaling: false);
                window._videoSettingsSession.Presented(Frame(1));
                window._relayBudget = new(clock);
                for (int i = 0; i < 5; i++) clock.Advance();
                window.RestoreRelayQuality();
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings is
                    { Bitrate: 4_000_000, MaximumHeight: null });
                window.EndVideoSettings();
                window._settingsCodec = MediaCodec.Hevc;
                window._sessionVideoPreferences = window._preferences = ViewerPreferences.OfficeDefaults;
                window._videoSettingsSession = new(VideoSettingsProtocol.Default, clock);
                window._videoSettingsSession.Presented(Frame(1));
                window._refreshAdvisor = new(clock);
                var refreshHost = new HostVideoSettings(clock);
                for (int i = 0; i <= 3; i++) window.ObserveRefreshSuggestion(Sample(i, 260));
                Check(window.refreshSuggestion.Visibility == Visibility.Visible && window._outgoing.Depth == 0);
                window.applyRefreshSuggestion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings?.Refresh == NetworkRefresh.Weak);
                refreshHost.Request(command!);
                window.ReceiveVideoSettings(refreshHost.Commit(refreshHost.Pending!), lifetime.Token);
                window.VideoSettingsPresented(Frame(2) with { Codec = MediaCodec.Hevc });
                clock.Advance();
                for (int i = 4; i <= 22; i++) window.ObserveRefreshSuggestion(Sample(i, 20));
                Check(window.refreshSuggestion.Visibility == Visibility.Visible && window._outgoing.Depth == 0);
                window.applyRefreshSuggestion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window._outgoing.TryRead(out command) && command?.VideoSettings?.Refresh == NetworkRefresh.Stable);
                Check(window._preferences == ViewerPreferences.OfficeDefaults);
                window.EndVideoSettings();
                Check(window.refreshSuggestion.Visibility == Visibility.Collapsed);
                Console.WriteLine($"PASS {checks} automatic quality WPF/state checks: Advanced controls/save, bounded auto request, ACK/keyframe/pending barrier, unchanged saved caps, toolbar manual override, old Host and teardown; synthetic metrics, no bandwidth claim");
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { lifetime.Cancel(); window._session = null; window.ShowConnectedView(false); window.Close(); }
        };
        app.Run(window);
    }
}
