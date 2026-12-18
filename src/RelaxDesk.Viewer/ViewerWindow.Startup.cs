using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Verification;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow : Window
{
    private DispatcherTimer? _previewTimer;
    private bool _previewing;
    private WindowState _previousWindowState;
    private bool _fullScreen;
    private AccessGate? _sessionPermissions;
    private NativeVideoHost? _nativeView;
    private readonly PressedInputs _heldInputs = new();
    private TaskCompletionSource _connectionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;
    private readonly OutgoingControlQueue _outgoing = new(256);
    private CancellationTokenSource? _session;
    private long _sequence;
    private Action<MediaFrame>? _pointerFrameForVerification;
    private Action<MediaDecoder, MediaFrame>? _decoderForVerification;
    private bool _chromaStageTimingForVerification;
    private Func<MediaFrame, bool>? _deferGpuPresentForVerification;
    private bool _requestPointerSyncForVerification = true;
    private bool _allowVideoScalingForVerification;
    private readonly ViewerSmokeSettings? _smoke;
    private int _smokeFrames;
    private bool _gatewayStopRequested;
    private SessionTrafficSnapshot? _lastChannelTraffic;

    public ViewerWindow(ViewerSmokeSettings? smoke = null) : this(smoke, managed: false) { }

    internal ViewerWindow(ViewerSmokeSettings? smoke, bool managed)
    {
        _smoke = smoke;
        _managedComputer = managed;
        ConfigureInterface();
        connect.Click += async (_, _) =>
        {
            try
            {
                if (App.VerificationMode) ApplyInvitation();
                await ConnectVideo(fullControl: true);
            }
            catch (Exception error) { status.Text = error.Message; ShowConnectionError(error, "configuration"); }
        };
        disconnect.Click += (_, _) => { StopLocalPreview(); StopConnection(); };
        Closed += (_, _) => { StopLocalPreview(); StopConnection(); };
        ConfigurePointerInput();
        image.LostKeyboardFocus += (_, _) => ReleaseHeldInputs();
        Activated += (_, _) => FocusRemoteSurface();
        Deactivated += (_, _) => ReleaseHeldInputs();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) ReleaseHeldInputs(); };
        Closing += async (_, e) =>
        {
            if (_session is null && _connectionRun is null) return;
            e.Cancel = true; if (_closing) return; _closing = true;
            StopConnection(); await _connectionEnded.Task; _closing = false; Close();
        };
        if (smoke is not null) ConfigureSmokeStartup(smoke);
    }

    private void ConfigureSmokeStartup(ViewerSmokeSettings smoke)
    {
        if (smoke.RequiredDisplayGeneration > 0)
            _sessionDeviceKeyForVerification = () => System.Security.Cryptography.ECDsa.Create(
                System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        ShowActivated = false;
        Topmost = true;
        gpuRendering.IsChecked = smoke.Renderer == "gpu";
        host.Text = smoke.Host;
        port.Text = smoke.Port.ToString();
        fingerprint.Text = smoke.Fingerprint;
        token.Password = smoke.Token;
        if (smoke.VideoSettingsTest) pictureMode.SelectedIndex = 0;
        if (smoke.BitmapProbeCodec is { } probeCodec)
        {
            if (smoke.BitmapProbeRemoteMotion) Topmost = false;
            pictureMode.SelectedIndex = probeCodec switch { MediaCodec.DeflateBgra => 4, MediaCodec.H264444 => 5, _ => 0 };
            autoConnectionQuality.IsChecked = false;
            startFullScreen.IsChecked = false;
        }
        if (smoke.SavedUserName is { } savedUser)
        {
            loginName.Text = savedUser;
            token.Password = smoke.Token;
            if (smoke.GatewayAuto) networkMode.SelectedIndex = 0;
            else if (!smoke.RequireUdp && !smoke.AutoRecoveryTest) networkMode.SelectedIndex = 1;
        }
        pinnedConnection.IsChecked = smoke.SavedUserName is null && !string.IsNullOrEmpty(smoke.Fingerprint);
        if (smoke.ConnectionCode is not null) { invitation.Text = smoke.ConnectionCode; fingerprint.Clear(); token.Clear(); }
        Loaded += async (_, _) =>
        {
            ApplyInvitation();
            await ConnectVideo();
            if (smoke.ReconnectTest) return;
            if (!smoke.FixedMediaBudget && _smokeFrames < smoke.Frames)
            {
                Console.Error.WriteLine("WPF render smoke incomplete: " + status.Text);
                Environment.ExitCode = 1;
            }
            Close();
        };
    }

    private void Send(int code, bool up, int x = 0, int y = 0) => Send(code, up, x, y, discardOnBacklog: false);

    private void Send(int code, bool up, int x, int y, bool discardOnBacklog)
    {
        if (_smoke is not null || !_inputAuthorized || !_viewportInputReady || _session is null || _session.IsCancellationRequested) return;
        if (_inputVersion == 2)
        {
            SendRich(code switch
            {
                0 => new("move", X: x, Y: y),
                256 => new("button", Button: 1, Up: up),
                257 => new("button", Button: 2, Up: up),
                258 => new("wheel", WheelY: 120),
                259 => new("wheel", WheelY: -120),
                _ => new("key", VirtualKey: code, Up: up)
            }, discardOnBacklog);
            return;
        }
        if (!_outgoing.Writer.TryWrite(new Packet("input", ++_sequence, X: x, Y: y, Code: code, Up: up)))
        {
            if (discardOnBacklog) Interlocked.Increment(ref _droppedPointerMoves);
            else _session.Cancel();
            return;
        }
        _heldInputs.Update(code, up);
    }

    private void ReleaseMouseButtons()
    {
        foreach (var input in _richHeld.ReleaseButtons()) SendRich(input, discardOnBacklog: false, heldRelease: true);
        foreach (int code in _heldInputs.ReleaseButtons()) Send(code, true);
    }

    private void ReleaseHeldInputs()
    {
        _forwardingKeys.Clear();
        foreach (var input in _richHeld.ReleaseAll()) SendRich(input, discardOnBacklog: false, heldRelease: true);
        foreach (int code in _heldInputs.ReleaseAll()) Send(code, true);
        if (Mouse.Captured == image) Mouse.Capture(null);
        _nativeView?.ReleaseInputCapture();
    }

    private void ExerciseWindow(int count)
    {
        if (_smoke?.IdleSessionTest == true && count == 1)
        {
            var idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_smoke.GatewayAuto ? 38 : 25) };
            var owner = _session;
            idle.Tick += (_, _) =>
            {
                idle.Stop();
                if (!ReferenceEquals(owner, _session)) return;
                _gatewayStopRequested = _smoke.GatewayProbe;
                Close();
            };
            idle.Start();
        }
        if (_smoke?.IdleRepaintTest == true && count == 1)
        {
            int step = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (_, _) =>
            {
                step++;
                switch (step)
                {
                    case 1: Width = 960; Height = 640; break;
                    case 2: WindowState = WindowState.Minimized; break;
                    case 3: WindowState = WindowState.Normal; break;
                    case 4: Width = 1280; Height = 800; break;
                    case 5: timer.Stop(); Close(); break;
                }
            };
            timer.Start();
        }
        if (_smoke?.ExerciseWindow == true)
        {
            switch (count)
            {
                case 10:
                    Width = 960; Height = 640;
                    break;
                case 20:
                {
                    WindowState = WindowState.Minimized;
                    var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                    restore.Tick += (_, _) => { restore.Stop(); WindowState = WindowState.Normal; };
                    restore.Start();
                    break;
                }
                case 30:
                    Width = 1280; Height = 800;
                    break;
            }
        }
        if (_smoke?.CloseWhileStreaming == true && count >= _smoke.Frames) Close();
    }

    private Task<AttemptResult> ConnectVideoAttempt(ConnectionTarget target, string? previousPin, CancellationToken lifetime,
        Action onConnected, ViewerPreferences? connectionPreferences = null) =>
        new ConnectionAttemptRunner(this, target, previousPin, lifetime, onConnected, connectionPreferences).RunAsync();
}
