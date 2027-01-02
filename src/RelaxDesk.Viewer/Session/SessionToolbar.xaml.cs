using RelaxDesk.Windows.Diagnostics;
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

    private readonly PresentedVideoPath _videoPath = new();
    private PresentedVideoPath.Snapshot? _lastMediaPath;
    internal string MediaPathText => _mediaPath;
    internal PresentedVideoDiagnostic? PresentedVideoForDiagnostics =>
        _lastMediaPath is { } snapshot ? PresentedVideoDiagnostic.From(snapshot) : null;
    internal int CpuLimitedHeight(int generation) =>
        _lastMediaPath?.Status is { SoftwarePacingLimited: true } status && status.VideoGeneration == generation ? status.Height : 0;

    public void SetMediaPath(MediaFrame frame, bool gpu, string? fallback = null, bool? hardwareDecoded = null,
        EncoderFallbackReason runtimeFallback = EncoderFallbackReason.None)
    {
        _videoPath.Present(frame, gpu, fallback, hardwareDecoded, runtimeFallback);
        RefreshMediaPath();
    }

    public void SetEncoderStatus(long frameSequence, VideoEncoderStatus status)
    {
        _videoPath.Receive(frameSequence, status);
        if (_lastMediaPath is { } current && frameSequence <= current.Frame.Sequence) RefreshMediaPath();
    }

    private void RefreshMediaPath()
    {
        if (_videoPath.Read() is not { } current) return;
        var previous = _lastMediaPath;
        _lastMediaPath = current;
        if (previous is { } last && last.Status == current.Status &&
            last.Frame with { Sequence = current.Frame.Sequence } == current.Frame) return;
        _mediaPath = current.Format();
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
        _videoPath.Reset(); _lastMediaPath = null; _mediaPath = Strings.Get("Ui.SessionToolbar.Text410"); ToolTip = null;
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

}
