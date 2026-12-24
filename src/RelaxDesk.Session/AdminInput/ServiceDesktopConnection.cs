using System.IO.Pipes;
using System.Security.Cryptography;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Broker;

namespace RelaxDesk.Session.AdminInput;

public sealed class ServiceDesktopConnection : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly string _binding;
    private readonly SemaphoreSlim _reader = new(1);
    private readonly object _desktopState = new();
    private readonly Action _failed;
    private byte[]? _reusablePixels;
    private long _sequence, _epoch, _inputEpoch;
    private int _closed, _kind = (int)ServiceDesktopKind.Transition;
    public long Epoch => Interlocked.Read(ref _epoch);
    public long InputEpoch => Interlocked.Read(ref _inputEpoch);
    public bool SupportsSeparatePointer { get; private set; }
    public DisplaySessionInfo? ConsoleTopology { get; private set; }
    public bool TryConfirmDisplayed(long displayedEpoch)
    {
        lock (_desktopState)
        {
            if (displayedEpoch <= 0 || displayedEpoch != Epoch || _kind == (int)ServiceDesktopKind.Transition) return false;
            Interlocked.Exchange(ref _inputEpoch, displayedEpoch);
            return true;
        }
    }
    public void ConfirmDisplayed(long displayedEpoch)
    {
        if (!TryConfirmDisplayed(displayedEpoch)) throw new IOException("Unobserved desktop epoch cannot accept input");
    }

    private ServiceDesktopConnection(NamedPipeServerStream pipe, Guid grant, Action failed)
    { _pipe = pipe; _binding = grant.ToString("N"); _failed = failed; }

    internal static async Task<ServiceDesktopConnection> Accept(NamedPipeServerStream pipe, Guid grant,
        int workerPid, string image, string display, Action failed, CancellationToken cancellation, bool lockedConsole = false, uint? signInSession = null)
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellation);
            bool reportPrimary = lockedConsole && display == ServiceDesktopProtocol.ConsolePrimary;
            var ready = await Wire.Read(pipe, cancellation, reportPrimary ? 64 * 1024 : 2048);
            LocalAgentPipe.AuthenticateAdminWorker(pipe, workerPid, image, systemWorker: true, signInSession: signInSession);
            if (reportPrimary)
            {
                if (ready.DisplayState is not { } topology ||
                    ready.PointerSync is not (null or true) ||
                    ready != new Packet(ServiceDesktopProtocol.ConsoleTopologyReady, Origin: grant.ToString("N"), DisplayState: topology, PointerSync: ready.PointerSync))
                    throw new IOException("Console display readiness rejected; update the system service");
                topology = ServiceDesktopProtocol.ValidateConsolePrimary(topology);
                var connection = await Initialize(pipe, grant, topology.Selected, failed, true, ready.PointerSync == true, cancellation);
                connection.ConsoleTopology = topology;
                return connection;
            }
            if (ready.PointerSync is not (null or true) ||
                ready != new Packet(ServiceDesktopProtocol.Ready, Origin: grant.ToString("N"), PointerSync: ready.PointerSync))
                throw new IOException("Service desktop readiness rejected; update the system service");
            return await Initialize(pipe, grant, display, failed, lockedConsole, ready.PointerSync == true, cancellation);
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static Task<ServiceDesktopConnection> Initialize(NamedPipeServerStream pipe, Guid grant,
        string display, Action failed, bool lockedConsole, CancellationToken cancellation) =>
        Initialize(pipe, grant, display, failed, lockedConsole, supportsSeparatePointer: false, cancellation);

    internal static async Task<ServiceDesktopConnection> Initialize(NamedPipeServerStream pipe, Guid grant,
        string display, Action failed, bool lockedConsole, bool supportsSeparatePointer, CancellationToken cancellation)
    {
        var connection = new ServiceDesktopConnection(pipe, grant, failed)
        {
            SupportsSeparatePointer = supportsSeparatePointer
        };
        var first = await connection.Capture(display, cancellation);
        try
        {
            // The probe frame is discarded. Lock-screen input must wait until
            // the viewer presents an actual frame for the negotiated generation.
            if (!lockedConsole)
            {
                if (first.Kind != ServiceDesktopKind.Default)
                    throw new IOException("Start sharing from the authorized Default desktop");
                connection.ConfirmDisplayed(first.Epoch);
            }
            return connection;
        }
        finally
        {
            if (first.Pixels.Length != 0) CryptographicOperations.ZeroMemory(first.Pixels);
        }
    }
    public async Task<ServiceDesktopFrame> Capture(string display, CancellationToken cancellation,
        bool pointerSync = false, bool allowUnchanged = false)
    {
        if (!AdminInputChannel.ValidDisplay(display)) throw new InvalidDataException("Invalid service capture display");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        await _reader.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(ServiceDesktopConnection));
            var request = SupportsSeparatePointer
                ? new Packet(ServiceDesktopProtocol.Request, checked(++_sequence), Text: display, Origin: _binding,
                    PointerSync: pointerSync ? true : null, SkipUnchanged: allowUnchanged ? true : null)
                : new Packet(ServiceDesktopProtocol.Request, checked(++_sequence), Text: display, Origin: _binding);
            await Wire.Write(_pipe, request, deadline.Token).ConfigureAwait(false);
            var frame = await ServiceDesktopProtocol.Read(_pipe, _sequence, _reusablePixels, deadline.Token).ConfigureAwait(false);
            if (frame.Pixels.Length != 0)
            {
                if (_reusablePixels is not null && !ReferenceEquals(_reusablePixels, frame.Pixels))
                    CryptographicOperations.ZeroMemory(_reusablePixels);
                _reusablePixels = frame.Pixels;
            }
            lock (_desktopState)
            {
                if (frame.Epoch < Epoch) throw new InvalidDataException("Service desktop epoch replay");
                if (frame.Epoch != Epoch || frame.Kind == ServiceDesktopKind.Transition)
                    Interlocked.Exchange(ref _inputEpoch, 0);
                _kind = (int)(frame.Kind == ServiceDesktopKind.Unchanged ? ServiceDesktopKind.Secure : frame.Kind);
                Interlocked.Exchange(ref _epoch, frame.Epoch);
            }
            return frame;
        }
        catch { _failed(); throw; }
        finally { _reader.Release(); }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _pipe.Dispose();
            var buffer = Interlocked.Exchange(ref _reusablePixels, null);
            if (buffer is not null) CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
