using System.IO.Pipes;
using System.Security.Cryptography;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

public sealed class ServiceDesktopConnection : IDisposable
{
    readonly NamedPipeServerStream pipe;
    readonly string binding;
    readonly SemaphoreSlim reader = new(1);
    readonly object desktopState = new();
    readonly Action failed;
    long sequence, epoch, inputEpoch;
    int closed, kind = (int)ServiceDesktopKind.Transition;
    public long Epoch => Interlocked.Read(ref epoch);
    public long InputEpoch => Interlocked.Read(ref inputEpoch);
    public DisplaySessionInfo? ConsoleTopology { get; private set; }
    public bool TryConfirmDisplayed(long displayedEpoch)
    {
        lock (desktopState)
        {
            if (displayedEpoch <= 0 || displayedEpoch != Epoch || kind == (int)ServiceDesktopKind.Transition) return false;
            Interlocked.Exchange(ref inputEpoch, displayedEpoch);
            return true;
        }
    }
    public void ConfirmDisplayed(long displayedEpoch)
    {
        if (!TryConfirmDisplayed(displayedEpoch)) throw new IOException("Unobserved desktop epoch cannot accept input");
    }
    ServiceDesktopConnection(NamedPipeServerStream pipe, Guid grant, Action failed)
    { this.pipe = pipe; binding = grant.ToString("N"); this.failed = failed; }

    internal static async Task<ServiceDesktopConnection> Accept(NamedPipeServerStream pipe, Guid grant,
        int workerPid, string image, string display, Action failed, CancellationToken cancellation, bool lockedConsole = false)
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellation);
            bool reportPrimary = lockedConsole && display == ServiceDesktopProtocol.ConsolePrimary;
            var ready = await Wire.Read(pipe, cancellation, reportPrimary ? 64 * 1024 : 2048);
            LocalAgentPipe.AuthenticateAdminWorker(pipe, workerPid, image, systemWorker: true);
            if (reportPrimary)
            {
                if (ready.DisplayState is not { } topology ||
                    ready != new Packet(ServiceDesktopProtocol.ConsoleTopologyReady, Origin: grant.ToString("N"), DisplayState: topology))
                    throw new IOException("Console display readiness rejected; update the system service");
                topology = ServiceDesktopProtocol.ValidateConsolePrimary(topology);
                var connection = await Initialize(pipe, grant, topology.Selected, failed, true, cancellation);
                connection.ConsoleTopology = topology;
                return connection;
            }
            if (ready != new Packet(ServiceDesktopProtocol.Ready, Origin: grant.ToString("N")))
                throw new IOException("Service desktop readiness rejected; update the system service");
            return await Initialize(pipe, grant, display, failed, lockedConsole, cancellation);
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static async Task<ServiceDesktopConnection> Initialize(NamedPipeServerStream pipe, Guid grant,
        string display, Action failed, bool lockedConsole, CancellationToken cancellation)
    {
        var connection = new ServiceDesktopConnection(pipe, grant, failed);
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
    public async Task<ServiceDesktopFrame> Capture(string display, CancellationToken cancellation)
    {
        if (!AdminInputChannel.ValidDisplay(display)) throw new InvalidDataException("Invalid service capture display");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        await reader.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref closed) != 0) throw new ObjectDisposedException(nameof(ServiceDesktopConnection));
            await Wire.Write(pipe, new(ServiceDesktopProtocol.Request, checked(++sequence), Text: display, Origin: binding), deadline.Token).ConfigureAwait(false);
            var frame = await ServiceDesktopProtocol.Read(pipe, sequence, deadline.Token).ConfigureAwait(false);
            lock (desktopState)
            {
                if (frame.Epoch < Epoch) throw new InvalidDataException("Service desktop epoch replay");
                if (frame.Epoch != Epoch || frame.Kind == ServiceDesktopKind.Transition)
                    Interlocked.Exchange(ref inputEpoch, 0);
                kind = (int)frame.Kind;
                Interlocked.Exchange(ref epoch, frame.Epoch);
            }
            return frame;
        }
        catch { failed(); throw; }
        finally { reader.Release(); }
    }
    public void Dispose() { if (Interlocked.Exchange(ref closed, 1) == 0) pipe.Dispose(); }
}
