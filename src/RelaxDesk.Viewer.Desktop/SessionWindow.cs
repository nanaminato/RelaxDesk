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

namespace RelaxDesk.Viewer.Desktop;

internal sealed record SmokeRequest(string Host, int Port, string Fingerprint, string Token, int Frames,
    bool RequireGpu, bool FixedMediaBudget);

internal sealed class SessionWindow : Window
{
    private readonly TextBox _host = new() { PlaceholderText = "主机 IP 或名称", Width = 210 };
    private readonly TextBox _port = new() { Text = "48200", Width = 82 };
    private readonly TextBox _user = new() { PlaceholderText = "用户名", Width = 165 };
    private readonly TextBox _password = new() { PlaceholderText = "密码", PasswordChar = '●', Width = 165 };
    private readonly Button _connect = new() { Content = "连接" };
    private readonly Button _stop = new() { Content = "取消", IsVisible = false };
    private readonly TextBlock _status = new() { Text = "输入受控电脑的地址和 RelaxDesk 登录信息", VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _screens = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly VideoHost _video = new() { IsVisible = false };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 100, Width = 100 };

    private DesktopAttempt? _current;
    private bool _closing;

    internal SessionWindow(SmokeRequest? smoke)
    {
        Title = "RelaxDesk · Windows 预览";
        Width = 1120;
        Height = 740;
        MinWidth = 880;
        Background = new SolidColorBrush(Color.Parse("#F2F5F9"));
        _host.Width = _user.Width = _password.Width = _connect.Width = 344;
        _host.PlaceholderText = "例如 192.168.1.10";
        _connect.HorizontalContentAlignment = HorizontalAlignment.Center;
        _connect.Classes.Add("accent");
        var address = new Grid { ColumnDefinitions = new("*,12,82") };
        _host.Width = double.NaN;
        address.Children.Add(_host);
        Grid.SetColumn(_port, 2);
        address.Children.Add(_port);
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
                new TextBlock { Text = "连接局域网电脑", FontSize = 17 },
                new TextBlock { Text = "主机地址和端口" }, address, _user, _password, _connect,
                new TextBlock { Text = "每次连接都需核对主机指纹。密码仅用于本次登录。", FontSize = 12, TextWrapping = TextWrapping.Wrap }
            }
            }
        };
        var full = new Button { Content = "全屏", IsVisible = false };
        full.Click += (_, _) =>
        {
            WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
            full.Content = WindowState == WindowState.FullScreen ? "退出全屏" : "全屏";
        };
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
        var quality = new ComboBox { PlaceholderText = "画质", ItemsSource = new[] { "30 FPS · 4 Mbps", "60 FPS · 8 Mbps", "60 FPS · 16 Mbps" } };
        quality.SelectionChanged += (_, _) =>
        {
            int i = quality.SelectedIndex;
            if (i < 0 || _current is null) return;
            if (!_current.RequestQuality(i == 0 ? 30 : 60, 4_000_000 << i))
            {
                quality.SelectedIndex = -1;
                _status.Text = "请等待画面就绪后重试";
            }
            else _status.Text = "已请求调整画质";
        };
        var controls = new WrapPanel { IsVisible = false, Children = { full, zoom, quality, audio, _screens } };
        var bar = new StackPanel
        {
            Margin = new Thickness(14, 10),
            Spacing = 8,
            Children =
            { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
                Children = { _stop, _status } }, controls }
        };
        DockPanel.SetDock(bar, Dock.Top);
        Content = new DockPanel { Children = { bar, new Grid { Children = { login, _video } } } };
        _connect.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_host.Text) || !int.TryParse(_port.Text, out int port) || port is < 1 or > 65535 ||
                string.IsNullOrWhiteSpace(_user.Text) || string.IsNullOrEmpty(_password.Text))
            {
                _status.Text = "请检查地址、端口、用户名和密码";
                return;
            }
            login.IsVisible = false;
            zoom.SelectedIndex = 0;
            quality.SelectedIndex = -1;
            _stop.IsVisible = controls.IsVisible = full.IsVisible = audio.IsVisible = true;
            await Connect(_host.Text.Trim(), port, null);
            login.IsVisible = true;
            _stop.IsVisible = controls.IsVisible = full.IsVisible = audio.IsVisible = false;
            if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
            full.Content = "全屏";
            _screens.Children.Clear();
            if (_closing) Close();
        };
        _stop.Click += (_, _) => Disconnect();
        Closing += (_, e) =>
        {
            if (_current is null) return;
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
            login.IsVisible = bar.IsVisible = false;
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

    private void Disconnect()
    {
        _video.Surface.ReleaseInputCapture();
        if (_current is { } attempt) _ = attempt.Disconnect();
    }

    private async Task<int> Connect(string host, int port, SmokeRequest? smoke)
    {
        _video.IsVisible = true;
        var surface = _video.Surface;
        using var client = new SessionClient
        {
            ClientPlatform = "Windows",
            Network = NetworkMode.Tcp,
            RequestPointerCompression = true,
            OpenDeviceKey = smoke is null ? () => ECDsa.Create(ECCurve.NamedCurves.nistP256) : null,
            RequestTotp = ct => Dispatcher.UIThread.InvokeAsync(() => Totp(ct))
        };
        DesktopAttempt? active = null;
        using var attempt = active = new DesktopAttempt(client, surface, a => Dispatcher.UIThread.Post(a), Ready, smoke?.Frames ?? 0);
        _current = attempt;
        _status.Text = "正在连接，等待身份验证和主机批准…";
        _stop.Content = "取消";
        attempt.SetVolume(_volume.Value / 100);
        surface.InputFocusLost = attempt.Release;
        surface.InputCaptureLost = attempt.ReleaseButtons;
        surface.RenderInvalidated = attempt.Redraw;
        surface.InputBacklogExceeded = attempt.Stop;
        surface.RichInput = attempt.Input;
        try
        {
            if (smoke is null)
            {
                var password = _password.Text!;
                _password.Text = "";
                await client.ConnectWithPassword(host, port, "", _user.Text!.Trim(), password,
                    (pin, ct) => Dispatcher.UIThread.InvokeAsync(() => Confirm(pin, ct)), attempt.Token);
            }
            else
            {
                if (host != "127.0.0.1" || !smoke.RequireGpu || smoke.Frames is < 1 or > 1800 ||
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
                bool pass = released && attempt.ReadbackBytes == 0 && attempt.Submitted >= smoke.Frames * .9 && attempt.Received == smoke.Frames;
                Console.WriteLine("viewer_result " + JsonSerializer.Serialize(new
                {
                    client = "avalonia",
                    pid = Environment.ProcessId,
                    scenario = "gpu",
                    renderer = "d3d11",
                    received = attempt.Received,
                    submitted = attempt.Submitted
                }));
                Console.WriteLine((pass ? "PASS Avalonia " : "FAIL Avalonia ") + $"renderer=d3d11 gpu_frames={attempt.Submitted} cpu_frames=0 full_frame_readback_bytes={attempt.ReadbackBytes} gpu_busy={attempt.Busy} resources_empty={released} received_frames={attempt.Received} " +
                    attempt.Metrics.Report(attempt.Received - attempt.Submitted, 0));
                return pass ? 0 : 1;
            }
            _status.Text = "已断开";
            return 0;
        }
        catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested)
        {
            _status.Text = "已断开";
            return smoke is null ? 0 : 1;
        }
        catch (Exception error)
        {
            _status.Text = $"连接失败 · {error.GetType().Name}";
            if (smoke is not null) Console.Error.WriteLine(error.GetType().Name + " " + error.StackTrace);
            return 1;
        }
        finally
        {
            _current = null;
            _video.IsVisible = false;
            surface.RichInput = null;
            surface.InputBacklogExceeded = surface.InputFocusLost = surface.InputCaptureLost = surface.RenderInvalidated = null;
            surface.ReleaseInputCapture();
            surface.SetHostPointer(false);
        }

        void Ready(DisplaySessionInfo? state)
        {
            if (active is null || _current != active || active.Token.IsCancellationRequested || state is null) return;
            _status.Text = "已连接 · H.264";
            _stop.Content = "断开";
            _screens.Children.Clear();
            foreach (var id in state.Allowed)
            {
                var button = new Button { Content = id, IsEnabled = id != state.Selected };
                button.Click += (_, _) => active.Select(id);
                _screens.Children.Add(button);
            }
            surface.FocusInput();
        }
    }

    private async Task<bool> Confirm(string pin, CancellationToken ct) =>
        await Prompt("请通过可信渠道逐字核对主机 SHA-256 指纹", pin, null, ct);

    private async Task<TotpAnswer?> Totp(CancellationToken ct)
    {
        var code = new TextBox { MaxLength = 6, PasswordChar = '●' };
        return await Prompt("输入动态验证码", "", code, ct) ? new(code.Text ?? "", false) : null;
    }

    private async Task<bool> Prompt(string title, string text, TextBox? field, CancellationToken ct)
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
        var yes = new Button { Content = field is null ? "指纹完全一致，继续" : "验证" };
        var no = new Button { Content = "取消" };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { no, yes } });
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(this) && !ct.IsCancellationRequested;
    }
}
