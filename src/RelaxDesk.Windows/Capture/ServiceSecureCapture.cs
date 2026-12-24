using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Capture;

// Called only on the SYSTEM worker capture thread for its authorized Winlogon scope.
// DXGI preserves composed consent UI; GDI is an explicit compatibility fallback.
internal sealed class ServiceSecureCapture(WindowsDisplaySelection selection, Action<string>? diagnostic,
    ServiceDesktopWorker.SecureCaptureScope scope) : IDisposable
{
    private readonly Dictionary<string, DxgiCaptureBackend> _captures = [];
    private readonly DisplayInfo[] _displays = selection.Topology
        .Where(d => selection.Device == "all" || d.Id == selection.Device)
        .ToArray();
    private Desktop? _gdiDesktop;
    private byte[]? _outputBuffer;
    private byte[]? _scratchBuffer;
    private bool _useGdi, _reported, _hasDeliveredFrame, _lastIncludePointer;

    public bool OwnsBuffer(byte[] buffer) => ReferenceEquals(buffer, _outputBuffer);

    public bool Capture(bool includePointer, bool allowUnchanged, out byte[]? pixels)
    {
        if ((long)selection.Bounds.Width * selection.Bounds.Height > ServiceDesktopProtocol.MaximumPixels)
            throw new InvalidDataException("Secure output exceeds frame bound");
        if (_useGdi)
        {
            pixels = Gdi(includePointer);
            _hasDeliveredFrame = true;
            _lastIncludePointer = includePointer;
            return true;
        }

        int outputLength = checked(selection.Bounds.Width * selection.Bounds.Height * 4);
        if (_outputBuffer is null || _outputBuffer.Length != outputLength)
        {
            if (_outputBuffer is not null) CryptographicOperations.ZeroMemory(_outputBuffer);
            _outputBuffer = new byte[outputLength];
        }

        try
        {
            int timeoutMs = _hasDeliveredFrame ? 16 : 50;
            bool canReturnUnchanged = _hasDeliveredFrame && allowUnchanged && _lastIncludePointer == includePointer;

            if (_displays.Length == 1)
            {
                var display = _displays[0];
                if (display.Rotation != 0) throw new NotSupportedException("Rotated secure desktop requires GDI compatibility");
                if (!_captures.TryGetValue(display.Id, out var capture))
                    _captures.Add(display.Id, capture = new(display.Id, false, scope));

                var next = capture.Capture(timeoutMs);
                if (next is null)
                {
                    if (canReturnUnchanged)
                    {
                        pixels = null;
                        return false;
                    }
                    next = capture.CachedFrame();
                    if (next is null) throw new SecureFramePendingException();
                }

                if (next.Width != display.Bounds.Width || next.Height != display.Bounds.Height)
                    throw new IOException("Secure output geometry changed");

                // Single-display fast path: read directly into the reusable output buffer.
                capture.ReadPixels(next, _outputBuffer);
                if (includePointer)
                    PointerCompositor.Apply(_outputBuffer, next.Width, next.Height, next.Metadata);
            }
            else
            {
                bool anyUpdated = false;
                var frames = new (DisplayInfo Display, DxgiCaptureBackend Capture, CapturedFrame Frame)[_displays.Length];
                for (int i = 0; i < _displays.Length; i++)
                {
                    var display = _displays[i];
                    if (display.Rotation != 0) throw new NotSupportedException("Rotated secure desktop requires GDI compatibility");
                    if (!_captures.TryGetValue(display.Id, out var capture))
                        _captures.Add(display.Id, capture = new(display.Id, false, scope));

                    var next = capture.Capture(i == 0 ? timeoutMs : 0);
                    if (next is not null) anyUpdated = true;
                    var frame = next ?? capture.CachedFrame();
                    if (frame is null) throw new SecureFramePendingException();
                    if (frame.Width != display.Bounds.Width || frame.Height != display.Bounds.Height)
                        throw new IOException("Secure output geometry changed");
                    frames[i] = (display, capture, frame);
                }

                if (!anyUpdated && canReturnUnchanged)
                {
                    pixels = null;
                    return false;
                }

                foreach (var (display, capture, frame) in frames)
                {
                    int displayLength = checked(frame.Width * frame.Height * 4);
                    if (_scratchBuffer is null || _scratchBuffer.Length != displayLength)
                    {
                        if (_scratchBuffer is not null) CryptographicOperations.ZeroMemory(_scratchBuffer);
                        _scratchBuffer = new byte[displayLength];
                    }
                    capture.ReadPixels(frame, _scratchBuffer);
                    if (includePointer)
                        PointerCompositor.Apply(_scratchBuffer, frame.Width, frame.Height, frame.Metadata);
                    int x = display.Bounds.X - selection.Bounds.X, y = display.Bounds.Y - selection.Bounds.Y;
                    for (int row = 0; row < frame.Height; row++)
                        Buffer.BlockCopy(_scratchBuffer, row * frame.Width * 4, _outputBuffer, ((y + row) * selection.Bounds.Width + x) * 4, frame.Width * 4);
                }
            }

            if (!_reported) { _reported = true; diagnostic?.Invoke("secure_capture_backend=dxgi-readback"); }
            _hasDeliveredFrame = true;
            _lastIncludePointer = includePointer;
            pixels = _outputBuffer;
            return true;
        }
        catch (InputDesktopChangedException) { throw; }
        catch (WindowsSessionUnavailableException) { throw; }
        catch (SecureFramePendingException)
        {
            if (!_reported) { _reported = true; diagnostic?.Invoke("secure_capture_backend=dxgi-waiting-for-first-frame"); }
            throw;
        }
        catch (Exception error) when (error is ExternalException or IOException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            foreach (var capture in _captures.Values) capture.Dispose();
            _captures.Clear();
            _useGdi = true;
            _hasDeliveredFrame = false;
            diagnostic?.Invoke($"secure_capture_backend=gdi fallback_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            pixels = Gdi(includePointer);
            _hasDeliveredFrame = true;
            _lastIncludePointer = includePointer;
            return true;
        }
    }

    private byte[] Gdi(bool includePointer)
    {
        _gdiDesktop ??= new Desktop(selection);
        return _gdiDesktop.CaptureSecure(includePointer, scope);
    }

    public void Dispose()
    {
        foreach (var capture in _captures.Values) capture.Dispose();
        _captures.Clear();
        _gdiDesktop?.Dispose();
        _gdiDesktop = null;
        if (_outputBuffer is not null)
        {
            CryptographicOperations.ZeroMemory(_outputBuffer);
            _outputBuffer = null;
        }
        if (_scratchBuffer is not null)
        {
            CryptographicOperations.ZeroMemory(_scratchBuffer);
            _scratchBuffer = null;
        }
    }
}

internal sealed class SecureFramePendingException : Exception;
