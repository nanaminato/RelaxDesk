using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private sealed record DesktopBinding(long Epoch, long DisplayGeneration);

    private sealed record QueuedFrame(MediaFrame Frame, long EnqueuedAt, byte[]? Rgb = null, long PauseRevision = 0, long RefinementKey = 0,
        VideoWriteBarrier? Barrier = null);

    private readonly record struct RetiringBitrateEncoder(H264Encoder Encoder, int Target, int Ceiling, int PreviousStatus, double InitMs) : IDisposable
    {
        public void Dispose()
        {
            long started = Stopwatch.GetTimestamp();
            Encoder.Dispose();
            double disposeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            HostSessionLog.Write(FormattableString.Invariant(
                $"adaptive_bitrate target={Target} ceiling={Ceiling} applied=True method=recreate previous_hresult=0x{PreviousStatus:X8} mft_init_ms={InitMs:F2} previous_dispose_ms={disposeMs:F2}"));
        }
    }

    private sealed class IceAttemptNetworkWatch : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _lifetime;
        private bool _disposed;

        public IceAttemptNetworkWatch(CancellationToken session)
        {
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
            NetworkChange.NetworkAddressChanged += AddressChanged;
            NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
        }

        public CancellationToken Token => _lifetime.Token;

        private void AddressChanged(object? sender, EventArgs args) => Cancel();
        private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => Cancel();

        public void Cancel()
        {
            lock (_sync)
                if (!_disposed) _lifetime.Cancel();
        }

        public void Dispose()
        {
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _lifetime.Dispose();
            }
        }
    }

    private sealed record RecoveredPath(WindowsQuicDatagrams Datagrams, DatagramVideoChannel Video, int Budget, long Sequence, long RelayRate)
    {
        public volatile bool Aborted;
        public required QuicBitrateController Adaptation { get; init; }
    }

    private sealed record RecoveryProbe(long Attempt, bool Relay)
    {
        public bool Cancelled;
        public TaskCompletionSource<Packet> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> IceDescription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TestDesktopPauseClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Expire() => Interlocked.Exchange(ref _ticks, TimeSpan.FromSeconds(61).Ticks);
    }

    private sealed class ReplacementOwner : IDisposable
    {
        public IncomingConnection? Connection { get; set; }
        public void Dispose() => Connection?.Dispose();
    }

    public static async Task Run(
        TcpListener listener, TcpClient controlSocket, SslStream control, HostMediaIdentity identity,
        Packet hello, string backend, CancellationToken stop, string[]? grantedFeatures = null,
        string? selectedFileRoot = null, FileTransferResumeStore? fileResumes = null, string? selectedDisplay = null,
        AdminInputConnection? elevated = null, string? shellSessionId = null, AttachmentRouter? attachments = null,
        SingleSessionAdmission.Lease? lease = null, SingleSessionAdmission? admission = null,
        WindowsDisplaySelection? testDisplay = null, WindowsDisplaySelection? lockedDisplay = null,
        ShellBridge.Session? shellSession = null, Func<string?>? commitAdmission = null,
        HostMicrophoneDriver? microphoneDriver = null, bool splitStack = false,
        string? deviceFingerprint = null, HostSessionDeadline? sessionDeadline = null,
        bool chromaShortGopFixture = false, string? expectedDisplayIdentity = null)
    {
        await using var runner = new SessionRunner(
            listener, controlSocket, control, identity, hello, backend, stop, grantedFeatures,
            selectedFileRoot, fileResumes, selectedDisplay, elevated, shellSessionId,
            attachments?.ForSession(AddressPreference.Parse(hello.AddressFamilyPreference)),
            lease, admission, testDisplay, lockedDisplay, shellSession, commitAdmission,
            microphoneDriver, splitStack, deviceFingerprint, sessionDeadline, chromaShortGopFixture,
            expectedDisplayIdentity);
        await runner.ExecuteAsync();
    }

    private static bool IsLoopback(EndPoint? endpoint) =>
        endpoint is IPEndPoint address && IPAddress.IsLoopback(address.Address);

    private static string? SanitizeEncoderName(string? name)
    {
        if (name is null) return null;
        string safe = new string(name.Where(static c => !char.IsControl(c)).Take(VideoEncoderStatusProtocol.NameLimit).ToArray()).Trim();
        return safe.Length == 0 ? "H.264 MFT" : safe;
    }

    private static ICaptureBackend CreateCapture(string backend, WindowsDisplaySelection? selection)
    {
        if (backend == "gdi" || selection?.RequiresGdi == true)
        {
            if (selection?.RequiresGdi == true)
                Console.WriteLine("capture_compatibility reason=rotated-or-all-displays path=gdi cpu_readback=True hdr_precision=system-sdr");
            return new GdiCaptureBackend(selection);
        }
        try { return new DxgiCaptureBackend(selection?.Device, reusePointerShape: true); }
        catch (ExternalException e) when (backend == "auto" && e.HResult is unchecked((int)0x887A0004) or unchecked((int)0x887A0002))
        {
            HostSessionLog.Write($"capture_fallback from=dxgi to=gdi hresult=0x{e.HResult:X8}");
            return new GdiCaptureBackend(selection);
        }
        catch (Exception e) when (backend == "auto" && e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            HostSessionLog.Write($"capture_fallback from=dxgi to=gdi error_type={e.GetType().Name} hresult=0x{e.HResult:X8}");
            return new GdiCaptureBackend(selection);
        }
    }

    private const int SyntheticPointerStepCount = 11;

    private static CaptureMetadata SyntheticPointerMetadata(int step)
    {
        static byte[] ColorShape(byte seed, bool transparent = false)
        {
            byte[] pixels = new byte[16 * 16 * 4];
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    int at = (y * 16 + x) * 4;
                    pixels[at] = (byte)(seed + x * 7);
                    pixels[at + 1] = (byte)(seed + y * 9);
                    pixels[at + 2] = (byte)(seed + (x + y) * 5);
                    pixels[at + 3] = transparent ? (byte)0 : (x < 10 && y < 12 ? (byte)(x == 9 ? 128 : 255) : (byte)0);
                }
            return pixels;
        }
        static byte[] MonochromeIbeam()
        {
            byte[] mask = new byte[2 * 32];
            for (int y = 0; y < 16; y++)
            {
                mask[y * 2] = 0xFF;
                mask[y * 2 + 1] = 0xFF;
            }
            for (int y = 2; y < 14; y++)
                mask[(16 + y) * 2 + 1] |= 0x80; // AND=1, XOR=1 reverse-video stem at x=8
            return mask;
        }
        static byte[] MaskedShape()
        {
            byte[] pixels = new byte[16 * 16 * 4];
            for (int i = 0; i < 16 * 16; i++)
            {
                int at = i * 4, x = i % 16, y = i / 16;
                if (x == 8 || y == 8) { pixels[at] = pixels[at + 1] = pixels[at + 2] = 255; pixels[at + 3] = 255; }
                else if (x is 7 or 9 && y == 8) { pixels[at] = 20; pixels[at + 1] = 40; pixels[at + 2] = 220; pixels[at + 3] = 0; }
                else { pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; pixels[at + 3] = 255; }
            }
            return pixels;
        }

        byte[] arrow = ColorShape(10);
        return step switch
        {
            1 => new(1, 0, [], [], 20, 30, true, 2, 16, 16, 64, 0, 0, arrow),
            2 => new(1, 0, [], [], 240, 180, true, 2, 16, 16, 64, 0, 0, arrow), // Position-only move: must not re-send
            3 => new(1, 0, [], [], 40, 50, true, 2, 16, 16, 64, 5, 0, ColorShape(35)), // Hand
            4 => new(1, 0, [], [], 60, 70, true, 1, 16, 32, 2, 8, 8, MonochromeIbeam()), // Monochrome I-Beam
            5 => new(1, 0, [], [], 80, 90, true, 4, 16, 16, 64, 8, 8, MaskedShape()), // Masked color
            6 => new(1, 0, [], [], 90, 95, true, 2, 16, 16, 64, 8, 7, ColorShape(60)), // Resize
            7 => new(1, 0, [], [], 95, 95, true, 2, 16, 16, 64, 8, 8, ColorShape(85)), // Move
            8 => new(1, 0, [], [], 100, 100, true, 2, 16, 16, 64, 7, 7, ColorShape(110)), // Forbidden / No
            9 => new(1, 0, [], [], 100, 100, false, 2, 16, 16, 64, 7, 7, ColorShape(110)), // Explicitly hidden
            10 => new(1, 0, [], [], 110, 110, true, 2, 16, 16, 64, 3, 4, ColorShape(140, transparent: true)), // All-zero alpha
            _ => new(1, 0, [], [], 120, 120, true, 2, 512, 512, 2048, 0, 0, new byte[512 * 512 * 4]) // Oversized -> Default fallback
        };
    }
}
