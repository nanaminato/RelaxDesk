using RelaxDesk.SharedUI;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Session;

// A separate owned HWND is required: WPF overlays cannot cover HwndHost's
// native D3D surface. This window does not activate or reserve desktop pixels.
internal sealed class ConnectionBarPreferences
{
    public bool Pinned = true;
    public double HorizontalPosition = .5;
}

internal sealed partial class SessionToolbar : Window, IDisposable
{
    private const double MaximumWidth = 480;
    private const double AudioPresetTolerance = 0.001;
    internal const double ExpandedHeight = 40;
    private const string PinGlyph = "\uE718", PinnedGlyph = "\uE840";
    private const string FullScreenGlyph = "\uE740", BackToWindowGlyph = "\uE73F";
    private readonly Window _owner;
    private readonly Action? _releaseInput;
    private string _mediaPath = "";

    private readonly record struct PresentedEncoderFrame(long Sequence, int Generation, MediaCodec Codec, bool Hardware,
        int Width, int Height, bool Gpu, string? Fallback, bool? HardwareDecoded, EncoderFallbackReason RuntimeFallback, bool HevcHdr);

    private readonly List<(long Sequence, VideoEncoderStatus Status)> _encoderHistory = new(8);
    private PresentedEncoderFrame? _lastEncoderFrame;

    private (MediaCodec Codec, bool Hardware, bool Gpu, string? Fallback, bool? HardwareDecoded, VideoEncoderStatus? Status,
        EncoderFallbackReason RuntimeFallback, bool HevcHdr)? _lastMediaPath;
    internal string MediaPathText => _mediaPath;
    internal PresentedVideoDiagnostic? PresentedVideoForDiagnostics
    {
        get
        {
            if (_lastEncoderFrame is not { } frame) return null;
            var status = _lastMediaPath?.Status;
            var encoder = status is { } info
                ? new PresentedEncoderDiagnostic(info.FrameRateLimit, info.TargetBitrate, info.RateMode, info.GopFrames,
                    info.QualityQp, info.Fallback, info.Policy, info.RateControlAdjusted, info.GopAdjusted,
                    info.QualityBudgetExceeded, info.SoftwarePacingLimited, info.BitratePacingLimited)
                : null;
            return new(frame.Sequence, frame.Generation, frame.Codec, frame.Width, frame.Height, frame.Hardware,
                frame.Codec == MediaCodec.H264444 ? false : frame.HardwareDecoded, frame.Gpu, frame.RuntimeFallback, encoder,
                status is { CaptureWidth: > 0, CaptureHeight: > 0 } source
                    ? new(source.CaptureWidth, source.CaptureHeight) : null);
        }
    }
    internal int CpuLimitedHeight(int generation) =>
        _lastMediaPath?.Status is { SoftwarePacingLimited: true } status && status.VideoGeneration == generation ? status.Height : 0;
    public void SetMediaPath(MediaFrame frame, bool gpu, string? fallback = null, bool? hardwareDecoded = null,
        EncoderFallbackReason runtimeFallback = EncoderFallbackReason.None)
    {
        _lastEncoderFrame = new(frame.Sequence, frame.VideoGeneration, frame.Codec,
            frame.HardwareEncoded, frame.Width, frame.Height, gpu, fallback,
            MediaProtocol.IsStandardVideo(frame.Codec) ? hardwareDecoded : null, runtimeFallback, frame.HevcHdr);
        RefreshMediaPath(_lastEncoderFrame.Value);
    }

    public void SetEncoderStatus(long frameSequence, VideoEncoderStatus status)
    {
        switch (_encoderHistory.Count)
        {
            case > 0 when frameSequence <= _encoderHistory[^1].Sequence:
                return;
            case 8:
                _encoderHistory.RemoveAt(0);
                break;
        }

        _encoderHistory.Add((frameSequence, status));
        if (_lastEncoderFrame is { } presented && frameSequence <= presented.Sequence) RefreshMediaPath(presented);
    }

