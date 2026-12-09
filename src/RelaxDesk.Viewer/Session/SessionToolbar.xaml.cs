using RelaxDesk.SharedUI;
using RelaxDesk.Core.Localization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

// A separate owned HWND is required: WPF overlays cannot cover HwndHost's
// native D3D surface. This window does not activate or reserve desktop pixels.
internal sealed class ConnectionBarPreferences
{
    public bool Pinned = true;
    public double HorizontalPosition = .5;
}

internal sealed partial class SessionToolbar : Window, IDisposable
{
    const double MaximumWidth = 480;
    internal const double ExpandedHeight = 40;
    const string PinGlyph = "\uE718", PinnedGlyph = "\uE840";
    const string FullScreenGlyph = "\uE740", BackToWindowGlyph = "\uE73F";
    readonly Window owner;
    readonly Action? releaseInput;
    string mediaPath = "";
    readonly record struct PresentedEncoderFrame(long Sequence, int Generation, MediaCodec Codec, bool Hardware,
        int Width, int Height, bool Gpu, string? Fallback, bool? HardwareDecoded, EncoderFallbackReason RuntimeFallback);
    readonly List<(long Sequence, VideoEncoderStatus Status)> encoderHistory = new(8);
    PresentedEncoderFrame? lastEncoderFrame;
    (MediaCodec Codec, bool Hardware, bool Gpu, string? Fallback, bool? HardwareDecoded, VideoEncoderStatus? Status,
        EncoderFallbackReason RuntimeFallback)? lastMediaPath;
    internal string MediaPathText => mediaPath;
    internal PresentedVideoDiagnostic? PresentedVideoForDiagnostics
    {
        get
        {
            if (lastEncoderFrame is not { } frame) return null;
            var status = lastMediaPath?.Status;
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
        lastMediaPath?.Status is { SoftwarePacingLimited: true } status && status.VideoGeneration == generation ? status.Height : 0;
    public void SetMediaPath(MediaFrame frame, bool gpu, string? fallback = null, bool? hardwareDecoded = null,
        EncoderFallbackReason runtimeFallback = EncoderFallbackReason.None)
    {
        lastEncoderFrame = new(frame.Sequence, frame.VideoGeneration, frame.Codec,
            frame.HardwareEncoded, frame.Width, frame.Height, gpu, fallback,
            frame.Codec == MediaCodec.H264 ? hardwareDecoded : null, runtimeFallback);
        RefreshMediaPath(lastEncoderFrame.Value);
    }

    public void SetEncoderStatus(long frameSequence, VideoEncoderStatus status)
    {
        if (encoderHistory.Count > 0 && frameSequence <= encoderHistory[^1].Sequence) return;
        if (encoderHistory.Count == 8) encoderHistory.RemoveAt(0);
        encoderHistory.Add((frameSequence, status));
        if (lastEncoderFrame is { } presented && frameSequence <= presented.Sequence) RefreshMediaPath(presented);
    }

    void RefreshMediaPath(PresentedEncoderFrame frame)
    {
        var codec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        VideoEncoderStatus? details = null;
        for (int i = encoderHistory.Count - 1; i >= 0; i--)
        {
            var entry = encoderHistory[i];
            if (entry.Sequence > frame.Sequence) continue;
            var status = entry.Status;
            if (status.VideoGeneration == frame.Generation && status.Codec == codec && status.Hardware == frame.Hardware &&
                status.Width == frame.Width && status.Height == frame.Height)
                details = status;
            break;
        }
        var current = (codec, frame.Hardware, frame.Gpu, frame.Fallback, frame.HardwareDecoded, details, frame.RuntimeFallback);
        if (lastMediaPath == current) return;
        lastMediaPath = current;
        string encoding = codec == MediaCodec.DeflateBgra
            ? Strings.Get("Viewer.PictureLossless")
            : (codec == MediaCodec.H264444 ? "H.264 4:4:4 · " : "H.264 4:2:0 · ") + Strings.Get(frame.Hardware ? "Ui.SessionToolbar.Text393" : "Ui.SessionToolbar.Text469");
        mediaPath = encoding + " · " + (frame.Gpu ? Strings.Get("Viewer.DisplayModeGpu") : Strings.Get("Ui.SessionToolbar.Text022"));
        if (frame.HardwareDecoded is bool hardwareDecoded)
            mediaPath += " · " + Strings.Get(hardwareDecoded ? "Viewer.HardwareDecodingActive" : "Viewer.SoftwareDecodingActive");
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
            mediaPath += Environment.NewLine + string.Join(" · ", items);
            encoderFallback = info.Fallback switch
            {
                EncoderFallbackReason.HardwareUnavailable => "Viewer.HardwareEncoderUnavailable",
                EncoderFallbackReason.SoftwareUnavailable => "Viewer.SoftwareEncoderUnavailable",
                _ => null
            };
            if (info.QualityBudgetExceeded) mediaPath += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
            else if (info.RateControlAdjusted) mediaPath += Environment.NewLine + Strings.Get("Viewer.RateControlAdjusted");
            if (info.GopAdjusted)
                mediaPath += Environment.NewLine + Strings.Get("Viewer.VideoGopAdjusted");
            if (info.SoftwarePacingLimited)
                mediaPath += Environment.NewLine + Strings.Get("Viewer.SoftwareEncodePacingLimited");
            if (info.BitratePacingLimited)
                mediaPath += Environment.NewLine + Strings.Get("Viewer.BitratePacingLimited");
            if (info.Policy.HasFlag(EncoderPolicyApplied.SoftwareOnly))
                encoderFallback = "Viewer.HostRequiresSoftwareEncoder";
            if (info.Policy.HasFlag(EncoderPolicyApplied.StandardChroma))
                formatFallback = "Viewer.HostDisallowsH264444";
        }
        if (frame.RuntimeFallback == EncoderFallbackReason.HardwareFailed)
            encoderFallback = "Viewer.HardwareEncoderFailed";
        if (frame.RuntimeFallback == EncoderFallbackReason.HighChromaFailed)
            formatFallback = "Viewer.Picture444RuntimeFallback";
        if (frame.RuntimeFallback == EncoderFallbackReason.QualityBudgetExceeded)
        {
            if (frame.Codec != MediaCodec.H264)
                encoderFallback = "Viewer.SoftwareEncoderUnavailable";
            else if (details?.QualityBudgetExceeded != true)
                mediaPath += Environment.NewLine + Strings.Get("Viewer.QualityBudgetExceeded");
        }
        if (formatFallback is not null) mediaPath += Environment.NewLine + Strings.Get(formatFallback);
        if (encoderFallback is not null) mediaPath += Environment.NewLine + Strings.Get(encoderFallback);
        this.ToolTip = mediaPath;
    }
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly ConnectionBarPreferences preferences;
    DateTime keepUntil;
    DateTime? edgeSince;
    bool isFullScreen, dragging;
    int dragStartX, dragStartLeft;
    int anchorLeft, anchorWidth;
    internal int ScreenLeft => left;
    internal bool IsDragging => dragging;
    bool disposed, expanded, pointerInside;
    nint handle;
    int left, top, width, height;
    [StructLayout(LayoutKind.Sequential)] internal struct PixelPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetStyle(nint hwnd, int index, nint value);
    public bool Expanded => expanded;
    internal bool IsDisposed => disposed;
    internal Func<PixelPoint?>? TestPointer;
    public Window Surface => this;
    internal bool BlocksPointer(double x, double y) => !disposed &&
        (ShortcutMenu.IsOpen || (this.IsVisible && x >= left && x < left + width && y >= top && y < top + height));
    internal Button FullScreenButton => full;
    internal ToggleButton PinButton => pin;
    internal Button MinimizeButton => minimize;
    internal ItemCollection RemoteKeyItems => remoteKeys.Items;
    internal MenuItem DisplaysAction=>displays;
    internal MenuItem ZoomAction=>zoom;
    Action<int>? setZoom;
    public void SetViewport(ViewportOptions options, Action<int> set)
    {
        setZoom = set;
        LocalizedText.Bind(zoom,"Header",()=>options.Zoom == 0 ? Strings.Get("Ui.SessionToolbar.Text389") : Strings.Format("Ui.SessionToolbar.Text388",options.Zoom));
        foreach (var item in zoom.Items.OfType<MenuItem>())
            if (item.Tag is int percent) item.IsChecked = options.Zoom == percent;
        customZoom.Text = (options.Zoom == 0 ? 100 : options.Zoom).ToString();
        customZoom.ToolTip = null;
    }

    void ChooseZoom(int percent)
    {
        ShortcutMenu.IsOpen = false;
        setZoom?.Invoke(percent);
    }

    public void SetRemoteInputReady(bool ready) => SetRemoteShortcuts(ready);
    public void SetDisplays(DisplaySessionInfo? state,bool ready,Action<string>? select,
        Action? toggleWindows = null, bool windowsOpen = false)
    {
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
            item.Click+=(_,_)=>{ShortcutMenu.IsOpen=false;select?.Invoke(id);};displays.Items.Add(item);
        }
        if (toggleWindows is not null || (state.Selected == "all" && state.Displays.Length > 1))
        {
            var split = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = windowsOpen, IsEnabled = toggleWindows is not null },
                "Header", "Viewer.SeparateDisplayWindows");
            ToolTipService.SetShowOnDisabled(split, true);
            LocalizedText.Bind(split, "ToolTip", "Viewer.SeparateDisplayWindowsTip");
            split.Click += (_, _) => { ShortcutMenu.IsOpen = false; toggleWindows?.Invoke(); };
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
            var auto=new MenuItem{Header=RelaxDesk.Core.Localization.Strings.Get("Viewer.AutomaticQuality"),IsCheckable=true,IsChecked=automatic};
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
    string mediaRate = "";
    string connectionTiming = "";
    internal string MediaRateText => mediaRate;
    internal string ConnectionTimingText => connectionTiming;
    Action? openStatistics;
    Func<ToolbarStatistics>? statisticsSource;
    ToolbarStatistics? previousStatistics;
    Action<SessionPaths?>? pathsChanged;
    SessionPaths? displayedPaths;
    string sessionAddress = "";
    public void SetStatistics(Action? open, Func<ToolbarStatistics>? source, Action<SessionPaths?>? onPathsChanged)
    {
        openStatistics = open;
        statistics.IsEnabled = open is not null;
        statisticsSource = source;
        showStatisticsHud.IsEnabled = source is not null;
        if (source is null) showStatisticsHud.IsChecked = false;
        pathsChanged = onPathsChanged;
        previousStatistics = null;
        if (source is null) SetPaths(null);
        else RefreshConnectionInfo();
    }

