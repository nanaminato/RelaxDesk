using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Transport;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed record SmokeRequest(string Host, int Port, string Fingerprint, string Token, int Frames,
    bool RequireGpu, bool FixedMediaBudget);

internal sealed partial class SessionWindow : Window
{
    private readonly RelayEditor _relay = new() { IsVisible = false };
    private readonly ComboBox _network = new()
    {
        ItemsSource = new[] { "自动选择传输", "仅 TCP", "仅 UDP 视频" }, SelectedIndex = 0
    };
    private readonly ComboBox _route = new() { ItemsSource = new[] { "局域网直连", "通过 Relay 设备 ID 连接" }, SelectedIndex = 0 };
    private readonly TextBox _host = new() { PlaceholderText = "主机 IP 或名称", Width = 210 };
    private readonly TextBox _port = new() { Text = "48200", Width = 82 };
    private readonly TextBox _user = new() { PlaceholderText = "用户名", Width = 165 };
    private readonly TextBox _password = new() { PlaceholderText = "密码", PasswordChar = '●', Width = 165 };
    private readonly Button _connect = new() { Content = "连接" };
    private readonly Button _stop = new() { Content = "取消", IsVisible = false };
    private readonly TextBlock _status = new() { Text = "输入受控电脑的地址和 RelaxDesk 登录信息", VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _screens = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Border _videoSlot = new();
    private readonly VideoHost _video = new() { IsVisible = false };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 100, Width = 100 };

    private readonly DesktopLibrary _library;
    private readonly CheckBox _clipboard = new() { Content = "本次双向同步剪贴板（文字、HTML、图片）" };
    private SavedComputer? _selectedLogin;
    private readonly CheckBox _savePassword = new() { Content = "登录成功后将输入的密码保存到 Windows" };
    private readonly CheckBox _remember = new() { Content = "保存此电脑、指纹和本机设备身份" };
    private readonly StackPanel _devices = new() { Spacing = 8 };
    private readonly TextBox _search = new() { PlaceholderText = "搜索名称或地址" };
    private SavedComputer[] _entries = [];
    private DesktopAttempt? _current;
    private CancellationTokenSource? _lifetime;
    private bool _disconnecting;
    private bool _closing;

