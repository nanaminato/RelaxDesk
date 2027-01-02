using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Session;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static ComboBox Choice(params string[] options) => new()
    {
        ItemsSource = options, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static ComboBox ViewerChoice(params string[] keys) =>
        Choice(keys.Select(key => Strings.Get("Viewer." + key)).ToArray());

    private static CheckBox Check(string key) => new()
    {
        MinHeight = 20, Margin = new(0, 0, 0, 1),
        Content = new TextBlock { Text = Strings.Get("Viewer." + key), FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap }
    };

    private static Grid Pair(Control left, Control right)
    {
        Grid.SetColumn(right, 2);
        return new Grid { ColumnDefinitions = new("*,12,*"), Children = { left, right } };
    }

    private static StackPanel Field(Control control, string text)
    {
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (control is ComboBox choice)
        {
            var underline = new Border
            {
                Height = 2, Margin = new(1, 0), VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new(1), Background = Brush.Parse("#0078D4"), IsHitTestVisible = false,
                IsVisible = false
            };
            choice.GotFocus += (_, _) => underline.IsVisible = true;
            choice.LostFocus += (_, _) => underline.IsVisible = false;
            control = new Grid { Children = { choice, underline } };
        }
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = text, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap }, control } };
    }

    private static StackPanel Option(Control control, string key) => Field(control, Strings.Get("Viewer." + key));

    private sealed class Numbers(int[] values, Func<int, string> format) : ComboBox
    {
        protected override Type StyleKeyOverride => typeof(ComboBox);

        internal int Value
        {
            get => SelectedItem is ComboBoxItem { Tag: int value } ? value : values[0];
            set
            {
                if (Items.Count == 0) foreach (int item in values) Add(item);
                var selected = Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value));
                SelectedItem = selected ?? Add(value);
            }
        }

        private ComboBoxItem Add(int value)
        {
            var item = new ComboBoxItem { Tag = value, Content = format(value) };
            Items.Add(item);
            return item;
        }
    }

    private readonly ComboBox _preset = ViewerChoice(Enum.GetNames<VideoExperiencePreset>().Select(key => "Preset." + key).ToArray());
    private readonly ComboBox _pictureMode = ViewerChoice("PictureStandard", "PictureAv1", "PictureHevc", "PictureH264",
        "PictureLossless", "PictureH264444", "PictureHevc444", "PictureHybridText");
    private readonly ComboBox _audioQuality = ViewerChoice("AudioQualityAutomatic", "AudioQualitySaver", "AudioQualityStandard",
        "AudioQualityHigh", "AudioQualityLossless");
    private readonly Numbers _resolution = new([0, 720, 1080, 1440, 2160],
        height => height == 0 ? Strings.Get("Viewer.OriginalResolution") : $"{height}p");
    private readonly ComboBox _priority = ViewerChoice(Enum.GetNames<AutoCodecPriority>().Select(key => "AutoCodecPriority." + key).ToArray());
    private readonly ComboBox _chroma = ViewerChoice("ChromaBackendInProcess", "ChromaBackendFfmpeg");
    private readonly Numbers _fps = new([15, 30, 60, 120, 144], fps => $"{fps} FPS");
    private readonly Numbers _bitrate = new(VideoBitrateChoices.BitsPerSecond.ToArray(), VideoBitrateChoices.Label);
    private readonly CheckBox _automatic = Check("AutomaticQuality");
    private readonly ComboBox _adaptivePreference = ViewerChoice("AutomaticSmoothness", "AutomaticBandwidth");
    private readonly CheckBox _reduce = Check("AutomaticResolutionReduction");
    private readonly CheckBox _recommend = Check("NetworkRecommendations");
    private readonly CheckBox _startFull = Check("StartFullScreen");
    private readonly CheckBox _gpu = Check("GpuRendering");
    private readonly ComboBox _encoder = ViewerChoice("DecodeAuto", "DecodeHardware", "DecodeSoftware");
    private readonly CheckBox _vsync = Check("VerticalSync");
    private readonly ComboBox _filter = Choice(Strings.Get("Common.Automatic"), Strings.Get("Viewer.ScalingLinear"),
        Strings.Get("Viewer.ScalingNearestNeighbor"));
    private readonly ComboBox _shortcuts = ViewerChoice("WindowsShortcutsFullScreen", "WindowsShortcutsLocal", "WindowsShortcutsRemote");
    private readonly ComboBox _decoder = ViewerChoice("DecodeAuto", "DecodeHardware", "DecodeSoftware");
    private readonly ComboBox _rate = Choice(Strings.Get("Common.Automatic"), "CBR", Strings.Get("Viewer.PeakVbr"), Strings.Get("Viewer.ConstantQuality"));
    private readonly Numbers _qp = new(Enumerable.Range(0, 52).ToArray(), value => value == 0 ? Strings.Get("Common.Automatic") : value.ToString());
    private readonly Numbers _gop = new(VideoProfile.GopChoices.ToArray(), value => value == 0 ? Strings.Get("Common.Automatic") : $"{value} s");
    private readonly CheckBox _qsv = Check("QsvIntraRefresh");
    private readonly ComboBox _fileRate = Choice(Strings.Get("Viewer.FileRateDefault"), "4 MiB/s", "1 MiB/s", "256 KiB/s",
        "50 MiB/s", "100 MiB/s", "250 MiB/s", Strings.Get("Viewer.FileRateUnlimited"));
    private readonly CheckBox _reorder = Check("AdaptiveVideoReorder");
    private readonly Numbers _parity = new([0, 3, 6], value => Strings.Get("Viewer.PredictionParity" + (value == 0 ? "Off" : value.ToString())));
    private readonly Numbers _clipboardLimitChoice = new([128, 256, 512, 1024], value => value.ToString());
    private ViewerPreferences _draft = ViewerPreferences.OfficeDefaults;
    private bool _loadingDraft;

    private Control[] DisplayOptions()
    {
        ToolTip.SetTip(_automatic, Strings.Get("Viewer.AutomaticQualityTip"));
        ToolTip.SetTip(_gpu, Strings.Get("Viewer.GpuRenderingTip"));
        ToolTip.SetTip(_reorder, Strings.Get("Viewer.AdaptiveVideoReorderTip"));
        ToolTip.SetTip(_parity, Strings.Get("Viewer.PredictionParityBudgetTip"));
        var priority = Option(_priority, "AutoCodecPriority");
        var chroma = Option(_chroma, "ChromaBackend");
        var encoder = Option(_encoder, "EncoderPreference");
        void UpdateMode()
        {
            (priority.IsVisible, chroma.IsVisible, encoder.IsVisible) = VideoExperiencePresets.PictureFields(
                _pictureMode.SelectedIndex, (AutoCodecPriority)_priority.SelectedIndex);
        }
        _pictureMode.SelectionChanged += (_, _) => UpdateMode();
        _priority.SelectionChanged += (_, _) => UpdateMode();
        foreach (var input in new ComboBox[] { _pictureMode, _resolution, _priority, _chroma, _fps, _bitrate,
            _adaptivePreference, _encoder, _filter, _shortcuts, _decoder, _rate, _qp, _gop, _network, _fileRate,
            _parity, _clipboardLimitChoice, _audioQuality, _preset })
        {
            input.Background = Brush.Parse(_palette.Surface);
            input.BorderBrush = Brush.Parse(_palette.Surface == "#FFFFFF" ? "#D6D6D6" : _palette.Border);
            input.FontWeight = FontWeight.Bold;
        }
        _rate.SelectionChanged += (_, _) => _qp.IsEnabled = _rate.SelectedIndex == (int)VideoRateControlPreference.ConstantQuality;
        _preset.SelectionChanged += (_, _) =>
        {
            if (!_loadingDraft && _preset.SelectedIndex >= 0)
                LoadDraft(VideoExperiencePresets.Apply(ReadDraft(), (VideoExperiencePreset)_preset.SelectedIndex));
        };
        void MarkCustom()
        {
            if (_loadingDraft || _preset.SelectedIndex <= 0) return;
            if (ReadDraft().ExperiencePreset == VideoExperiencePreset.Custom)
            {
                _loadingDraft = true;
                try { _preset.SelectedIndex = 0; }
                finally { _loadingDraft = false; }
            }
        }
        foreach (var combo in new ComboBox[] { _pictureMode, _fps, _resolution, _bitrate, _encoder, _decoder, _rate, _qp, _gop, _parity })
            combo.SelectionChanged += (_, _) => MarkCustom();
        foreach (var check in new[] { _automatic, _qsv, _gpu, _reorder })
            check.IsCheckedChanged += (_, _) => MarkCustom();
        LoadDraft(_draft);
        UpdateMode();
        var preset = Option(_preset, "ExperiencePreset");
        var picture = Pair(Option(_pictureMode, "PictureMode"), Field(_resolution, Label("Resolution")));
        var adaptive = Option(_adaptivePreference, "AutomaticQualityPreference");
        preset.Margin = picture.Margin = priority.Margin = chroma.Margin = encoder.Margin = new(0, 0, 0, 12);
        adaptive.Margin = new(0, 0, 0, 8);
        _vsync.Margin = new(0, 8, 0, 0);
        return [
            preset, picture,
            priority, chroma,
            Pair(Option(_fps, "FrameRateLimit"), Option(_bitrate, "VideoBitrate")),
            _automatic, adaptive, _reduce, _recommend,
            _startFull, _gpu, encoder, _vsync, Option(_filter, "ScalingFilter"),
            Option(_shortcuts, "WindowsShortcuts"), Option(_decoder, "DecodeMode")
        ];
    }

    private Control[] AdvancedOptions() => [
        Pair(Option(_rate, "VideoRateControl"), Option(_qp, "VideoQualityQp")), Option(_gop, "VideoGop"), _qsv,
        Option(_audioQuality, "AudioQuality"),
        Pair(Option(_network, "MediaTransport"), Option(_fileRate, "FileRateLimit")), _reorder,
        Option(_parity, "PredictionParityBudget"), Option(_clipboardLimitChoice, "ClipboardFileLimit"), _resetPin
    ];

    private void LoadDraft(ViewerPreferences value)
    {
        _loadingDraft = true;
        try
        {
            value = VideoExperiencePresets.WithMatchingPreset(value);
            _draft = value;
            _preset.SelectedIndex = (int)value.ExperiencePreset;
            _pictureMode.SelectedIndex = VideoExperiencePresets.PictureMode(value);
            _audioQuality.SelectedIndex = (int)value.AudioQuality;
            _resolution.Value = value.VideoMaximumHeight ?? 0;
            _priority.SelectedIndex = (int)value.AutoCodecPriority;
            _chroma.SelectedIndex = (int)value.ChromaBackend;
            _fps.Value = value.FramesPerSecond;
            _bitrate.Value = value.Bitrate;
            _automatic.IsChecked = value.AutomaticVideoQuality;
            _adaptivePreference.SelectedIndex = (int)value.AutomaticQualityPreference;
            _reduce.IsChecked = value.AutomaticResolutionReduction;
            _recommend.IsChecked = value.NetworkRecommendations;
            _startFull.IsChecked = value.FullScreen;
            _gpu.IsChecked = value.Gpu;
            _encoder.SelectedIndex = (int)value.EncoderPreference;
            _vsync.IsChecked = value.VerticalSync;
            _filter.SelectedIndex = (int)value.ScalingFilter;
            _shortcuts.SelectedIndex = (int)value.WindowsShortcuts;
            _decoder.SelectedIndex = (int)value.DecodeMode;
            _rate.SelectedIndex = (int)value.VideoRateControl;
            _qp.Value = value.VideoQualityQp;
            _qp.IsEnabled = value.VideoRateControl == VideoRateControlPreference.ConstantQuality;
            _gop.Value = value.VideoGopSeconds;
            _qsv.IsChecked = value.QsvIntraRefresh;
            _network.SelectedIndex = value.Network;
            _fileRate.SelectedIndex = value.FileRate;
            _reorder.IsChecked = value.AdaptiveVideoReorder;
            _parity.Value = value.PredictionParityBudgetPercent;
            _clipboardLimitChoice.Value = value.ClipboardFileLimit;
        }
        finally { _loadingDraft = false; }
    }

    private ViewerPreferences ReadDraft() => VideoExperiencePresets.WithMatchingPreset(_draft with
    {
        ExperiencePreset = (VideoExperiencePreset)_preset.SelectedIndex,
        CodecPreference = _pictureMode.SelectedIndex switch
        {
            1 => VideoCodecPreference.Av1, 2 => VideoCodecPreference.Hevc, 3 => VideoCodecPreference.H264,
            _ => VideoCodecPreference.Auto
        },
        RgbLossless = _pictureMode.SelectedIndex == 4, H264444 = _pictureMode.SelectedIndex == 5,
        Hevc444 = _pictureMode.SelectedIndex == 6, HybridTextRefinement = _pictureMode.SelectedIndex == 7,
        AudioQuality = (SystemAudioQuality)_audioQuality.SelectedIndex,
        VideoMaximumHeight = _resolution.Value == 0 ? null : _resolution.Value,
        AutoCodecPriority = (AutoCodecPriority)_priority.SelectedIndex, ChromaBackend = (ChromaBackendPreference)_chroma.SelectedIndex,
        FramesPerSecond = _fps.Value, Bitrate = _bitrate.Value, AutomaticVideoQuality = _automatic.IsChecked == true,
        AutomaticQualityPreference = (AutomaticQualityPreference)_adaptivePreference.SelectedIndex,
        AutomaticResolutionReduction = _reduce.IsChecked == true, NetworkRecommendations = _recommend.IsChecked == true,
        FullScreen = _startFull.IsChecked == true, Gpu = _gpu.IsChecked == true,
        EncoderPreference = (VideoEncoderPreference)_encoder.SelectedIndex, VerticalSync = _vsync.IsChecked == true,
        ScalingFilter = (VideoScalingFilter)_filter.SelectedIndex, WindowsShortcuts = (WindowsShortcutMode)_shortcuts.SelectedIndex,
        DecodeMode = (VideoDecodeMode)_decoder.SelectedIndex, VideoRateControl = (VideoRateControlPreference)_rate.SelectedIndex,
        VideoQualityQp = _qp.IsEnabled ? _qp.Value : 0, VideoGopSeconds = _gop.Value, QsvIntraRefresh = _qsv.IsChecked == true,
        Network = _network.SelectedIndex, FileRate = _fileRate.SelectedIndex, AdaptiveVideoReorder = _reorder.IsChecked == true,
        PredictionParityBudgetPercent = _parity.Value, ClipboardFileLimit = _clipboardLimitChoice.Value
    });
}