    void RefreshConnectionInfo()
    {
        if (statisticsSource is null) return;
        var sample = statisticsSource();
        SetPaths(sample.Paths);
        PipelineRate? rate = null;
        if (previousStatistics is { } previous)
        {
            if (sample.Counters.ElapsedSeconds - previous.Counters.ElapsedSeconds < 0.95) return;
            if (previous.Transport == sample.Transport && previous.TransportRevision == sample.TransportRevision)
                rate = PipelineRate.BetweenCounters(previous.Counters, sample.Counters);
        }
        previousStatistics = sample;
        mediaRate = rate is null ? "— FPS   ·   — Mbit/s" : $"{rate.FramesPerSecond:F1} FPS   ·   {rate.ApplicationMegabitsPerSecond:F2} Mbit/s";
        string rtt = sample.ControlRtt < 0 ? "—" : $"{sample.ControlRtt:F1} ms";
        connectionTiming = $"{sample.Transport}   ·   RTT {rtt}";
        statisticsHud.Text = $"{mediaRate}   ·   {connectionTiming}";
        statistics.ToolTip = (sample.Paths is { } paths ? paths.Describe(includeTransport: true) + "\n" : "") +
            (sample.AttachmentPaths is { } attachments ? attachments + "\n" : "") +
            mediaRate + "\n" + connectionTiming;
    }
    internal MenuItem AudioAction=>audio;
    internal MenuItem MicrophoneAction => microphone;
    MicrophoneCaptureWorker? microphoneMeterSource;
    ProgressBar? microphoneMeter;
    string microphoneMenuStatus = "Microphone.Unsupported";
    string? microphoneDisplayedStatus;

