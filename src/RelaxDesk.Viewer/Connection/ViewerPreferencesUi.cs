using RelaxDesk.Core;
using RelaxDesk.SharedUI;
using System.IO;
using System.Windows.Controls;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    ViewerPreferences preferences = new();
    ViewerPreferencesStore? preferencesStore;
    bool loadingPreferences;
    Task preferencesOperation = Task.CompletedTask;

    void ConfigurePreferences()
    {
        if (!App.VerificationMode && !managedComputer)
        {
            preferencesStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "preferences", "viewer.json"));
            DiagnosticLogToggle.Bind(diagnosticLogging, DiagnosticLogSetting.Viewer);
        }
        try { if (preferencesStore is not null) preferences = preferencesStore.Load(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException)
        { LocalizedText.Bind(status,"Text","Ui.ViewerPreferencesUi.Text294"); }
        ConfigureVideoPreferenceChoices();
        ApplyPreferences();
        foreach (var check in PreferenceChecks())
        {
            check.Checked += (_, _) => SavePreferences();
            check.Unchecked += (_, _) => SavePreferences();
        }
        experiencePreset.SelectionChanged += (_, _) =>
        {
            if (loadingPreferences || experiencePreset.SelectedValue is not VideoExperiencePreset preset) return;
            ApplyExperiencePreset(preset);
        };
        videoMaximumHeight.SelectionChanged += (_, _) => SavePreferences();
        videoRateControl.SelectionChanged += (_, _) =>
        {
            videoQualityQp.IsEnabled = videoRateControl.SelectedIndex == (int)VideoRateControlPreference.ConstantQuality;
            SavePreferences();
        };
        videoQualityQp.SelectionChanged += (_, _) => SavePreferences();
        videoGopSeconds.SelectionChanged += (_, _) => SavePreferences();
        videoEncoderPreference.SelectionChanged += (_, _) => SavePreferences();
        automaticQualityPreference.SelectionChanged += (_, _) => SavePreferences();
        videoScalingFilter.SelectionChanged += (_, _) => SavePreferences();
        windowsShortcuts.SelectionChanged += (_, _) => SavePreferences();
        videoDecodeMode.SelectionChanged += (_, _) => SavePreferences();
        audioQuality.SelectionChanged += (_, _) => SavePreferences();
        pictureMode.SelectionChanged += (_, _) => SavePreferences();
        networkMode.SelectionChanged += (_, _) => SavePreferences();
        fileRateLimit.SelectionChanged += (_, _) => SavePreferences();
        videoFrameRate.SelectionChanged += (_, _) => SavePreferences();
        videoBitrate.SelectionChanged += (_, _) => SavePreferences();
        Closing += (_, _) => { SavePreferences(); preferencesOperation.GetAwaiter().GetResult(); };
    }

    void ApplyExperiencePreset(VideoExperiencePreset preset)
    {
        preferences = VideoExperiencePresets.Apply(preferences, preset);
        bool connected = videoSettingsSession is not null && settingsCodec is not null;
        if (preset != VideoExperiencePreset.Custom) ApplyPreferences(applyViewport: !connected);
        if (connected && CurrentViewport.Zoom != preferences.Zoom) SetViewportZoom(preferences.Zoom);
        else SavePreferences();
    }

    CheckBox[] PreferenceChecks()=>[startFullScreen,gpuRendering,rememberConnections,autoConnectionQuality,automaticResolutionReduction,verticalSync];
    void ApplyPreferences(bool applyViewport = true)
    {
        preferences = VideoExperiencePresets.WithMatchingPreset(preferences);
        loadingPreferences = true;
        try
        {
            bool[] values=[preferences.FullScreen,preferences.Gpu,preferences.RememberConnections,preferences.AutomaticVideoQuality,preferences.AutomaticResolutionReduction,preferences.VerticalSync];
            var controls = PreferenceChecks();
            for (int i = 0; i < controls.Length; i++) controls[i].IsChecked = values[i];
            networkMode.SelectedIndex = preferences.Network; fileRateLimit.SelectedIndex = preferences.FileRate;
            videoEncoderPreference.SelectedIndex = (int)preferences.EncoderPreference;
            automaticQualityPreference.SelectedIndex = (int)preferences.AutomaticQualityPreference;
            windowsShortcuts.SelectedIndex = (int)preferences.WindowsShortcuts;
            videoScalingFilter.SelectedIndex = (int)preferences.ScalingFilter;
            videoDecodeMode.SelectedIndex = (int)preferences.DecodeMode;
            audioQuality.SelectedIndex = (int)preferences.AudioQuality;
            pictureMode.SelectedIndex = preferences.H264444 ? 2 : preferences.RgbLossless ? 1 : 0;
            ApplyVideoPreferenceValues();
            if (applyViewport) viewport = new(preferences.Zoom, 0, 0);
            microphoneDeviceId = preferences.MicrophoneDeviceId;
            microphoneGain = preferences.MicrophoneGain;
            microphoneMuted = preferences.MicrophoneMuted;
        }
        finally { loadingPreferences = false; }
    }
    void ConfigureVideoPreferenceChoices()
    {
        foreach (var preset in Enum.GetValues<VideoExperiencePreset>())
            experiencePreset.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = preset }, "Content", $"Viewer.Preset.{preset}"));
        videoMaximumHeight.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Viewer.OriginalResolution"));
        foreach (int height in new[] { 720, 1080, 1440, 2160 })
            videoMaximumHeight.Items.Add(new ComboBoxItem { Content = $"{height}p", Tag = height });
        videoGopSeconds.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        for (int seconds = 1; seconds <= VideoProfile.MaximumGopSeconds; seconds++)
            videoGopSeconds.Items.Add(new ComboBoxItem { Tag = seconds, Content = $"{seconds} s" });
        videoQualityQp.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        for (int qp = 1; qp <= 51; qp++) videoQualityQp.Items.Add(new ComboBoxItem { Tag = qp, Content = qp });
        foreach (int fps in new[] { 15, 30, 60, 120, 144 })
            videoFrameRate.Items.Add(new ComboBoxItem { Content = $"{fps} FPS",Tag = fps });
        foreach (int rate in VideoBitrateChoices.BitsPerSecond)
            videoBitrate.Items.Add(new ComboBoxItem { Content = VideoBitrateChoices.Label(rate), Tag = rate });
    }
    void ApplyVideoPreferenceValues()
    {
        bool previousLoading = loadingPreferences; loadingPreferences = true;
        try
        {
            void Select(ComboBox combo, int value, string label)
            {
                if (!combo.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, value)))
                    combo.Items.Add(new ComboBoxItem { Content = label,Tag = value });
                combo.SelectedValue = value;
            }
            experiencePreset.SelectedValue = preferences.ExperiencePreset;
            videoGopSeconds.SelectedValue = preferences.VideoGopSeconds;
            videoRateControl.SelectedIndex = (int)preferences.VideoRateControl;
            videoQualityQp.SelectedValue = preferences.VideoQualityQp;
            videoQualityQp.IsEnabled = preferences.VideoRateControl == VideoRateControlPreference.ConstantQuality;
            videoMaximumHeight.SelectedValue = preferences.VideoMaximumHeight ?? 0;
            Select(videoFrameRate, preferences.FramesPerSecond, $"{preferences.FramesPerSecond} FPS");
            Select(videoBitrate, preferences.Bitrate, VideoBitrateChoices.Label(preferences.Bitrate));
            autoConnectionQuality.IsChecked = preferences.AutomaticVideoQuality;
        }
        finally { loadingPreferences = previousLoading; }
    }
    void SavePreferences()
    {
        if (loadingPreferences) return;
        var previousShortcuts = preferences.WindowsShortcuts;
        bool wasAutomatic = preferences.AutomaticVideoQuality;
        var previousAutomaticPolicy = (preferences.AutomaticQualityPreference, preferences.AutomaticResolutionReduction);
        var rateControl = videoRateControl.SelectedIndex >= 0
            ? (VideoRateControlPreference)videoRateControl.SelectedIndex : preferences.VideoRateControl;
        preferences = preferences with
        {
            FullScreen = startFullScreen.IsChecked == true, Gpu = gpuRendering.IsChecked == true,
            RememberConnections = rememberConnections.IsChecked == true, Network = Math.Max(0, networkMode.SelectedIndex),
            FileRate = Math.Max(0, fileRateLimit.SelectedIndex), Zoom = CurrentViewport.Zoom,
            FramesPerSecond = videoFrameRate.SelectedValue is int fps ? fps : preferences.FramesPerSecond,
            Bitrate = videoBitrate.SelectedValue is int bitrate ? bitrate : preferences.Bitrate,
            VideoMaximumHeight = videoMaximumHeight.SelectedValue is int height ? height == 0 ? null : height : preferences.VideoMaximumHeight,
            EncoderPreference = videoEncoderPreference.SelectedIndex >= 0 ? (VideoEncoderPreference)videoEncoderPreference.SelectedIndex : preferences.EncoderPreference,
            VideoRateControl = rateControl,
            VideoQualityQp = rateControl == VideoRateControlPreference.ConstantQuality && videoQualityQp.SelectedValue is int qp ? qp : 0,
            VideoGopSeconds = videoGopSeconds.SelectedValue is int gop ? gop : preferences.VideoGopSeconds,
            WindowsShortcuts = windowsShortcuts.SelectedIndex >= 0 ? (WindowsShortcutMode)windowsShortcuts.SelectedIndex : previousShortcuts,
            VerticalSync = verticalSync.IsChecked == true,
            ScalingFilter = videoScalingFilter.SelectedIndex >= 0 ? (VideoScalingFilter)videoScalingFilter.SelectedIndex : preferences.ScalingFilter,
            DecodeMode = videoDecodeMode.SelectedIndex >= 0 ? (VideoDecodeMode)videoDecodeMode.SelectedIndex : preferences.DecodeMode,
            AudioQuality = audioQuality.SelectedIndex >= 0 ? (SystemAudioQuality)audioQuality.SelectedIndex : preferences.AudioQuality,
            RgbLossless = pictureMode.SelectedIndex == 1,
            H264444 = pictureMode.SelectedIndex == 2,
            AutomaticQualityPreference = automaticQualityPreference.SelectedIndex >= 0 ? (AutomaticQualityPreference)automaticQualityPreference.SelectedIndex : preferences.AutomaticQualityPreference,
            AutomaticResolutionReduction = automaticResolutionReduction.IsChecked == true,
            AutomaticVideoQuality = autoConnectionQuality.IsChecked == true,
            MicrophoneDeviceId = microphoneDeviceId, MicrophoneGain = microphoneGain, MicrophoneMuted = microphoneMuted
        };
        preferences = VideoExperiencePresets.WithMatchingPreset(preferences);
        if (!Equals(experiencePreset.SelectedValue, preferences.ExperiencePreset))
        {
            loadingPreferences = true;
            try { experiencePreset.SelectedValue = preferences.ExperiencePreset; }
            finally { loadingPreferences = false; }
        }
        if (previousShortcuts != preferences.WindowsShortcuts) ReleaseHeldInputs();
        if (wasAutomatic != preferences.AutomaticVideoQuality || preferences.AutomaticVideoQuality &&
            previousAutomaticPolicy != (preferences.AutomaticQualityPreference, preferences.AutomaticResolutionReduction))
            AutomaticVideoModeChanged();
        if (appliedDevicePreferences is { } applied && applied != preferences)
        {
            appliedDevicePreferences = preferences;
            ManagedPreferencesChanged?.Invoke(applied, preferences);
        }
        if (preferencesStore is not { } store) return;
        var snapshot = preferences;
        // Serialize writes off the Dispatcher and let the final close flush them.
        preferencesOperation = preferencesOperation.ContinueWith(_ =>
        {
            try { store.Save(snapshot); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
            { ViewerSessionLog.Record("viewer-preferences-save-failed", new IOException("Viewer preferences unavailable")); }
        }, TaskScheduler.Default);
    }
}