    private void RefreshMediaPath(PresentedEncoderFrame frame)
    {
        var codec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        VideoEncoderStatus? details = null;
        for (int i = _encoderHistory.Count - 1; i >= 0; i--)
        {
            var entry = _encoderHistory[i];
            if (entry.Sequence > frame.Sequence) continue;
            var status = entry.Status;
            if (status.VideoGeneration == frame.Generation && status.Codec == codec && status.Hardware == frame.Hardware &&
                status.Width == frame.Width && status.Height == frame.Height)
                details = status;
            break;
        }
        var current = (codec, frame.Hardware, frame.Gpu, frame.Fallback, frame.HardwareDecoded, details, frame.RuntimeFallback, frame.HevcHdr);
        if (_lastMediaPath == current) return;
        _lastMediaPath = current;
        string encoding = codec == MediaCodec.DeflateBgra
            ? Strings.Get("Viewer.PictureLossless")
            : (codec == MediaCodec.Av1 ? "AV1 4:2:0 · " : frame.HevcHdr ? "H.265 Main10 HDR 4:2:0 · " : codec == MediaCodec.Hevc ? "H.265 4:2:0 · " : codec == MediaCodec.Hevc444 ? "H.265 4:4:4 · " : codec == MediaCodec.H264444 ? "H.264 4:4:4 · " : "H.264 4:2:0 · ") + Strings.Get(frame.Hardware ? "Ui.SessionToolbar.Text393" : "Ui.SessionToolbar.Text469");
        _mediaPath = encoding + " · " + (frame.Gpu ? Strings.Get("Viewer.DisplayModeGpu") : Strings.Get("Ui.SessionToolbar.Text022"));
        if (frame.HardwareDecoded is bool hardwareDecoded)
            _mediaPath += " · " + Strings.Get(hardwareDecoded ? "Viewer.HardwareDecodingActive" : "Viewer.SoftwareDecodingActive");
        string? encoderFallback = null;
        string? formatFallback = frame.Fallback;
        if (details is { } info)
        {
            var items = new List<string> { info.Name, $"{info.Width}×{info.Height}", $"{info.FrameRateLimit} FPS" };
            if (info.TargetBitrate is int target)
            {
                string bitrateLabel = info.RateMode == EncoderRateMode.ConstantQuality
                    ? "Viewer.QualityBitrateBudget" : "Viewer.VideoBitrate";
                items.Add($"{Strings.Get(bitrateLabel)}: {target / 1_000_000d:0.##} Mbps");
            }
            string? rateLabel = info.RateMode switch
            {
                EncoderRateMode.ConstantBitrate => "CBR",
                EncoderRateMode.ConstrainedVariableBitrate => Strings.Get("Viewer.PeakVbr"),
                EncoderRateMode.ConstantQuality => info.Codec == MediaCodec.H264444 ? "CRF" : Strings.Get("Viewer.ConstantQuality"),
                _ => null
            };
            if (rateLabel is not null) items.Add(rateLabel);
            if (info.QualityQp is int qp) items.Add($"QP {qp}");
            if (info.GopFrames is int gop) items.Add($"GOP {gop}");
            _mediaPath += Environment.NewLine + string.Join(" · ", items);
            encoderFallback = info.Fallback switch
            {
                EncoderFallbackReason.HardwareUnavailable => "Viewer.HardwareEncoderUnavailable",
                EncoderFallbackReason.SoftwareUnavailable => "Viewer.SoftwareEncoderUnavailable",
                _ => null
            };
            if (info.QualityBudgetExceeded) _mediaPath += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
            else if (info.RateControlAdjusted) _mediaPath += Environment.NewLine + Strings.Get("Viewer.RateControlAdjusted");
            if (info.GopAdjusted)
                _mediaPath += Environment.NewLine + Strings.Get("Viewer.VideoGopAdjusted");
            if (info.SoftwarePacingLimited)
                _mediaPath += Environment.NewLine + Strings.Get("Viewer.SoftwareEncodePacingLimited");
            if (info.BitratePacingLimited)
                _mediaPath += Environment.NewLine + Strings.Get("Viewer.BitratePacingLimited");
            if (info.Policy.HasFlag(EncoderPolicyApplied.SoftwareOnly))
                encoderFallback = "Viewer.HostRequiresSoftwareEncoder";
            if (info.Policy.HasFlag(EncoderPolicyApplied.StandardChroma))
                formatFallback = "Viewer.HostDisallowsH264444";
        }
        switch (frame.RuntimeFallback)
        {
            case EncoderFallbackReason.HardwareFailed:
                encoderFallback = "Viewer.HardwareEncoderFailed";
                break;
            case EncoderFallbackReason.HighChromaFailed:
                formatFallback = "Viewer.Picture444RuntimeFallback";
                break;
            case EncoderFallbackReason.QualityBudgetExceeded:
            {
                if (!MediaProtocol.IsStandardVideo(frame.Codec))
                    encoderFallback = "Viewer.SoftwareEncoderUnavailable";
                else if (details?.QualityBudgetExceeded != true)
                    _mediaPath += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
                break;
            }
        }

        if (formatFallback is not null) _mediaPath += Environment.NewLine + Strings.Get(formatFallback);
        if (encoderFallback is not null) _mediaPath += Environment.NewLine + Strings.Get(encoderFallback);
        ToolTip = _mediaPath;
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ConnectionBarPreferences _preferences;
    private DateTime _keepUntil;
    private DateTime? _edgeSince;
    private bool _isFullScreen, _dragging;
    private int _dragStartX, _dragStartLeft;
    private int _anchorLeft, _anchorWidth;
    internal int ScreenLeft => _left;
    internal bool IsDragging => _dragging;
    private bool _disposed, _expanded, _pointerInside;
    private bool? _lastAnimatedExpanded;
    private int _collapseAnimationGeneration;
    private nint _handle;
    private int _left, _top, _width, _height;
    [StructLayout(LayoutKind.Sequential)] internal struct PixelPoint { public int X, Y; }
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetStyle(nint hwnd, int index, nint value);
    public bool Expanded => _expanded;
    internal bool IsDisposed => _disposed;
    internal Func<PixelPoint?>? TestPointer;
    public Window Surface => this;
    internal bool BlocksPointer(double x, double y) => !_disposed &&
        (ShortcutMenu.IsOpen || (IsVisible && x >= _left && x < _left + _width && y >= _top && y < _top + _height));
    internal Button FullScreenButton => full;
    internal ToggleButton PinButton => pin;
    internal Button MinimizeButton => minimize;
    internal ItemCollection RemoteKeyItems => remoteKeys.Items;
    internal MenuItem DisplaysAction=>displays;
    internal MenuItem ZoomAction=>zoom;
    private Action<int>? _setZoom;
    public void SetViewport(ViewportOptions options, Action<int> set)
    {
        _setZoom = set;
        LocalizedText.Bind(zoom,"Header",()=>options.Zoom == 0 ? Strings.Get("Ui.SessionToolbar.Text389") : Strings.Format("Ui.SessionToolbar.Text388",options.Zoom));
        foreach (var item in zoom.Items.OfType<MenuItem>())
            if (item.Tag is int percent) item.IsChecked = options.Zoom == percent;
        customZoom.Text = (options.Zoom == 0 ? 100 : options.Zoom).ToString();
        customZoom.ToolTip = null;
    }

    private void ChooseZoom(int percent)
    {
        ShortcutMenu.IsOpen = false;
        _setZoom?.Invoke(percent);
    }

    public void SetRemoteInputReady(bool ready) => SetRemoteShortcuts(ready);
    private bool _hasDisplayState, _lastDisplayReady, _lastHasToggleWindows, _lastDisplayWindowsOpen;
    private DisplaySessionInfo? _lastDisplayState;
    private Action<string>? _selectDisplay;
    private Action? _toggleDisplayWindows;

    private static bool DisplayStatesEqual(DisplaySessionInfo? a, DisplaySessionInfo? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Generation == b.Generation &&
               a.Unavailable == b.Unavailable &&
               string.Equals(a.Selected, b.Selected, StringComparison.Ordinal) &&
               a.Allowed.AsSpan().SequenceEqual(b.Allowed) &&
               a.Displays.AsSpan().SequenceEqual(b.Displays);
    }

    public void SetDisplays(DisplaySessionInfo? state,bool ready,Action<string>? select,
        Action? toggleWindows = null, bool windowsOpen = false, Action<long, DesktopSize>? changeResolution = null)
    {
        _selectDisplay = select;
        _toggleDisplayWindows = toggleWindows;
        bool hasToggle = toggleWindows is not null;
        if (_hasDisplayState && _lastDisplayReady == ready && _lastHasToggleWindows == hasToggle &&
            _lastDisplayWindowsOpen == windowsOpen && DisplayStatesEqual(_lastDisplayState, state))
            return;
        _hasDisplayState = true;
        _lastDisplayState = state;
        _lastDisplayReady = ready;
        _lastHasToggleWindows = hasToggle;
        _lastDisplayWindowsOpen = windowsOpen;

        displays.Items.Clear();displays.IsEnabled=state is not null;LocalizedText.Bind(displays,"Header",()=>state is null?Strings.Get("Ui.SessionToolbar.Text299"):state.Unavailable?(state.Allowed.Length>0?Strings.Get("Ui.SessionToolbar.Text300"):Strings.Get("Ui.SessionToolbar.Text301")):ready?Strings.Get("Ui.SessionToolbar.Text298"):Strings.Get("Ui.SessionToolbar.Text302"));
        displays.ClearValue(ToolTipProperty);
        if(state is null)return;
        bool mixedLayout = state.Displays.Select(display => (display.DpiX, display.DpiY, display.Rotation)).Distinct().Skip(1).Any();
        if (state.Selected == "all" && mixedLayout)
            LocalizedText.Bind(displays, "ToolTip", "Viewer.MixedDisplayLayout");
        foreach(string id in state.Allowed)
        {
            string label=id=="all"?Strings.Get("Ui.SessionToolbar.Text119"):state.Displays.Single(d=>d.Id==id).ToString();
            var item=new MenuItem{Header=label,IsCheckable=true,IsChecked=id==state.Selected,IsEnabled=ready,Tag=id};
            if (id == "all" && mixedLayout)
                LocalizedText.Bind(item, "ToolTip", "Viewer.MixedDisplayLayout");
            item.Click+=(_,_)=>{ShortcutMenu.IsOpen=false;_selectDisplay?.Invoke(id);};displays.Items.Add(item);
        }
        if (state.Resolution is { } menu && changeResolution != null)
        {
            var target = state.Displays.Single(d => d.Id == menu.DisplayId);
            var resolution = new MenuItem
            {
                Header = $"{Strings.Get("Viewer.HostResolution")} · {target.Bounds.Width} × {target.Bounds.Height}",
                IsEnabled = ready && !windowsOpen
            };
            foreach (var mode in menu.Modes)
            {
                var item = new MenuItem { Header = mode == menu.Original
                    ? Strings.Format("Viewer.RestoreResolution", mode) : mode.ToString() };
                item.Click += (_, _) => { ShortcutMenu.IsOpen = false; changeResolution(state.Generation, mode); };
                resolution.Items.Add(item);
            }
            displays.Items.Add(new Separator());
            displays.Items.Add(resolution);
        }
        if (hasToggle || (state.Selected == "all" && state.Displays.Length > 1))
        {
            var split = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = windowsOpen, IsEnabled = hasToggle },
                "Header", "Viewer.SeparateDisplayWindows");
            ToolTipService.SetShowOnDisabled(split, true);
            LocalizedText.Bind(split, "ToolTip", "Viewer.SeparateDisplayWindowsTip");
            split.Click += (_, _) => { ShortcutMenu.IsOpen = false; _toggleDisplayWindows?.Invoke(); };
            displays.Items.Add(split);
        }
    }
    internal MenuItem VideoSettingsAction=>videoSettings;
    internal sealed record VideoPresetMenu(VideoExperiencePreset Selected, bool ReconnectRequired,
        Action<VideoExperiencePreset> Select, Func<VideoExperiencePreset, bool> RequiresReconnect);

    public void SetVideoSettings(VideoSettings? state,bool ready,bool pending,bool h264,Action<int,int> change,bool automatic=false,Action<bool>? setAutomatic=null,
        Action<int?>? changeResolution=null, VideoPolicyLimits limits=VideoPolicyLimits.None, VideoPresetMenu? presets=null,
        Action<bool>? followWindowResolution = null, bool followingWindow = false)
    {
        LocalizedText.Bind(videoSettings,"Header",()=>state is null?Strings.Get("Ui.SessionToolbar.Text445"):pending?Strings.Get("Ui.SessionToolbar.Text447"):state.Generation==1_000_000?Strings.Get("Ui.SessionToolbar.Text448"):ready?Strings.Format("Ui.SessionToolbar.Text443",(automatic?Strings.Get("Ui.SessionToolbar.Text430"):""),state.FramesPerSecond):Strings.Get("Ui.SessionToolbar.Text446"));
        bool reconnectRequired = presets?.ReconnectRequired == true;
        if (!reconnectRequired && limits == VideoPolicyLimits.None) videoSettings.ClearValue(ToolTipProperty);
        else LocalizedText.Bind(videoSettings, "ToolTip", () =>
        {
            string? limitsText = VideoPolicy.DescribeLimits(state, limits);
            string? reconnectText = reconnectRequired ? Strings.Get("Viewer.PresetReconnectNotice") : null;
            return limitsText is null ? reconnectText ?? "" :
                reconnectText is null ? limitsText : limitsText + Environment.NewLine + reconnectText;
        });
        ToolTipService.SetShowOnDisabled(videoSettings, reconnectRequired);
        videoSettings.IsEnabled=state is not null&&ready;videoSettings.Items.Clear();if(state is null)return;
        var fps=LocalizedText.Bind(new MenuItem{},"Header","Viewer.FrameRateLimit");foreach(int value in new[]{15,30,60,120,144})
        {var item=new MenuItem{Header=$"{value} FPS",IsCheckable=true,IsChecked=state.FramesPerSecond==value,IsEnabled=automatic||state.FramesPerSecond!=value};item.Click+=(_,_)=>{ShortcutMenu.IsOpen=false;change(value,state.Bitrate);};fps.Items.Add(item);}videoSettings.Items.Add(fps);
        var bitrate=LocalizedText.Bind(new MenuItem{Header=h264?Strings.Get("Ui.SessionToolbar.Text024"):Strings.Get("Ui.SessionToolbar.Text441"),IsEnabled=h264},"Header",()=>h264?Strings.Get("Ui.SessionToolbar.Text024"):Strings.Get("Ui.SessionToolbar.Text441"));foreach (int value in VideoBitrateChoices.BitsPerSecond)
        {
            var item = new MenuItem { Header = VideoBitrateChoices.Label(value), Tag = value,
                IsCheckable = true, IsChecked = state.Bitrate == value, IsEnabled = automatic || state.Bitrate != value };
            item.Click += (_, _) => { ShortcutMenu.IsOpen = false; change(state.FramesPerSecond, value); };
            bitrate.Items.Add(item);
        }
        videoSettings.Items.Add(bitrate);
        if (changeResolution is not null)
        {
            var resolution = LocalizedText.Bind(new MenuItem(), "Header", "Viewer.VideoResolution");
            if (followWindowResolution is not null)
            {
                var follow = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = followingWindow },
                    "Header", "Viewer.FollowWindowResolution");
                follow.Click += (_, _) => { ShortcutMenu.IsOpen = false; followWindowResolution(follow.IsChecked); };
                resolution.Items.Add(follow);
            }
            foreach (int? height in new int?[] { null, 2160, 1440, 1080, 720 })
            {
                var item = new MenuItem
                {
                    Header = height switch { null => Strings.Get("Viewer.OriginalResolution"), 2160 => "4K", _ => $"{height}p" },
                    IsCheckable = true, IsChecked = !followingWindow && state.MaximumHeight == height,
                    IsEnabled = followingWindow || automatic || state.MaximumHeight != height
                };
                item.Click += (_, _) => { ShortcutMenu.IsOpen = false; changeResolution(height); };
                resolution.Items.Add(item);
            }
            videoSettings.Items.Add(resolution);
        }
        if(setAutomatic is not null)
        {
            var auto=new MenuItem{Header=Strings.Get("Viewer.AutomaticQuality"),IsCheckable=true,IsChecked=automatic};
            auto.Click+=(_,_)=>{ShortcutMenu.IsOpen=false;setAutomatic(auto.IsChecked);};videoSettings.Items.Add(auto);
        }
        if (presets is not null)
        {
            var presetMenu = LocalizedText.Bind(new MenuItem(), "Header", "Viewer.ExperiencePreset");
            foreach (var preset in Enum.GetValues<VideoExperiencePreset>())
            {
                string key = $"Viewer.Preset.{preset}";
                bool reconnect = presets.RequiresReconnect(preset);
                var item = LocalizedText.Bind(new MenuItem { Tag = preset, IsCheckable = true, IsChecked = presets.Selected == preset },
                    "Header", () => reconnect ? Strings.Format("Viewer.PresetReconnectOption", Strings.Get(key)) : Strings.Get(key));
                item.Click += (_, _) => { ShortcutMenu.IsOpen = false; presets.Select(preset); };
                presetMenu.Items.Add(item);
            }
            videoSettings.Items.Add(presetMenu);
        }
    }
    internal MenuItem StatisticsAction=>statistics;
    internal MenuItem StatisticsHudAction => showStatisticsHud;
    internal TextBlock StatisticsHud => statisticsHud;
    private string _mediaRate = "";
    private string _connectionTiming = "";
    internal string MediaRateText => _mediaRate;
    internal string ConnectionTimingText => _connectionTiming;
    private Action? _openStatistics;
    private Func<ToolbarStatistics>? _statisticsSource;
    private ToolbarStatistics? _previousStatistics;
    private Action<SessionPaths?>? _pathsChanged;
    private SessionPaths? _displayedPaths;
    private string _sessionAddress = "";
    private long _lastConnectionInfoRefreshTick;
    public void SetStatistics(Action? open, Func<ToolbarStatistics>? source, Action<SessionPaths?>? onPathsChanged)
    {
        _openStatistics = open;
        statistics.IsEnabled = open is not null;
        _statisticsSource = source;
        showStatisticsHud.IsEnabled = source is not null;
        if (source is null) showStatisticsHud.IsChecked = false;
        _pathsChanged = onPathsChanged;
        _previousStatistics = null;
        _lastConnectionInfoRefreshTick = 0;
        if (source is null) SetPaths(null);
        else RefreshConnectionInfo();
    }

    private string CompactCodecLabel()
    {
        if (_lastEncoderFrame is not { } frame) return "";
        var codec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        return codec switch
        {
            MediaCodec.DeflateBgra => "RGB",
            MediaCodec.Av1 => "AV1",
            MediaCodec.Hevc => frame.HevcHdr ? "H.265 HDR" : "H.265",
            MediaCodec.Hevc444 => "H.265 4:4:4",
            MediaCodec.H264444 => "H.264 4:4:4",
            _ => "H.264"
        };
    }

    private void RefreshConnectionInfo()
    {
        if (_statisticsSource is null) return;
        var sample = _statisticsSource();
        SetPaths(sample.Paths);
        PipelineRate? rate = null;
        if (_previousStatistics is { } previous)
        {
            if (sample.Counters.ElapsedSeconds - previous.Counters.ElapsedSeconds < 0.45) return;
            if (previous.Transport == sample.Transport && previous.TransportRevision == sample.TransportRevision)
                rate = PipelineRate.BetweenCounters(previous.Counters, sample.Counters);
        }
        _previousStatistics = sample;
        _mediaRate = rate is null ? "— FPS   ·   — Mbit/s" : $"{rate.FramesPerSecond:F1} FPS   ·   {rate.ApplicationMegabitsPerSecond:F2} Mbit/s";
        string rtt = sample.ControlRtt < 0 ? "—" : $"{sample.ControlRtt:F1} ms";
        string loss = RelaxDesk.Core.Diagnostics.PacketLossDisplay.Format(sample.PacketLossPercent, Strings.Get);
        _connectionTiming = $"{sample.Transport}   ·   {loss}   ·   RTT {rtt}";
        string codec = CompactCodecLabel();
        string codecSuffix = codec.Length > 0 ? $"   ·   {codec}" : "";
        statisticsHud.Text = $"{_mediaRate}   ·   {_connectionTiming}{codecSuffix}" +
            (sample.Latency is { } latency ? "\n" + latency.Hud(Strings.Get) : "");
        statistics.ToolTip = (sample.Paths is { } paths ? paths.Describe(includeTransport: true) + "\n" : "") +
            (sample.AttachmentPaths is { } attachments ? attachments + "\n" : "") +
            _mediaRate + codecSuffix + "\n" + _connectionTiming;
    }
    internal MenuItem AudioAction=>audio;
    internal MenuItem MicrophoneAction => microphone;
    private MicrophoneCaptureWorker? _microphoneMeterSource;
    private ProgressBar? _microphoneMeter;
    private string _microphoneMenuStatus = "Microphone.Unsupported";
    private string? _microphoneDisplayedStatus;

    private void UpdateMicrophoneStatus()
    {
        string status = _microphoneMeterSource switch
        {
            { Recovering: true } => "Microphone.Recovering",
            { HasSentCurrentCapture: false } => "Microphone.Starting",
            _ => _microphoneMenuStatus
        };
        if (status == _microphoneDisplayedStatus) return;
        _microphoneDisplayedStatus = status;
        LocalizedText.Bind(microphone, "Header", status);
    }

    internal void SetMicrophoneSupport(bool supported, string status, Action toggle, bool running,
        double gain, bool muted, Action<double, bool> adjust, string? deviceId, Action<string?> selectDevice,
        MicrophoneCaptureWorker? capture, bool canRefreshStatus = false)
    {
        microphone.IsEnabled = supported || canRefreshStatus;
        _microphoneMenuStatus = status;
        _microphoneMeterSource = capture;
        UpdateMicrophoneStatus();
        _microphoneMeter = null;
        microphone.Items.Clear();
        if (!microphone.IsEnabled) return;
        string header = supported
            ? (running ? "Microphone.Disable" : "Microphone.Enable")
            : (running ? "Common.Cancel" : "Microphone.RefreshStatus");
        var power = LocalizedText.Bind(new MenuItem(), "Header", header);
        power.Click += (_, _) => toggle();
        microphone.Items.Add(power);
        if (!supported) return;
        if (capture is not null)
        {
            var label = LocalizedText.Bind(new TextBlock(), "Text", "Microphone.InputLevel");
            var meter = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, Width = 120 };
            var content = new StackPanel();
            content.Children.Add(label);
            content.Children.Add(meter);
            _microphoneMeter = meter;
            microphone.Items.Add(new MenuItem { Header = content, Focusable = false, IsHitTestVisible = false });
        }
        var devices = LocalizedText.Bind(new MenuItem(), "Header", "Microphone.Devices");
        var defaultDevice = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = deviceId is null },
            "Header", "Microphone.DefaultDevice");
        defaultDevice.Click += (_, _) => selectDevice(null);
        devices.Items.Add(defaultDevice);
        bool listing = false;
        devices.SubmenuOpened += async (_, _) =>
        {
            if (listing) return;
            listing = true;
            // Stop offering devices from the previous enumeration while WASAPI refreshes.
            while (devices.Items.Count > 1) devices.Items.RemoveAt(1);
            try
            {
                var inputs = await WindowsAudio.ListMicrophonesAsync();
                if (!microphone.Items.Contains(devices)) return;
                if (deviceId is not null && !inputs.Any(input => input.Id == deviceId))
                    devices.Items.Add(LocalizedText.Bind(new MenuItem { IsEnabled = false }, "Header", "Microphone.DeviceUnavailable"));
                foreach (var input in inputs.OrderBy(input => input.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var item = new MenuItem { Header = input.Name.Replace("_", "__"), IsCheckable = true, IsChecked = input.Id == deviceId };
                    item.Click += (_, _) => selectDevice(input.Id);
                    devices.Items.Add(item);
                }
            }
            catch (Exception error)
            {
                ViewerSessionLog.Record("microphone-device-list", error);
                if (!microphone.Items.Contains(devices)) return;
                devices.Items.Add(LocalizedText.Bind(new MenuItem { IsEnabled = false }, "Header", "Microphone.DevicesUnavailable"));
            }
            finally { listing = false; }
        };
        microphone.Items.Add(devices);
        var mute = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = muted }, "Header", "Ui.SessionToolbar.Text504");
        mute.Click += (_, _) => adjust(gain, !muted);
        microphone.Items.Add(mute);
        foreach (int percent in new[] { 0, 25, 50, 75, 100 })
        {
            double value = percent / 100d;
            var level = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = Math.Abs(gain - value) < AudioPresetTolerance },
                "Header", "Ui.SessionToolbar.Text505", percent);
            level.Click += (_, _) => adjust(value, muted);
            microphone.Items.Add(level);
        }
    }

    public void SetAudio(bool enabled,double volume,bool muted,Action<double,bool> adjust)
    {
        audio.IsEnabled=enabled;LocalizedText.Bind(audio,"Header",()=>!enabled?Strings.Get("Ui.SessionToolbar.Text165"):muted?Strings.Get("Ui.SessionToolbar.Text163"):Strings.Format("Ui.SessionToolbar.Text162",volume*100));audio.Items.Clear();if(!enabled)return;
        var mute=LocalizedText.Bind(new MenuItem{IsCheckable=true,IsChecked=muted},"Header","Ui.SessionToolbar.Text504");mute.Click+=(_,_)=>adjust(volume,!muted);audio.Items.Add(mute);
        foreach(int percent in new[]{0,25,50,75,100}){var item=LocalizedText.Bind(new MenuItem{IsCheckable=true,IsChecked=Math.Abs(volume-percent/100d)<AudioPresetTolerance},"Header","Ui.SessionToolbar.Text505",percent);item.Click+=(_,_)=>adjust(percent/100d,muted);audio.Items.Add(item);}
    }
    internal MenuItem RefreshScreenAction => refreshScreen;
    private Action? _requestScreenRefresh;
    private Action? _captureThumbnail;

    internal void SetScreenRefresh(Action? request)
    {
        _requestScreenRefresh = request;
        refreshScreen.IsEnabled = request is not null;
    }

    internal void SetCaptureThumbnail(Action? capture)
    {
        _captureThumbnail = capture;
        captureThumbnail.Visibility = capture is not null ? Visibility.Visible : Visibility.Collapsed;
        captureThumbnail.IsEnabled = capture is not null;
    }

    internal MenuItem TextInputAction=>textInput;
    private Action? _openTextInput;
    public void SetTextInput(Action? open){_openTextInput=open;textInput.IsEnabled=open is not null;}

    internal void SetProtectedFolderCopy(Func<bool> available, Action prepare)
    {
        ShortcutMenu.Opened += (_, _) => protectedFolderCopy.Visibility = available() ? Visibility.Visible : Visibility.Collapsed;
        protectedFolderCopy.Click += (_, _) => { ShortcutMenu.IsOpen = false; prepare(); };
    }

    private Action? _sendSecureAttention;
    internal void SetSecureAttention(Action? send)
    {
        _sendSecureAttention = send;
        secureAttention.Visibility = send is null ? Visibility.Collapsed : Visibility.Visible;
    }
    public SessionToolbar(Window owner, Action toggle, Action disconnect, Action<RemoteShortcut>? shortcut = null,Action? releaseInput=null, ConnectionBarPreferences? preferences=null)
    {
        _owner = owner;
        _preferences = preferences ?? new();
        _releaseInput=releaseInput;
        InitializeComponent();
        Owner = owner;
        Width = MaximumWidth;
        Height = ExpandedHeight;
        full.Click += (_, _) => { toggle(); Reveal(); };
        LocalizedText.Bind(full,"ToolTip","Ui.SessionToolbar.Text128");
        pin.Checked += (_, _) => { pin.Content = PinnedGlyph; LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text147"); Reveal(); };
        pin.Unchecked += (_, _) => { pin.Content = PinGlyph; LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text157"); Reveal(); };
        LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text157");
        pin.IsChecked = _preferences.Pinned;
        pin.Checked += (_, _) => _preferences.Pinned = true;
        pin.Unchecked += (_, _) => _preferences.Pinned = false;
        minimize.Click += (_, _) => owner.WindowState = WindowState.Minimized;
        LocalizedText.Bind(minimize,"ToolTip","Ui.SessionToolbar.Text306");
        DisconnectButton.Click += (_, _) => disconnect();

        refreshScreen.Click += (_, _) => { ShortcutMenu.IsOpen = false; _requestScreenRefresh?.Invoke(); };
        captureThumbnail.Click += (_, _) => { ShortcutMenu.IsOpen = false; _captureThumbnail?.Invoke(); };
        textInput.Click += (_, _) => { ShortcutMenu.IsOpen = false; _openTextInput?.Invoke(); };
        secureAttention.Click += (_, _) => { ShortcutMenu.IsOpen = false; _sendSecureAttention?.Invoke(); };
        foreach (var item in remoteKeys.Items.OfType<MenuItem>())
        {
            var action = (RemoteShortcut)item.Tag;
            item.IsEnabled = shortcut is not null;
            item.Click += (_, _) => { ShortcutMenu.IsOpen = false; shortcut?.Invoke(action); Reveal(); };
        }
        foreach (var item in zoom.Items.OfType<MenuItem>())
        {
            if (item.Tag is not string value || !int.TryParse(value, out int percent)) continue;
            item.Tag = percent;
            item.Click += (_, _) => ChooseZoom(percent);
        }
        applyCustomZoom.Click += (_, _) =>
        {
            if (int.TryParse(customZoom.Text, out int percent) && percent is >= 25 and <= 400) ChooseZoom(percent);
            else LocalizedText.Bind(customZoom,"ToolTip","Ui.SessionToolbar.Text459");
        };
        ShortcutMenu.Opened += (_, _) => { releaseInput?.Invoke(); _lastConnectionInfoRefreshTick = 0; RefreshConnectionInfo(); };
        statistics.Click += (_, _) => { ShortcutMenu.IsOpen = false; _openStatistics?.Invoke(); };
        showStatisticsHud.Checked += (_, _) => { statisticsHud.Visibility = Visibility.Visible; _lastConnectionInfoRefreshTick = 0; RefreshConnectionInfo(); Reveal(); };
        showStatisticsHud.Unchecked += (_, _) => { statisticsHud.Visibility = Visibility.Collapsed; UpdatePosition(); };
        ShortcutsButton.Click += (_, _) => OpenSessionMenu();
        ShortcutMenu.Closed += (_, _) => { _keepUntil = DateTime.UtcNow.AddSeconds(1); MenuClosed?.Invoke(); };
        dragRegion.MouseLeftButtonDown += (_, e) =>
        {
            if (GetCursorPos(out var point)) BeginDrag(point.X);
            dragRegion.CaptureMouse(); e.Handled = true;
        };
        dragRegion.MouseMove += (_, _) => { if (_dragging && GetCursorPos(out var point)) MoveDrag(point.X); };
        dragRegion.MouseLeftButtonUp += (_, e) => { EndDrag(); e.Handled = true; };
        dragRegion.LostMouseCapture += (_, _) => _dragging = false;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            SetStyle(_handle, -20, GetStyle(_handle, -20) | (nint)0x08000000);
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
            {
                if (message != 0x21) return 0;
                handled = true; return 3; // MA_NOACTIVATE: retain the first click, never MA_*ANDEAT.
            });
        };
        owner.LocationChanged += OwnerChanged; owner.SizeChanged += OwnerChanged; owner.StateChanged += OwnerChanged; owner.Closed += OwnerClosed;
        _timer.Tick += Tick;
        MouseEnter += (_, _) => PointerRegionChanged?.Invoke();
        MouseLeave += (_, _) => PointerRegionChanged?.Invoke();
        ShortcutMenu.Opened += (_, _) => PointerRegionChanged?.Invoke();
        ShortcutMenu.Closed += (_, _) => PointerRegionChanged?.Invoke();
    }
    public void SetRemoteShortcuts(bool enabled)
    {
        foreach (var item in remoteKeys.Items.OfType<MenuItem>())
            if (item.Tag is RemoteShortcut) item.IsEnabled = enabled;
        remoteKeys.IsEnabled = enabled;
    }
    public void SetEndpoint(string address)
    {
        _sessionAddress = address;
        RefreshEndpoint();
    }

    private void SetPaths(SessionPaths? paths)
    {
        if (_displayedPaths == paths) return;
        _displayedPaths = paths;
        RefreshEndpoint();
        _pathsChanged?.Invoke(paths);
    }

    private void RefreshEndpoint()
    {
        endpoint.Text = _displayedPaths is { } paths ? paths.Describe() + " · " + _sessionAddress : _sessionAddress;
        endpoint.ToolTip = _displayedPaths is { } active ? _sessionAddress + "\n" + active.Describe(includeTransport: true) : _sessionAddress;
    }

    internal string EndpointText => endpoint.Text;
    internal object EndpointToolTip => endpoint.ToolTip;

    public void SetSession(string address, bool fullScreen)
    {
        _encoderHistory.Clear(); _lastEncoderFrame = null; _lastMediaPath = null; _mediaPath = Strings.Get("Ui.SessionToolbar.Text410"); ToolTip = null;
        SetEndpoint(address);
        SetFullScreen(fullScreen);
        _timer.Start();
    }
    public void SetFullScreen(bool value)
    {
        _isFullScreen = value;
        full.Content = value ? BackToWindowGlyph : FullScreenGlyph;
        LocalizedText.Bind(full,"ToolTip",()=>value ? Strings.Get("Ui.SessionToolbar.Text473") : Strings.Get("Ui.SessionToolbar.Text116"));
        System.Windows.Automation.AutomationProperties.SetName(full, value ? Strings.Get("Ui.SessionToolbar.Text473") : Strings.Get("Ui.SessionToolbar.Text116"));
        pin.Visibility = minimize.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        EndDrag(); _edgeSince = null;
        if (value) { if (!IsVisible) Show(); Reveal(); }
        else { ShortcutMenu.IsOpen = false; _expanded = false; Hide(); }
    }
    internal void OpenSessionMenu()
    {
        _releaseInput?.Invoke();
        if (_isFullScreen) Reveal();
        ShortcutMenu.PlacementTarget = _isFullScreen ? ShortcutsButton : _owner.Content as FrameworkElement;
        ShortcutMenu.Placement = _isFullScreen ? PlacementMode.Bottom : PlacementMode.RelativePoint;
        ShortcutMenu.IsOpen = true;
    }

    private void OwnerChanged(object? sender, EventArgs e) => UpdatePosition();
    private void OwnerClosed(object? sender, EventArgs e) => Dispose();

    private void Reveal()
    {
        if (!_expanded) _releaseInput?.Invoke();
        _expanded = true; _edgeSince = null; _keepUntil = DateTime.UtcNow.AddSeconds(1);
        UpdatePosition();
    }
    internal void BeginDrag(int screenX)
    {
        if (!_isFullScreen) return;
        _releaseInput?.Invoke(); Reveal(); _dragging = true;
        _dragStartX = screenX; _dragStartLeft = _left;
    }
    internal void MoveDrag(int screenX)
    {
        if (!_dragging) return;
        int available = Math.Max(0, _anchorWidth - _width);
        _preferences.HorizontalPosition = available == 0 ? .5 : Math.Clamp((double)(_dragStartLeft + screenX - _dragStartX - _anchorLeft) / available, 0, 1);
        UpdatePosition();
    }
    internal void EndDrag()
    {
        _dragging = false;
        if (Mouse.Captured == dragRegion) dragRegion.ReleaseMouseCapture();
        _keepUntil = DateTime.UtcNow.AddSeconds(1);
    }
    internal void Poll() => Tick(null, EventArgs.Empty);
    internal Action? PointerRegionChanged;
    internal Action? MenuClosed;

    private void Tick(object? sender, EventArgs e)
    {
        if (_microphoneMeterSource is { } capture && _microphoneMeter is { } meter)
        {
            meter.Value = capture.Peak;
            UpdateMicrophoneStatus();
        }
        var before = (IsVisible, _left, _top, _width, _height, ShortcutMenu.IsOpen);
        UpdatePointerRegion();
        if (!_disposed && before != (IsVisible, _left, _top, _width, _height, ShortcutMenu.IsOpen))
            PointerRegionChanged?.Invoke();
    }

    private void UpdatePointerRegion()
    {
        if (_disposed) return;
        if (_statisticsSource is not null &&
            (statisticsHud.Visibility == Visibility.Visible || ShortcutMenu.IsOpen || _pathsChanged is not null))
        {
            long nowTick = Environment.TickCount64;
            if (_lastConnectionInfoRefreshTick == 0 || nowTick - _lastConnectionInfoRefreshTick >= 500)
            {
                _lastConnectionInfoRefreshTick = nowTick;
                RefreshConnectionInfo();
            }
        }
        if (!_owner.IsVisible || _owner.WindowState == WindowState.Minimized || !ViewerOwnsForeground())
        {
            EndDrag(); ShortcutMenu.IsOpen = false; Hide(); _edgeSince = null;
            return;
        }
        if (!_isFullScreen) { Hide(); return; }
        if (!IsVisible) { Show(); UpdatePosition(force: true); }
        if (ShortcutMenu.IsOpen || _dragging || IsMouseCaptureWithin)
        {
            _keepUntil = DateTime.UtcNow.AddSeconds(1); return;
        }
        PixelPoint? pointer = TestPointer is null ? GetCursorPos(out var current) ? current : null : TestPointer();
        bool inside = pointer is {} p && p.X >= _left && p.X < _left + _width && p.Y >= _top && p.Y < _top + _height;
        var now = DateTime.UtcNow;
        if (inside)
        {
            if (!_pointerInside) _releaseInput?.Invoke();
            if (!_expanded)
            {
                _edgeSince ??= now;
                if (now - _edgeSince.Value >= TimeSpan.FromMilliseconds(200)) Reveal();
            }
            else _keepUntil = now.AddSeconds(1);
        }
        else
        {
            _edgeSince = null;
            if (_expanded && pin.IsChecked != true && showStatisticsHud.IsChecked != true && now >= _keepUntil) _expanded = false;
        }
        _pointerInside = inside;
        UpdatePosition();
    }

    private bool ViewerOwnsForeground()
    {
        nint foreground = GetForegroundWindow();
        nint viewer = new WindowInteropHelper(_owner).Handle;
        const uint rootOwner = 3;
        return _owner.IsActive || (foreground != 0 &&
            (foreground == _handle || (viewer != 0 && GetAncestor(foreground, rootOwner) == viewer)));
    }

    private void UpdatePosition(bool force = false)
    {
        if (_disposed || _handle == 0 || !_isFullScreen || !_owner.IsLoaded || _owner.WindowState == WindowState.Minimized) return;
        var content = (FrameworkElement)_owner.Content;
        if (content.ActualWidth <= 0) return;
        Point origin = content.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(_owner);
        _anchorLeft = (int)Math.Round(origin.X);
        _anchorWidth = (int)Math.Round(content.ActualWidth * dpi.DpiScaleX);
        int nextWidth = Math.Min((int)Math.Round(MaximumWidth * dpi.DpiScaleX), _anchorWidth);
        double expandedHeight = ExpandedHeight + (showStatisticsHud.IsChecked == true ? statisticsHud.Height : 0);
        int nextHeight = _expanded ? (int)Math.Round(expandedHeight * dpi.DpiScaleY) : 2;
        int nextLeft = _anchorLeft + (int)Math.Round(Math.Max(0, _anchorWidth - nextWidth) * _preferences.HorizontalPosition);
        int nextTop = (int)Math.Round(origin.Y);
        bool expandedChanged = _lastAnimatedExpanded.HasValue && _lastAnimatedExpanded.Value != _expanded;
        if (!force && !expandedChanged && (_left, _top, _width, _height) == (nextLeft, nextTop, nextWidth, nextHeight)) return;
        _lastAnimatedExpanded = _expanded;

        if (!FluentMotion.IsEnabled || !expandedChanged)
        {
            _collapseAnimationGeneration++;
            FluentMotion.ClearMotionState(bar);
            ApplyBarChrome(_expanded, nextLeft, nextTop, nextWidth, nextHeight, dpi);
            return;
        }

        if (_expanded)
        {
            _collapseAnimationGeneration++;
            ApplyBarChrome(true, nextLeft, nextTop, nextWidth, nextHeight, dpi);
            FluentMotion.PlaySlideIn(bar, offsetY: -expandedHeight, durationMs: 170);
        }
        else
        {
            int generation = ++_collapseAnimationGeneration;
            FluentMotion.PlaySlideOut(bar, offsetY: -expandedHeight, durationMs: 140, onCompleted: () =>
            {
                if (_disposed || _expanded || generation != _collapseAnimationGeneration) return;
                FluentMotion.ClearMotionState(bar);
                ApplyBarChrome(false, nextLeft, nextTop, nextWidth, 2, VisualTreeHelper.GetDpi(_owner));
                PointerRegionChanged?.Invoke();
            });
        }
    }

    private void ApplyBarChrome(bool expanded, int nextLeft, int nextTop, int nextWidth, int nextHeight, DpiScale dpi)
    {
        bar.Visibility = expanded ? Visibility.Visible : Visibility.Hidden;
        // Collapsed, the 2-pixel strip acts as an accent hint marking where the bar can be revealed.
        chrome.SetResourceReference(Border.BackgroundProperty, expanded ? "CardSurface" : "ControlAccent");
        chrome.BorderThickness = expanded ? new Thickness(1, 0, 1, 1) : new Thickness(0);
        Width = nextWidth / dpi.DpiScaleX; Height = nextHeight / dpi.DpiScaleY;
        UpdateLayout();
        if (SetWindowPos(_handle, 0, nextLeft, nextTop, nextWidth, nextHeight, 0x214))
            (_left, _top, _width, _height) = (nextLeft, nextTop, nextWidth, nextHeight);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _timer.Stop(); _timer.Tick -= Tick;
        _owner.LocationChanged -= OwnerChanged; _owner.SizeChanged -= OwnerChanged; _owner.StateChanged -= OwnerChanged; _owner.Closed -= OwnerClosed;
        ShortcutMenu.IsOpen = false; Close();
    }
}