    void UpdateMicrophoneStatus()
    {
        string status = microphoneMeterSource switch
        {
            { Recovering: true } => "Microphone.Recovering",
            { HasSentCurrentCapture: false } => "Microphone.Starting",
            _ => microphoneMenuStatus
        };
        if (status == microphoneDisplayedStatus) return;
        microphoneDisplayedStatus = status;
        LocalizedText.Bind(microphone, "Header", status);
    }

    internal void SetMicrophoneSupport(bool supported, string status, Action toggle, bool running,
        double gain, bool muted, Action<double, bool> adjust, string? deviceId, Action<string?> selectDevice,
        MicrophoneCaptureWorker? capture, bool canRefreshStatus = false)
    {
        microphone.IsEnabled = supported || canRefreshStatus;
        microphoneMenuStatus = status;
        microphoneMeterSource = capture;
        UpdateMicrophoneStatus();
        microphoneMeter = null;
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
            microphoneMeter = meter;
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
            var level = LocalizedText.Bind(new MenuItem { IsCheckable = true, IsChecked = gain == value },
                "Header", "Ui.SessionToolbar.Text505", percent);
            level.Click += (_, _) => adjust(value, muted);
            microphone.Items.Add(level);
        }
    }

    public void SetAudio(bool enabled,double volume,bool muted,Action<double,bool> adjust)
    {
        audio.IsEnabled=enabled;LocalizedText.Bind(audio,"Header",()=>!enabled?Strings.Get("Ui.SessionToolbar.Text165"):muted?Strings.Get("Ui.SessionToolbar.Text163"):Strings.Format("Ui.SessionToolbar.Text162",volume*100));audio.Items.Clear();if(!enabled)return;
        var mute=LocalizedText.Bind(new MenuItem{IsCheckable=true,IsChecked=muted},"Header","Ui.SessionToolbar.Text504");mute.Click+=(_,_)=>adjust(volume,!muted);audio.Items.Add(mute);
        foreach(int percent in new[]{0,25,50,75,100}){var item=LocalizedText.Bind(new MenuItem{IsCheckable=true,IsChecked=Math.Abs(volume-percent/100d)<0.001},"Header","Ui.SessionToolbar.Text505",percent);item.Click+=(_,_)=>adjust(percent/100d,muted);audio.Items.Add(item);}
    }
    internal MenuItem RefreshScreenAction => refreshScreen;
    Action? requestScreenRefresh;

    internal void SetScreenRefresh(Action? request)
    {
        requestScreenRefresh = request;
        refreshScreen.IsEnabled = request is not null;
    }

    internal MenuItem TextInputAction=>textInput;
    Action? openTextInput;
    public void SetTextInput(Action? open){openTextInput=open;textInput.IsEnabled=open is not null;}

    internal void SetProtectedFolderCopy(Func<bool> available, Action prepare)
    {
        ShortcutMenu.Opened += (_, _) => protectedFolderCopy.Visibility = available() ? Visibility.Visible : Visibility.Collapsed;
        protectedFolderCopy.Click += (_, _) => { ShortcutMenu.IsOpen = false; prepare(); };
    }
    Action? sendSecureAttention;
    internal void SetSecureAttention(Action? send)
    {
        sendSecureAttention = send;
        secureAttention.Visibility = send is null ? Visibility.Collapsed : Visibility.Visible;
    }
    public SessionToolbar(Window owner, Action toggle, Action disconnect, Action<RemoteShortcut>? shortcut = null,Action? releaseInput=null, ConnectionBarPreferences? preferences=null)
    {
        this.owner = owner;
        this.preferences = preferences ?? new();
        this.releaseInput=releaseInput;
        InitializeComponent();
        Owner = owner;
        Width = MaximumWidth;
        Height = ExpandedHeight;
        full.Click += (_, _) => { toggle(); Reveal(); };
        LocalizedText.Bind(full,"ToolTip","Ui.SessionToolbar.Text128");
        pin.Checked += (_, _) => { pin.Content = PinnedGlyph; LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text147"); Reveal(); };
        pin.Unchecked += (_, _) => { pin.Content = PinGlyph; LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text157"); Reveal(); };
        LocalizedText.Bind(pin,"ToolTip","Ui.SessionToolbar.Text157");
        pin.IsChecked = this.preferences.Pinned;
        pin.Checked += (_, _) => this.preferences.Pinned = true;
        pin.Unchecked += (_, _) => this.preferences.Pinned = false;
        minimize.Click += (_, _) => owner.WindowState = WindowState.Minimized;
        LocalizedText.Bind(minimize,"ToolTip","Ui.SessionToolbar.Text306");
        DisconnectButton.Click += (_, _) => disconnect();

        refreshScreen.Click += (_, _) => { ShortcutMenu.IsOpen = false; requestScreenRefresh?.Invoke(); };
        textInput.Click += (_, _) => { ShortcutMenu.IsOpen = false; openTextInput?.Invoke(); };
        secureAttention.Click += (_, _) => { ShortcutMenu.IsOpen = false; sendSecureAttention?.Invoke(); };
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
        ShortcutMenu.Opened += (_, _) => releaseInput?.Invoke();
        statistics.Click += (_, _) => { ShortcutMenu.IsOpen = false; openStatistics?.Invoke(); };
        showStatisticsHud.Checked += (_, _) => { statisticsHud.Visibility = Visibility.Visible; Reveal(); };
        showStatisticsHud.Unchecked += (_, _) => { statisticsHud.Visibility = Visibility.Collapsed; UpdatePosition(); };
        ShortcutsButton.Click += (_, _) => OpenSessionMenu();
        ShortcutMenu.Closed += (_, _) => { keepUntil = DateTime.UtcNow.AddSeconds(1); MenuClosed?.Invoke(); };
        dragRegion.MouseLeftButtonDown += (_, e) =>
        {
            if (GetCursorPos(out var point)) BeginDrag(point.X);
            dragRegion.CaptureMouse(); e.Handled = true;
        };
        dragRegion.MouseMove += (_, _) => { if (dragging && GetCursorPos(out var point)) MoveDrag(point.X); };
        dragRegion.MouseLeftButtonUp += (_, e) => { EndDrag(); e.Handled = true; };
        dragRegion.LostMouseCapture += (_, _) => dragging = false;
        this.SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(this).Handle;
            SetStyle(handle, -20, GetStyle(handle, -20) | (nint)0x08000000);
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook((nint hwnd, int message, nint wParam, nint lParam, ref bool handled) =>
            {
                if (message != 0x21) return 0;
                handled = true; return 3; // MA_NOACTIVATE: retain the first click, never MA_*ANDEAT.
            });
        };
        owner.LocationChanged += OwnerChanged; owner.SizeChanged += OwnerChanged; owner.StateChanged += OwnerChanged; owner.Closed += OwnerClosed;
        timer.Tick += Tick;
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
        sessionAddress = address;
        RefreshEndpoint();
    }

    void SetPaths(SessionPaths? paths)
    {
        if (displayedPaths == paths) return;
        displayedPaths = paths;
        RefreshEndpoint();
        pathsChanged?.Invoke(paths);
    }

    void RefreshEndpoint()
    {
        endpoint.Text = displayedPaths is { } paths ? paths.Describe() + " · " + sessionAddress : sessionAddress;
        endpoint.ToolTip = displayedPaths is { } active ? sessionAddress + "\n" + active.Describe(includeTransport: true) : sessionAddress;
    }

    internal string EndpointText => endpoint.Text;
    internal object EndpointToolTip => endpoint.ToolTip;

    public void SetSession(string address, bool fullScreen)
    {
        encoderHistory.Clear(); lastEncoderFrame = null; lastMediaPath = null; mediaPath = Strings.Get("Ui.SessionToolbar.Text410"); ToolTip = null;
        SetEndpoint(address);
        SetFullScreen(fullScreen);
        timer.Start();
    }
    public void SetFullScreen(bool value)
    {
        isFullScreen = value;
        full.Content = value ? BackToWindowGlyph : FullScreenGlyph;
        LocalizedText.Bind(full,"ToolTip",()=>value ? Strings.Get("Ui.SessionToolbar.Text473") : Strings.Get("Ui.SessionToolbar.Text116"));
        System.Windows.Automation.AutomationProperties.SetName(full, value ? Strings.Get("Ui.SessionToolbar.Text473") : Strings.Get("Ui.SessionToolbar.Text116"));
        pin.Visibility = minimize.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        EndDrag(); edgeSince = null;
        if (value) { if (!this.IsVisible) this.Show(); Reveal(); }
        else { ShortcutMenu.IsOpen = false; expanded = false; this.Hide(); }
    }
    internal void OpenSessionMenu()
    {
        releaseInput?.Invoke();
        if (isFullScreen) Reveal();
        ShortcutMenu.PlacementTarget = isFullScreen ? ShortcutsButton : owner.Content as FrameworkElement;
        ShortcutMenu.Placement = isFullScreen ? PlacementMode.Bottom : PlacementMode.RelativePoint;
        ShortcutMenu.IsOpen = true;
    }
    void OwnerChanged(object? sender, EventArgs e) => UpdatePosition();
    void OwnerClosed(object? sender, EventArgs e) => Dispose();
    void Reveal()
    {
        if (!expanded) releaseInput?.Invoke();
        expanded = true; edgeSince = null; keepUntil = DateTime.UtcNow.AddSeconds(1);
        UpdatePosition();
    }
    internal void BeginDrag(int screenX)
    {
        if (!isFullScreen) return;
        releaseInput?.Invoke(); Reveal(); dragging = true;
        dragStartX = screenX; dragStartLeft = left;
    }
    internal void MoveDrag(int screenX)
    {
        if (!dragging) return;
        int available = Math.Max(0, anchorWidth - width);
        preferences.HorizontalPosition = available == 0 ? .5 : Math.Clamp((double)(dragStartLeft + screenX - dragStartX - anchorLeft) / available, 0, 1);
        UpdatePosition();
    }
    internal void EndDrag()
    {
        dragging = false;
        if (Mouse.Captured == dragRegion) dragRegion.ReleaseMouseCapture();
        keepUntil = DateTime.UtcNow.AddSeconds(1);
    }
    internal void Poll() => Tick(null, EventArgs.Empty);
    internal Action? PointerRegionChanged;
    internal Action? MenuClosed;
    void Tick(object? sender, EventArgs e)
    {
        if (microphoneMeterSource is { } capture && microphoneMeter is { } meter)
        {
            meter.Value = capture.Peak;
            UpdateMicrophoneStatus();
        }
        try { UpdatePointerRegion(); }
        finally { if (!disposed) PointerRegionChanged?.Invoke(); }
    }
    void UpdatePointerRegion()
    {
        if (disposed) return;
        RefreshConnectionInfo();
        if (!owner.IsVisible || owner.WindowState == WindowState.Minimized || !ViewerOwnsForeground())
        {
            EndDrag(); ShortcutMenu.IsOpen = false; this.Hide(); edgeSince = null;
            return;
        }
        if (!isFullScreen) { this.Hide(); return; }
        if (!this.IsVisible) { this.Show(); UpdatePosition(force: true); }
        if (ShortcutMenu.IsOpen || dragging || this.IsMouseCaptureWithin)
        {
            keepUntil = DateTime.UtcNow.AddSeconds(1); return;
        }
        PixelPoint? pointer = TestPointer is null ? GetCursorPos(out var current) ? current : null : TestPointer();
        bool inside = pointer is {} p && p.X >= left && p.X < left + width && p.Y >= top && p.Y < top + height;
        var now = DateTime.UtcNow;
        if (inside)
        {
            if (!pointerInside) releaseInput?.Invoke();
            if (!expanded)
            {
                edgeSince ??= now;
                if (now - edgeSince.Value >= TimeSpan.FromMilliseconds(200)) Reveal();
            }
            else keepUntil = now.AddSeconds(1);
        }
        else
        {
            edgeSince = null;
            if (expanded && pin.IsChecked != true && showStatisticsHud.IsChecked != true && now >= keepUntil) expanded = false;
        }
        pointerInside = inside;
        UpdatePosition();
    }
    bool ViewerOwnsForeground()
    {
        nint foreground = GetForegroundWindow();
        nint viewer = new WindowInteropHelper(owner).Handle;
        const uint RootOwner = 3;
        return owner.IsActive || (foreground != 0 &&
            (foreground == handle || (viewer != 0 && GetAncestor(foreground, RootOwner) == viewer)));
    }
    void UpdatePosition(bool force = false)
    {
        if (disposed || handle == 0 || !isFullScreen || !owner.IsLoaded || owner.WindowState == WindowState.Minimized) return;
        var content = (FrameworkElement)owner.Content;
        if (content.ActualWidth <= 0) return;
        Point origin = content.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(owner);
        anchorLeft = (int)Math.Round(origin.X);
        anchorWidth = (int)Math.Round(content.ActualWidth * dpi.DpiScaleX);
        int nextWidth = Math.Min((int)Math.Round(MaximumWidth * dpi.DpiScaleX), anchorWidth);
        double expandedHeight = ExpandedHeight + (showStatisticsHud.IsChecked == true ? statisticsHud.Height : 0);
        int nextHeight = expanded ? (int)Math.Round(expandedHeight * dpi.DpiScaleY) : 2;
        int nextLeft = anchorLeft + (int)Math.Round(Math.Max(0, anchorWidth - nextWidth) * preferences.HorizontalPosition);
        int nextTop = (int)Math.Round(origin.Y);
        if (!force && (left, top, width, height) == (nextLeft, nextTop, nextWidth, nextHeight)) return;
        bar.Visibility = expanded ? Visibility.Visible : Visibility.Hidden;
        // Collapsed, the 2-pixel strip acts as an accent hint marking where the bar can be revealed.
        chrome.Background = (Brush)FindResource(expanded ? "BarBackground" : "BarHandle");
        chrome.BorderThickness = expanded ? new Thickness(1, 0, 1, 1) : new Thickness(0);
        this.Width = nextWidth / dpi.DpiScaleX; this.Height = nextHeight / dpi.DpiScaleY;
        this.UpdateLayout();
        if (SetWindowPos(handle, 0, nextLeft, nextTop, nextWidth, nextHeight, 0x214))
            (left, top, width, height) = (nextLeft, nextTop, nextWidth, nextHeight);
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true; timer.Stop(); timer.Tick -= Tick;
        owner.LocationChanged -= OwnerChanged; owner.SizeChanged -= OwnerChanged; owner.StateChanged -= OwnerChanged; owner.Closed -= OwnerClosed;
        ShortcutMenu.IsOpen = false; this.Close();
    }
}