    internal SessionWindow(SmokeRequest? smoke, DesktopLibrary? devices = null)
    {
        _library = devices ?? new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk.Viewer.Desktop"));
        Title = "RelaxDesk · Windows 预览";
        Width = 1120;
        Height = 740;
        MinWidth = 880;
        Background = new SolidColorBrush(Color.Parse("#F2F5F9"));
        _user.Width = _password.Width = _connect.Width = 344;
        _host.PlaceholderText = "例如 192.168.1.10";
        _connect.HorizontalContentAlignment = HorizontalAlignment.Center;
        _connect.Classes.Add("accent");
        var address = new Grid { ColumnDefinitions = new("*,12,82") };
        address.Children.Add(_host);
        Grid.SetColumn(_port, 2);
        address.Children.Add(_port);
        _route.SelectionChanged += (_, _) =>
        {
            address.IsVisible = _route.SelectedIndex == 0;
            _relay.IsVisible = !address.IsVisible;
            _password.Text = "";
        };
        _remember.IsCheckedChanged += (_, _) =>
        {
            _savePassword.IsVisible = _remember.IsChecked == true;
            if (!_savePassword.IsVisible) _savePassword.IsChecked = false;
        };
        _savePassword.IsVisible = false;
        var login = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(32),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new StackPanel
            {
                Width = 344,
                Spacing = 14,
                Children =
            {
                new TextBlock { Text = "RelaxDesk", FontSize = 26, FontWeight = FontWeight.SemiBold },
                _route, address, _relay, _network, _user, _password, _remember, _savePassword, _clipboard, _connect,
                new TextBlock { Text = "首次连接请核对主机指纹。默认不保存密码。", FontSize = 12, TextWrapping = TextWrapping.Wrap }
            }
            }
        };
        var library = new StackPanel
        {
            Width = 320,
            MaxHeight = 490,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = "已保存的电脑", FontSize = 20, FontWeight = FontWeight.SemiBold },
                _wallpapers, _search, new ScrollViewer { MaxHeight = 370, Content = _devices }
            }
        };
        var home = new ScrollViewer
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 40,
                Children = { library, login }
            }
        };
        _wallpapers.Click += (_, _) =>
        {
            try { _library.SetWallpapers(_wallpapers.IsChecked == true); }
            catch (Exception error) when (CredentialError(error)) { _status.Text = "壁纸缩略图设置未保存"; }
            RefreshDevices();
        };
        Closed += (_, _) => ClearWallpapers();
        _search.TextChanged += (_, _) => ShowDevices();
        if (smoke is null) RefreshDevices();
        var full = new Button { Content = "全屏", IsVisible = false };
        full.Click += (_, _) => ToggleFull();
        _video.ToggleFullscreen = ToggleFull;
        _video.FocusToolbar = () => _stop.Focus();
        _video.Surface.LetWindowsHandleKey = (key, flags, _) => RemoteKeyboardKeys.IsLocalWindowsShortcut(key, flags);
        void ToggleFull()
        {
            if (_current is null) return;
            WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
            full.Content = WindowState == WindowState.FullScreen ? "退出全屏" : "全屏";
        }
        var audio = new StackPanel
        {
            IsVisible = false,
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { new TextBlock { Text = "音量", VerticalAlignment = VerticalAlignment.Center }, _volume }
        };
        _volume.ValueChanged += (_, _) => _current?.SetVolume(_volume.Value / 100);
        var zoom = new ComboBox { ItemsSource = new[] { "适应窗口", "原始尺寸", "125%", "150%" }, SelectedIndex = 0 };
        zoom.SelectionChanged += (_, _) =>
        {
            if (zoom.SelectedIndex >= 0) _current?.SetZoom(new[] { 0, 100, 125, 150 }[zoom.SelectedIndex]);
        };
        var quality = new ComboBox { PlaceholderText = "画质", ItemsSource = new[] { "30 FPS · 4 Mbps", "60 FPS · 8 Mbps", "60 FPS · 16 Mbps", "自动 · 办公" } };
        quality.SelectionChanged += (_, _) =>
        {
            int i = quality.SelectedIndex;
            if (i < 0 || _current is null) return;
            if (!_current.RequestQuality(i == 0 ? 30 : 60, 4_000_000 << i, automatic: i == 3))
            {
                quality.SelectedIndex = -1;
                _status.Text = "请等待画面就绪后重试";
            }
            else _status.Text = "已请求调整画质";
        };
        var sendText = new Button { Content = "输入文字" };
        sendText.Click += async (_, _) =>
        {
            if (_current is not { } attempt) return;
            var input = new TextBox { MaxLength = InputProtocol.MaximumTextUnits, AcceptsReturn = true, MinHeight = 90 };
            try
            {
                if (await Prompt("在本机完成输入法组词后发送", "", input, attempt.Token, "发送") && _current == attempt)
                {
                    if (!InputProtocol.TextValid(input.Text) || !attempt.TryInput(new("text", Text: input.Text)))
                        _status.Text = "文字未发送，请检查内容和会话状态";
                    else _video.Surface.FocusInput();
                }
            }
            catch (OperationCanceledException) { }
            finally { input.Text = ""; }
        };
        ConfigureTransfers();
        ConfigureMicrophone();
        var shortcuts = new MenuFlyout();
        foreach (var (shortcut, label) in new (RemoteShortcut, string)[]
        {
            (RemoteShortcut.Copy, "复制  Ctrl+C"), (RemoteShortcut.Paste, "粘贴  Ctrl+V"),
            (RemoteShortcut.Cut, "剪切  Ctrl+X"), (RemoteShortcut.SelectAll, "全选  Ctrl+A"),
            (RemoteShortcut.Undo, "撤销  Ctrl+Z"), (RemoteShortcut.Redo, "重做  Ctrl+Y"),
            (RemoteShortcut.Save, "保存  Ctrl+S"), (RemoteShortcut.Find, "查找  Ctrl+F"),
            (RemoteShortcut.AddressBar, "地址栏  Ctrl+L"), (RemoteShortcut.TaskManager, "任务管理器  Ctrl+Shift+Esc"),
            (RemoteShortcut.SwitchWindow, "切换窗口  Alt+Tab"), (RemoteShortcut.Explorer, "资源管理器  Win+E"),
            (RemoteShortcut.Desktop, "桌面  Win+D"), (RemoteShortcut.Run, "运行  Win+R"),
            (RemoteShortcut.CloseWindow, "关闭窗口  Alt+F4")
        })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                if (!IsActive || _current is not { } attempt || !attempt.SendShortcut(shortcut))
                {
                    _status.Text = "当前无法发送组合键";
                    return;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsActive && _current == attempt && !attempt.Token.IsCancellationRequested) _video.Surface.FocusInput();
                });
            };
            shortcuts.Items.Add(item);
        }
        var sendShortcut = new Button { Content = "发送组合键", Flyout = shortcuts };
        var statistics = new CheckBox { Content = "统计" };
        var details = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        DesktopAttempt? measured = null;
        PipelineCounters previous = default;
        timer.Tick += (_, _) =>
        {
            if (_current is not { } attempt || attempt.Submitted == 0)
            {
                details.Text = "等待画面…";
                measured = null;
                return;
            }
            var counters = attempt.Metrics.ReadCounters();
            var rate = PipelineRate.BetweenCounters(measured == attempt ? previous : default, counters);
            measured = attempt;
            previous = counters;
            var stages = attempt.Metrics.Snapshot(0, 0).Stages;
            string P95(string name) => stages.FirstOrDefault(stage => stage.Name == name)?.P95Milliseconds.ToString("F2") ?? "—";
            details.Text = $"{attempt.Paths} · {rate.FramesPerSecond:F1} FPS · {rate.ApplicationMegabitsPerSecond:F2} Mbps" +
                $" · 解码 P95 {P95("decode")} ms · 收帧至提交 P95 {P95("video_submit_latency")} ms" +
                $" · 剪贴板{(attempt.ClipboardActive ? "同步中" : "未同步")}";
        };
        statistics.IsCheckedChanged += (_, _) =>
        {
            details.IsVisible = statistics.IsChecked == true;
            if (details.IsVisible) timer.Start();
            else
            {
                timer.Stop();
                measured = null;
                details.Text = "";
            }
        };
        var controls = new WrapPanel { IsVisible = false, Children = { full, zoom, quality, sendText, sendShortcut, _transfer, _cancelTransfer, audio, _microphoneButton, _micDevices.Button, _muteMic, _micGain, statistics, _screens } };
        var bar = new StackPanel
        {
            Margin = new Thickness(14, 10),
            Spacing = 8,
            Children =
            { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
                Children = { _stop, _status } }, controls, details, _fileStatus, _micStatus }
        };
        DockPanel.SetDock(bar, Dock.Top);
        Content = new DockPanel { Children = { bar, new Grid { Children = { home, _videoSlot } } } };
        _connect.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_user.Text) || string.IsNullOrEmpty(_password.Text) && _selectedLogin?.CredentialId is null)
            {
                _status.Text = "请检查地址、端口、用户名和密码";
                return;
            }
            ConnectionEndpoint? endpoint = null;
            if (!_relay.IsVisible && (!int.TryParse(_port.Text, out int port) ||
                !ConnectionHistory.TryEndpoint(_host.Text?.Trim(), port, out endpoint)))
            {
                _status.Text = "请输入有效的主机地址";
                return;
            }
            ClearWallpapers();
            home.IsVisible = false;
            zoom.SelectedIndex = 0;
            quality.SelectedIndex = -1;
            _stop.IsVisible = controls.IsVisible = full.IsVisible = audio.IsVisible = true;
            await Connect(endpoint?.Address ?? "", endpoint?.Port ?? 48200, null);
            _savePassword.IsChecked = false;
            _clipboard.IsChecked = false;
            statistics.IsChecked = false;
            RefreshDevices();
            home.IsVisible = true;
            _stop.IsVisible = controls.IsVisible = full.IsVisible = audio.IsVisible = false;
            if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
            full.Content = "全屏";
            _screens.Children.Clear();
            if (_closing) Close();
        };
        _stop.Click += (_, _) => Disconnect();
        Closing += (_, e) =>
        {
            if (_lifetime is null) return;
            e.Cancel = true;
            _closing = true;
            Disconnect();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) _current?.SetVisible(WindowState != WindowState.Minimized);
        };
        if (smoke is not null)
        {
            home.IsVisible = bar.IsVisible = false;
            WindowState = WindowState.FullScreen;
            Opened += async (_, _) =>
            {
                await Task.Delay(150);
                int code = await Connect(smoke.Host, smoke.Port, smoke);
                Environment.ExitCode = code;
                Close();
            };
        }
    }

    private static bool CredentialError(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            CryptographicException or System.ComponentModel.Win32Exception or System.Security.SecurityException;

    private void RefreshDevices()
    {
        _selectedLogin = null;
        _password.PlaceholderText = "密码";
        try
        {
            _entries = _library.Load();
            _wallpapers.IsChecked = _library.WallpapersEnabled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException)
        {
            _entries = [];
            _status.Text = "设备库不可用，请检查当前用户的数据目录";
        }
        ShowDevices();
    }

    private void ShowDevices()
    {
        ClearWallpapers();
        _devices.Children.Clear();
        var query = _search.Text?.Trim() ?? "";
        foreach (var entry in _entries)
        {
            if (!entry.Address.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var label = entry.Relay is { } route ? $"{route.DeviceId} · {route.Directory.Origin.Host}" : entry.Address;
            var select = new Button { Content = label, Width = 230 };
            if (_wallpapers.IsChecked == true) AddWallpaper(select, entry.Id, label);
            select.Click += (_, _) =>
            {
                _route.SelectedIndex = entry.Relay is null ? 0 : 1;
                if (entry.Relay is { } target) _relay.Select(target);
                if (entry.Endpoint is { } endpoint)
                {
                    _host.Text = endpoint.Address;
                    _port.Text = endpoint.Port.ToString();
                }
                _selectedLogin = entry;
                _savePassword.IsChecked = false;
                _password.PlaceholderText = entry.CredentialId is null ? "密码" : "留空使用此电脑的已保存密码";
                _user.Text = entry.UserName;
                _password.Text = "";
                _remember.IsChecked = true;
                _password.Focus();
            };
            var remove = new Button { Content = "移除" };
            remove.Click += async (_, _) =>
            {
                if (!await Prompt("移除电脑并撤销本地指纹信任", entry.Address, null, CancellationToken.None, "移除")) return;
                try { _library.Forget(entry); }
                catch (Exception e) when (CredentialError(e))
                { _status.Text = "未能撤销信任，请重新检查设备记录"; }
                RefreshDevices();
            };
            _devices.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { select, remove } });
            if (entry.CredentialId is not null)
            {
                var forget = new Button { Content = "删除已保存的密码" };
                forget.Click += async (_, _) =>
                {
                    if (!await Prompt("仅删除密码，保留主机信任", label, null, CancellationToken.None, "删除密码")) return;
                    try { _library.SetPassword(entry, null); }
                    catch (Exception e) when (CredentialError(e)) { _status.Text = "请在 Windows 凭据管理器中检查密码是否已删除"; }
                    RefreshDevices();
                };
                _devices.Children.Add(forget);
            }
        }
        if (_devices.Children.Count == 0)
            _devices.Children.Add(new TextBlock { Text = _entries.Length == 0 ? "尚未保存电脑" : "没有匹配的电脑" });
    }

    private void Disconnect()
    {
        _disconnecting = true;
        _video.Surface.ReleaseInputCapture();
        if (_current is { } attempt) _ = attempt.Disconnect();
        else _lifetime?.Cancel();
    }

    private async Task<int> Connect(string host, int port, SmokeRequest? smoke)
    {
        using var lifetime = new CancellationTokenSource();
        DesktopIdentity? identity = null;
        var recovery = new ViewerRecovery();
        SignInHandoff? handoff = null;
        bool endAfterSignIn = false;
        var preferred = smoke is not null ? NetworkMode.Tcp : _network.SelectedIndex switch
        {
            1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto
        };
        bool temporaryTcp = false, requiresTcp = false;
        var password = _password.Text ?? "";
        bool savePassword = password.Length != 0 && _remember.IsChecked == true && _savePassword.IsChecked == true;
        bool saveFailed = false;
        Guid? usedCredential = null;
        Guid? selectedHost = null;
        _password.Text = "";
        var user = _user.Text?.Trim() ?? "";
        DeviceRelayTarget? route = null;
        string? approved = null;
        _lifetime = lifetime;
        _disconnecting = false;
        try
        {
            if (smoke is null && host.Length == 0)
            {
                _status.Text = "正在验证 Relay 和查询设备…";
                route = await _relay.Resolve(lifetime.Token);
                host = route.DeviceId;
            }
            while (true)
            {
                try { return await RunAttempt(); }
                catch (Exception error) when (smoke is null && !_disconnecting && approved is not null &&
                    !lifetime.IsCancellationRequested)
                {
                    if (endAfterSignIn)
                    {
                        _status.Text = "登录会话已结束";
                        return 0;
                    }
                    bool signingIn = handoff is not null;
                    var decision = recovery.Evaluate(error, true, true, signingIn, requiresTcp,
                        relay: signingIn ? handoff!.Relay is not null : route is not null);
                    if (!decision.Allowed) throw;
                    if (decision.Transport.ForceTcp && preferred == NetworkMode.Auto) temporaryTcp = true;
                    var delay = recovery.Schedule(error, signingIn);
                    var remaining = ConnectionRecovery.RecoveryWindow - recovery.Elapsed;
                    if (delay is null || remaining <= TimeSpan.Zero) throw;
                    lifetime.CancelAfter(remaining);
                    _status.Text = signingIn ? $"正在等待用户桌面（第 {recovery.Retry} 次）" : $"网络中断，正在重连（第 {recovery.Retry} 次）";
                    _screens.Children.Clear();
                    await Task.Delay(delay.Value, lifetime.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _status.Text = lifetime.IsCancellationRequested && !_disconnecting ? "恢复连接超时" : "已断开";
            return smoke is null ? 0 : 1;
        }
        catch (Exception error)
        {
            _status.Text = error switch
            {
                RemoteSessionEndedException { Reason: SessionEndReason.ReplacedByViewer } => "会话已被其他连接端接管",
                RemoteSessionEndedException => "主机已结束会话",
                UdpMediaUnavailableException => "UDP 视频不可用，请检查网络和 QUIC 支持",
                HostAdmissionException { Reason: "takeover-cancel-v5" } => "已取消接管",
                HostAdmissionException { Reason: "admission-busy-v5" or "admission-pending-v5" } => "主机已有会话或正在处理连接请求",
                HostAdmissionException { Reason: "admission-rdp-takeover-failed-v1" } => "未能接管 Windows 远程桌面会话",
                HostAdmissionException { Reason: "admission-stale-v5" } => "主机会话已改变，请重新连接",
                HostConsentRejectedException => "主机拒绝了连接请求",
                System.Security.Authentication.AuthenticationException => "身份验证失败，请核对主机指纹和登录信息",
                _ => $"连接失败 · {error.GetType().Name}"
            };
            if (smoke is not null) Console.Error.WriteLine(error.GetType().Name + " " + error.StackTrace);
            return 1;
        }
        finally { _lifetime = null; identity?.Dispose(); }

        async Task<int> RunAttempt()
        {
            lifetime.Token.ThrowIfCancellationRequested();
            var preference = handoff?.Preference ?? ConnectionPathPreference.Automatic;
            var directory = handoff is null ? route : handoff.Relay;
            using var guest = await ViewerGuestRoute.Open(directory, preference, WindowsDeviceKey.OpenDesktopViewer, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            var relay = guest is null ? directory : null;
            var endpoint = new ConnectionEndpoint(host, port);
            var saved = smoke is null ? _library.Load().SingleOrDefault(item => DesktopLibrary.Matches(item, endpoint, route)) : null;
            bool requestWallpaper = smoke is null && _wallpapers.IsChecked == true &&
                (saved is not null || _remember.IsChecked == true);
            Task pendingWallpaper = Task.CompletedTask;
            long connectedAt = 0;
            _videoSlot.Child = _video;
            _video.IsVisible = true;
            var surface = _video.Surface;
            DesktopAttempt? active = null;
            var defaults = ViewerPreferences.OfficeDefaults;
            var reorder = ViewerReorder.FromEnvironment(defaults.AdaptiveVideoReorder);
            bool available = guest is null && preferred != NetworkMode.Tcp && WindowsQuicDatagrams.ReadTlsProvider() is not null;
            bool startQuic = available && !temporaryTcp;
            bool auto = preferred == NetworkMode.Auto && startQuic;
            bool recover = available && temporaryTcp;
            using var transport = relay is null ? null : new DeviceRelayTransport(relay)
                { OpenViewerKey = WindowsDeviceKey.OpenDesktopViewer };
            using var client = new SessionClient
            {
                ClientPlatform = "Windows",
                Transport = (ISessionTransport?)guest ?? transport,
                DeviceProfileId = saved?.Id ?? Guid.Empty,
                DirectPathCache = guest is null && handoff is null && saved is not null ? ApprovedDirectPathCache.Desktop : null,
                ResumeSignInGrant = handoff?.Grant,
                RequiredDirectEndpoint = handoff?.Endpoint,
                PathPreference = preference,
                ConnectRelayQuic = startQuic && relay is not null ? WindowsQuicDatagrams.ConnectRelay : null,
                OpenIceVideo = handoff is not null || relay is null ? null : preference => LibjuiceIceVideoPath.TryOpen(preference),
                OpenRecoveryIceVideo = handoff is not null || relay is null ? null :
                    (preference, index) => LibjuiceIceVideoPath.TryOpen(preference, stunAttempt: index),
                Network = guest is not null || temporaryTcp || !available && preferred == NetworkMode.Auto ? NetworkMode.Tcp : preferred,
                ConnectQuic = !available ? null : _weakProbe is null ? WindowsQuicDatagrams.Connect : _weakProbe.Connect,
                RequestQuicRecovery = auto || recover,
                RecoverDirectQuicAfterTcpReconnect = recover,
                RecoverIceAfterTcpReconnect = handoff is null && recover && relay is not null && LibjuiceIceVideoPath.Available,
                RequestControlFallback = smoke is null,
                RequestDirectControlMigration = guest is null && smoke is null && handoff is null,
                RequestQuicControl = available,
                RequestQuicFile = startQuic,
                RequestQuicAttachments = startQuic,
                SupportsSystemOpus = smoke is null && SystemAudioOpus.IsPackaged,
                RequestedInitialVideoSettings = smoke is null ? new(defaults.FramesPerSecond, defaults.Bitrate, 1) : null,
                AudioQuality = defaults.AudioQuality,
                ControlFallbackCommitted = () => Dispatcher.UIThread.Post(() =>
                {
                    if (active is not null && _current == active) active.Release();
                }),
                RequestTcpVideoRebind = true,
                RequestKeyFrameRepair = available,
                RequestPredictionParityBudgetPercent = available ? defaults.PredictionParityBudgetPercent : 0,
                AdaptiveReorder = reorder.Adaptive,
                ReorderBudget = reorder.WindowMs == 0 ? null : frame => active?.ReorderBudget(frame, reorder) ?? 0,
                VideoBootstrapStalled = auto ? () => active?.BootstrapStalled() == true : null,
                ProtectControlOnVideoFallback = auto && relay is null,
                RequestWallpaperThumbnail = requestWallpaper,
                RequestPointerCompression = true,
                OfferMicrophone = smoke is null && MicrophoneOpusEncoder.IsPackaged,
                OpenDeviceKey = smoke is null ? () => identity!.Open() : null,
                RequestTotp = ct => Dispatcher.UIThread.InvokeAsync(() => Totp(ct, identity?.Id is not null))
            };
            DisplayWindows? windows = null;
            using var attempt = active = new DesktopAttempt(client, surface, a => Dispatcher.UIThread.Post(a), Ready, smoke?.Frames ?? 0,
                syncClipboard: smoke is null && _clipboard.IsChecked == true)
            {
                MarkerProbe = _inputMarkerProbe,
                FrameForVerification = _weakProbe is null ? null : _weakProbe.Frame,
                PongForVerification = _weakProbe is null ? null : _weakProbe.Pong,
                AutomaticCeiling = client.RequestedInitialVideoSettings,
                RemoteFilesAvailable = () =>
                {
                    if (_current != active || active?.Files?.Enabled != true || !_transfer.IsEnabled) return;
                    _fileStatus.IsVisible = true;
                    _fileStatus.Text = "远端已复制文件，可通过“文件传输”接收";
                }
            };
            windows = new DisplayWindows(this, attempt);
            using var registration = lifetime.Token.Register(attempt.Stop);
            _current = attempt;
            _status.Text = "正在连接，等待身份验证和主机批准…";
            _stop.Content = "取消";
            attempt.SetVolume(_volume.Value / 100);
            surface.InputFocusLost = attempt.Release;
            surface.InputCaptureLost = attempt.ReleaseButtons;
            surface.RenderInvalidated = attempt.Redraw;
            surface.InputBacklogExceeded = attempt.Stop;
            surface.RichInput = attempt.Input;
            surface.PointerMove = attempt.Move;
            surface.PreparePointerAction = keepHeld => IsActive ? attempt.PreparePointerModifiers(keepHeld) : null;
            try
            {
                if (smoke is null)
                {
                    if (password.Length == 0)
                    {
                        try
                        {
                            password = _library.ReadPassword(saved, _selectedLogin, user) ?? "";
                            usedCredential = saved?.CredentialId;
                        }
                        catch (Exception error) when (CredentialError(error)) { password = ""; }
                        if (password.Length == 0)
                        {
                            _status.Text = "找不到匹配的已保存密码，请重新选择电脑或输入密码";
                            return 1;
                        }
                    }
                    if (usedCredential is not null && saved?.CredentialId != usedCredential)
                        throw new System.Security.Authentication.AuthenticationException("Saved password changed");
                    bool differentUser = saved?.CredentialId is not null && saved.UserName != user;
                    if (differentUser && savePassword)
                    {
                        _status.Text = "此电脑已有其他用户的密码。取消保存密码可临时登录，或先删除原密码。";
                        return 1;
                    }
                    identity ??= new DesktopIdentity(differentUser ? null : saved, !differentUser && _remember.IsChecked == true);
                    if (approved is not null && (selectedHost != saved?.Id || saved is not null && saved.VerifiedHostFingerprint != approved))
                        throw new System.Security.Authentication.AuthenticationException("Saved identity changed");
                    var pin = approved ?? saved?.VerifiedHostFingerprint ?? "";
                    if (route is not null && pin.Length != 0 && !route.MatchesFingerprint(pin))
                        throw new System.Security.Authentication.AuthenticationException("Relay identity changed");
                    await client.ConnectWithPassword(host, port, pin, user, password,
                        (presented, ct) => route is not null && !route.MatchesFingerprint(presented)
                            ? Task.FromResult(false) : Dispatcher.UIThread.InvokeAsync(() => Confirm(presented, ct)),
                        attempt.Token, reconnectOnly: approved is not null,
                        confirmTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, false, ct),
                        confirmRdpTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, true, ct));
                    attempt.Token.ThrowIfCancellationRequested();
                    if (approved is null && !differentUser && (saved is not null || _remember.IsChecked == true))
                    {
                        var record = _library.Remember(endpoint, user, client.VerifiedFingerprint, saved, route, identity.Id);
                        identity.Committed();
                        if (savePassword)
                        {
                            try { _library.SetPassword(record, password); }
                            catch (Exception error) when (CredentialError(error)) { saveFailed = true; }
                        }
                    }
                    selectedHost = saved?.Id ?? identity.Id;
                    if (requestWallpaper && !differentUser && selectedHost is Guid wallpaperId)
                    {
                        string fingerprint = client.VerifiedFingerprint;
                        attempt.WallpaperReceived = (jpeg, digest) =>
                            pendingWallpaper = StoreWallpaper(wallpaperId, fingerprint, jpeg, digest);
                    }
                    approved = client.VerifiedFingerprint;
                    handoff = null;
                    endAfterSignIn = client.EndAfterSignIn;
                    connectedAt = Stopwatch.GetTimestamp();
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                else
                {
                    if (host != "127.0.0.1" || smoke.Frames is < 1 or > 1800 ||
                        string.IsNullOrEmpty(smoke.Fingerprint) || string.IsNullOrEmpty(smoke.Token)) throw new InvalidDataException();
                    await client.Connect(host, port, smoke.Fingerprint, smoke.Token, attempt.Token);
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                await attempt.Run();
                if (smoke is not null)
                {
                    Content = null;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    bool released = GraphicsDiagnostics.Resources().Empty;
                    string renderer = attempt.BitmapFrames == 0 ? "d3d11" : "cpu-or-fallback";
                    bool pass = released && (!smoke.RequireGpu || attempt.BitmapFrames == 0 && attempt.ReadbackBytes == 0) && attempt.Submitted >= smoke.Frames * .9 && attempt.Received == smoke.Frames;
                    Console.WriteLine("viewer_result " + JsonSerializer.Serialize(new
                    {
                        client = "avalonia",
                        pid = Environment.ProcessId,
                        scenario = smoke.RequireGpu ? "gpu" : "compatibility",
                        renderer,
                        received = attempt.Received,
                        submitted = attempt.Submitted
                    }));
                    Console.WriteLine((pass ? "PASS Avalonia " : "FAIL Avalonia ") + $"renderer={renderer} gpu_frames={attempt.Submitted - attempt.BitmapFrames} cpu_frames={attempt.BitmapFrames} full_frame_readback_bytes={attempt.ReadbackBytes} gpu_busy={attempt.Busy} resources_empty={released} received_frames={attempt.Received} " +
                        attempt.Metrics.Report(attempt.Received - attempt.Submitted, 0));
                    return pass ? 0 : 1;
                }
                _status.Text = saveFailed ? "已断开，密码保存未确认，请检查 Windows 凭据管理器" : "已断开";
                return 0;
            }
            catch (Exception error) when (connectedAt != 0 && !endAfterSignIn && ConnectionRecovery.IsTransient(error))
            {
                handoff = SignInHandoff.From(client);
                throw;
            }
            finally
            {
                if (connectedAt != 0 && attempt.Received > 0 && Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromSeconds(30))
                    recovery.Stable();
                requiresTcp = client.RequiresTcpRecovery;
                windows.End();
                _current = null;
                RefreshMicrophone();
                _transfer.IsEnabled = true;
                _fileStatus.IsVisible = _cancelTransfer.IsVisible = false;
                _fileStatus.Text = "";
                _video.IsVisible = false;
                surface.RichInput = null;
                surface.PointerMove = null;
                surface.PreparePointerAction = null;
                surface.InputBacklogExceeded = surface.InputFocusLost = surface.InputCaptureLost = surface.RenderInvalidated = null;
                surface.ReleaseInputCapture();
                surface.SetHostPointer(false);
                // The worker has retired. Drop the native child and its last
                // pixels before a new login can attach to the same window.
                _videoSlot.Child = null;
                await pendingWallpaper;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }

            void Ready(DisplaySessionInfo? state)
            {
                if (active is null || _current != active || active.Token.IsCancellationRequested || state is null) return;
                _status.Text = state.Unavailable ? "显示器不可用，请切换显示器" : active.BitmapFrames > 0 ? "已连接 · 兼容显示" : "已连接 · H.264";
                if (saveFailed) _status.Text += " · 密码保存未确认";
                _stop.Content = "断开";
                RefreshMicrophone();
                windows!.CloseAll();
                _screens.Children.Clear();
                if (active.Regions(state).Length > 1)
                {
                    var separate = new Button { Content = "分屏窗口" };
                    separate.Click += (_, _) =>
                    {
                        if (_current == active && !active.Token.IsCancellationRequested) windows.Open(state);
                    };
                    _screens.Children.Add(separate);
                }
                foreach (var id in state.Allowed)
                {
                    var button = new Button { Content = id, IsEnabled = id != state.Selected };
                    button.Click += (_, _) =>
                    {
                        if (_current != active || active.Token.IsCancellationRequested) return;
                        windows.CloseAll();
                        active.Select(id);
                    };
                    _screens.Children.Add(button);
                }
                if (!state.Unavailable) surface.FocusInput();
            }
        }

    }

    private Task<bool> ConfirmTakeover(DesktopAttempt attempt, bool rdp, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_current != attempt || attempt.Token.IsCancellationRequested || ct.IsCancellationRequested) return false;
            var warning = rdp ? "接管将断开当前的 Windows 远程桌面（RDP）客户端。" : "接管将断开当前正在控制这台电脑的 RelaxDesk 客户端。";
            return await Prompt("是否接管已有会话？", warning, null, ct, "断开现有连接并接管") &&
                _current == attempt && !attempt.Token.IsCancellationRequested;
        });

    private async Task<bool> Confirm(string pin, CancellationToken ct) =>
        await Prompt("请通过可信渠道逐字核对主机 SHA-256 指纹", pin, null, ct);

    private async Task<TotpAnswer?> Totp(CancellationToken ct, bool persistent)
    {
        var code = new TextBox { MaxLength = 6, PasswordChar = '●' };
        var remember = new CheckBox { Content = "请求主机记住此设备", IsVisible = persistent };
        var form = new StackPanel { Spacing = 8, Children = { code, remember } };
        return await Prompt("输入动态验证码", "", form, ct) ? new(code.Text ?? "", persistent && remember.IsChecked == true) : null;
    }

    private async Task<bool> Prompt(string title, string text, Control? field, CancellationToken ct, string? accept = null)
    {
        ct.ThrowIfCancellationRequested();
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 14 };
        var dialog = new Window
        {
            Title = title,
            Width = 680,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };
        if (field is null) panel.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        else panel.Children.Add(field);
        var yes = new Button { Content = accept ?? (field is null ? "指纹完全一致，继续" : "验证") };
        var no = new Button { Content = "取消" };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { no, yes } });
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(this) && !ct.IsCancellationRequested;
    }
}
