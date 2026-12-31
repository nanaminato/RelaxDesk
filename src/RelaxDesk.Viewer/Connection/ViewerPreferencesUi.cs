using RelaxDesk.SharedUI;
using System.IO;
using System.Windows.Controls;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Session;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ViewerPreferences _preferences = new();
    private ViewerPreferencesStore? _preferencesStore;
    private bool _loadingPreferences;
    private Task _preferencesOperation = Task.CompletedTask;
    private System.Windows.UIElement? _autoCodecPriorityContainer, _chromaBackendContainer, _encoderPreferenceContainer;

    private void ConfigurePreferences()
    {
        if (!App.VerificationMode && !_managedComputer)
        {
            _preferencesStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "preferences", "viewer.json"));
            DiagnosticLogToggle.Bind(diagnosticLogging, DiagnosticLogSetting.Viewer);
        }
        try { if (_preferencesStore is not null) _preferences = _preferencesStore.Load(); }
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
            if (_loadingPreferences || experiencePreset.SelectedValue is not VideoExperiencePreset preset) return;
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
        pictureMode.SelectionChanged += (_, _) => { UpdatePictureModeFieldVisibility(); SavePreferences(); };
        autoCodecPriority.SelectionChanged += (_, _) => { UpdatePictureModeFieldVisibility(); SavePreferences(); };
        chromaBackend.SelectionChanged += (_, _) => SavePreferences();
        networkMode.SelectionChanged += (_, _) => SavePreferences();
        predictionParityBudget.SelectionChanged += (_, _) => SavePreferences();
        fileRateLimit.SelectionChanged += (_, _) => SavePreferences();
        clipboardFileLimit.SelectionChanged += (_, _) => SavePreferences();
        videoFrameRate.SelectionChanged += (_, _) => SavePreferences();
        videoBitrate.SelectionChanged += (_, _) => SavePreferences();
        Closing += (_, _) => { SavePreferences(); _preferencesOperation.GetAwaiter().GetResult(); };
    }

    private void ApplyExperiencePreset(VideoExperiencePreset preset)
    {
        _preferences = VideoExperiencePresets.Apply(_preferences, preset);
        bool connected = _videoSettingsSession is not null && _settingsCodec is not null;
        if (preset != VideoExperiencePreset.Custom) ApplyPreferences(applyViewport: !connected);
        if (connected && CurrentViewport.Zoom != _preferences.Zoom) SetViewportZoom(_preferences.Zoom);
        else SavePreferences();
    }

    private CheckBox[] PreferenceChecks()=>[startFullScreen,gpuRendering,rememberConnections,autoConnectionQuality,automaticResolutionReduction,verticalSync,adaptiveVideoReorder,qsvIntraRefresh,networkRecommendations];

    private void ApplyPreferences(bool applyViewport = true)
    {
        _preferences = VideoExperiencePresets.WithMatchingPreset(_preferences);
        _loadingPreferences = true;
        try
        {
            bool[] values=[_preferences.FullScreen,_preferences.Gpu,_preferences.RememberConnections,_preferences.AutomaticVideoQuality,_preferences.AutomaticResolutionReduction,_preferences.VerticalSync,_preferences.AdaptiveVideoReorder,_preferences.QsvIntraRefresh,_preferences.NetworkRecommendations];
            var controls = PreferenceChecks();
            for (int i = 0; i < controls.Length; i++) controls[i].IsChecked = values[i];
            networkMode.SelectedIndex = _preferences.Network;
            predictionParityBudget.SelectedValue = _preferences.PredictionParityBudgetPercent;
            fileRateLimit.SelectedIndex = _preferences.FileRate;
            if (!clipboardFileLimit.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, _preferences.ClipboardFileLimit)))
                clipboardFileLimit.Items.Add(new ComboBoxItem { Content = _preferences.ClipboardFileLimit.ToString(), Tag = _preferences.ClipboardFileLimit });
            clipboardFileLimit.SelectedValue = _preferences.ClipboardFileLimit;
            videoEncoderPreference.SelectedIndex = (int)_preferences.EncoderPreference;
            automaticQualityPreference.SelectedIndex = (int)_preferences.AutomaticQualityPreference;
            windowsShortcuts.SelectedIndex = (int)_preferences.WindowsShortcuts;
            videoScalingFilter.SelectedIndex = (int)_preferences.ScalingFilter;
            videoDecodeMode.SelectedIndex = (int)_preferences.DecodeMode;
            audioQuality.SelectedIndex = (int)_preferences.AudioQuality;
            pictureMode.SelectedIndex = _preferences.HybridTextRefinement ? 7
                : _preferences.Hevc444 ? 6
                : _preferences.H264444 ? 5
                : _preferences.RgbLossless ? 4
                : _preferences.CodecPreference switch
                {
                    VideoCodecPreference.Av1 => 1,
                    VideoCodecPreference.Hevc => 2,
                    VideoCodecPreference.H264 => 3,
                    _ => 0
                };
            chromaBackend.SelectedIndex = (int)_preferences.ChromaBackend;
            autoCodecPriority.SelectedIndex = (int)_preferences.AutoCodecPriority;
            UpdatePictureModeFieldVisibility();
            ApplyVideoPreferenceValues();
            if (applyViewport) _viewport = new(_preferences.Zoom, 0, 0);
            _microphoneDeviceId = _preferences.MicrophoneDeviceId;
            _microphoneGain = _preferences.MicrophoneGain;
            _microphoneMuted = _preferences.MicrophoneMuted;
        }
        finally { _loadingPreferences = false; }
    }

    private void ConfigureVideoPreferenceChoices()
    {
        foreach (var preset in Enum.GetValues<VideoExperiencePreset>())
            experiencePreset.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = preset }, "Content", $"Viewer.Preset.{preset}"));
        videoMaximumHeight.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Viewer.OriginalResolution"));
        foreach (int height in new[] { 720, 1080, 1440, 2160 })
            videoMaximumHeight.Items.Add(new ComboBoxItem { Content = $"{height}p", Tag = height });
        videoGopSeconds.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        foreach (int seconds in VideoProfile.GopChoices.Skip(1))
            videoGopSeconds.Items.Add(new ComboBoxItem { Tag = seconds, Content = $"{seconds} s" });
        videoQualityQp.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        for (int qp = 1; qp <= 51; qp++) videoQualityQp.Items.Add(new ComboBoxItem { Tag = qp, Content = qp });
        foreach (int fps in new[] { 15, 30, 60, 120, 144 })
            videoFrameRate.Items.Add(new ComboBoxItem { Content = $"{fps} FPS",Tag = fps });
        foreach (int rate in VideoBitrateChoices.BitsPerSecond)
            videoBitrate.Items.Add(new ComboBoxItem { Content = VideoBitrateChoices.Label(rate), Tag = rate });
        clipboardFileLimit.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 128 }, "Content", "Viewer.ClipboardFileLimitDefault"));
        foreach (int limit in new[] { 256, 512, 1024 })
            clipboardFileLimit.Items.Add(new ComboBoxItem { Content = limit.ToString(), Tag = limit });
        predictionParityBudget.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Viewer.PredictionParityOff"));
        predictionParityBudget.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 3 }, "Content", "Viewer.PredictionParity3"));
        predictionParityBudget.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 6 }, "Content", "Viewer.PredictionParity6"));
    }

    private void ApplyVideoPreferenceValues()
    {
        bool previousLoading = _loadingPreferences; _loadingPreferences = true;
        try
        {
            void Select(ComboBox combo, int value, string label)
            {
                if (!combo.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, value)))
                    combo.Items.Add(new ComboBoxItem { Content = label,Tag = value });
                combo.SelectedValue = value;
            }
            experiencePreset.SelectedValue = _preferences.ExperiencePreset;
            videoGopSeconds.SelectedValue = _preferences.VideoGopSeconds;
            videoRateControl.SelectedIndex = (int)_preferences.VideoRateControl;
            videoQualityQp.SelectedValue = _preferences.VideoQualityQp;
            videoQualityQp.IsEnabled = _preferences.VideoRateControl == VideoRateControlPreference.ConstantQuality;
            videoMaximumHeight.SelectedValue = _preferences.VideoMaximumHeight ?? 0;
            Select(videoFrameRate, _preferences.FramesPerSecond, $"{_preferences.FramesPerSecond} FPS");
            Select(videoBitrate, _preferences.Bitrate, VideoBitrateChoices.Label(_preferences.Bitrate));
            autoConnectionQuality.IsChecked = _preferences.AutomaticVideoQuality;
        }
        finally { _loadingPreferences = previousLoading; }
    }

    private void SavePreferences()
    {
        if (_loadingPreferences) return;
        var previousShortcuts = _preferences.WindowsShortcuts;
        bool wasAutomatic = _preferences.AutomaticVideoQuality;
        var previousAutomaticPolicy = (_preferences.AutomaticQualityPreference, _preferences.AutomaticResolutionReduction);
        var rateControl = videoRateControl.SelectedIndex >= 0
            ? (VideoRateControlPreference)videoRateControl.SelectedIndex : _preferences.VideoRateControl;
        _preferences = _preferences with
        {
            FullScreen = startFullScreen.IsChecked == true, Gpu = gpuRendering.IsChecked == true,
            RememberConnections = rememberConnections.IsChecked == true, Network = Math.Max(0, networkMode.SelectedIndex),
            FileRate = Math.Max(0, fileRateLimit.SelectedIndex),
            ClipboardFileLimit = clipboardFileLimit.SelectedValue is int fileLimit ? fileLimit : _preferences.ClipboardFileLimit,
            Zoom = CurrentViewport.Zoom,
            FramesPerSecond = videoFrameRate.SelectedValue is int fps ? fps : _preferences.FramesPerSecond,
            Bitrate = videoBitrate.SelectedValue is int bitrate ? bitrate : _preferences.Bitrate,
            VideoMaximumHeight = videoMaximumHeight.SelectedValue is int height ? height == 0 ? null : height : _preferences.VideoMaximumHeight,
            EncoderPreference = videoEncoderPreference.SelectedIndex >= 0 ? (VideoEncoderPreference)videoEncoderPreference.SelectedIndex : _preferences.EncoderPreference,
            VideoRateControl = rateControl,
            VideoQualityQp = rateControl == VideoRateControlPreference.ConstantQuality && videoQualityQp.SelectedValue is int qp ? qp : 0,
            QsvIntraRefresh = qsvIntraRefresh.IsChecked == true,
            NetworkRecommendations = networkRecommendations.IsChecked == true,
            VideoGopSeconds = videoGopSeconds.SelectedValue is int gop ? gop : _preferences.VideoGopSeconds,
            WindowsShortcuts = windowsShortcuts.SelectedIndex >= 0 ? (WindowsShortcutMode)windowsShortcuts.SelectedIndex : previousShortcuts,
            VerticalSync = verticalSync.IsChecked == true,
            ScalingFilter = videoScalingFilter.SelectedIndex >= 0 ? (VideoScalingFilter)videoScalingFilter.SelectedIndex : _preferences.ScalingFilter,
            DecodeMode = videoDecodeMode.SelectedIndex >= 0 ? (VideoDecodeMode)videoDecodeMode.SelectedIndex : _preferences.DecodeMode,
            AudioQuality = audioQuality.SelectedIndex >= 0 ? (SystemAudioQuality)audioQuality.SelectedIndex : _preferences.AudioQuality,
            CodecPreference = pictureMode.SelectedIndex switch
            {
                1 => VideoCodecPreference.Av1,
                2 => VideoCodecPreference.Hevc,
                3 => VideoCodecPreference.H264,
                _ => VideoCodecPreference.Auto
            },
            RgbLossless = pictureMode.SelectedIndex == 4,
            H264444 = pictureMode.SelectedIndex == 5,
            Hevc444 = pictureMode.SelectedIndex == 6,
            HybridTextRefinement = pictureMode.SelectedIndex == 7,
            ChromaBackend = chromaBackend.SelectedIndex >= 0 ? (ChromaBackendPreference)chromaBackend.SelectedIndex : _preferences.ChromaBackend,
            AutoCodecPriority = autoCodecPriority.SelectedIndex >= 0 ? (AutoCodecPriority)autoCodecPriority.SelectedIndex : _preferences.AutoCodecPriority,
            AutomaticQualityPreference = automaticQualityPreference.SelectedIndex >= 0 ? (AutomaticQualityPreference)automaticQualityPreference.SelectedIndex : _preferences.AutomaticQualityPreference,
            AutomaticResolutionReduction = automaticResolutionReduction.IsChecked == true,
            AutomaticVideoQuality = autoConnectionQuality.IsChecked == true,
            AdaptiveVideoReorder = adaptiveVideoReorder.IsChecked == true,
            PredictionParityBudgetPercent = predictionParityBudget.SelectedValue is int parityBudget ? parityBudget : _preferences.PredictionParityBudgetPercent,
            MicrophoneDeviceId = _microphoneDeviceId, MicrophoneGain = _microphoneGain, MicrophoneMuted = _microphoneMuted
        };
        _preferences = VideoExperiencePresets.WithMatchingPreset(_preferences);
        if (!Equals(experiencePreset.SelectedValue, _preferences.ExperiencePreset))
        {
            _loadingPreferences = true;
            try { experiencePreset.SelectedValue = _preferences.ExperiencePreset; }
            finally { _loadingPreferences = false; }
        }
        if (previousShortcuts != _preferences.WindowsShortcuts) ReleaseHeldInputs();
        if (wasAutomatic != _preferences.AutomaticVideoQuality || _preferences.AutomaticVideoQuality &&
            previousAutomaticPolicy != (_preferences.AutomaticQualityPreference, _preferences.AutomaticResolutionReduction))
            AutomaticVideoModeChanged();
        if (_appliedDevicePreferences is { } applied && applied != _preferences)
        {
            _appliedDevicePreferences = _preferences;
            ManagedPreferencesChanged?.Invoke(applied, _preferences);
        }
        if (_preferencesStore is not { } store) return;
        var snapshot = _preferences;
        // Serialize writes off the Dispatcher and let the final close flush them.
        _preferencesOperation = _preferencesOperation.ContinueWith(_ =>
        {
            try { store.Save(snapshot); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
            { ViewerSessionLog.Record("viewer-preferences-save-failed", new IOException("Viewer preferences unavailable")); }
        }, TaskScheduler.Default);
    }

    private void UpdatePictureModeFieldVisibility()
    {
        int mode = pictureMode.SelectedIndex;
        bool showAutoPriority = mode is 0 or 7;
        bool showChromaBackend = mode is 5 or 6 ||
            (mode == 0 && autoCodecPriority.SelectedIndex == (int)AutoCodecPriority.HighChromaFirst);
        bool showEncoder = mode is not (4 or 5 or 6);

        (_autoCodecPriorityContainer ?? autoCodecPrioritySection).Visibility =
            showAutoPriority ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        (_chromaBackendContainer ?? chromaBackendSection).Visibility =
            showChromaBackend ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        (_encoderPreferenceContainer ?? encoderPreferenceSection).Visibility =
            showEncoder ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    }
}
