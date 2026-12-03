using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

internal sealed class BrokerMicrophoneGrant : IDisposable
{
    const uint Grant = 0x0022A104, Revoke = 0x0022A108;
    internal static bool ReaderIsolationVerified => false;
    readonly SafeFileHandle device;

    BrokerMicrophoneGrant(SafeFileHandle device, long remoteHandle, ulong generation)
    {
        this.device = device;
        RemoteHandle = remoteHandle;
        Generation = generation;
    }

    internal long RemoteHandle { get; }
    internal ulong Generation { get; }

    internal static BrokerMicrophoneGrant Issue(AuthenticatedAgent peer)
    {
        if (!ReaderIsolationVerified) throw new UnauthorizedAccessException("Microphone driver grants are disabled");
        peer.EnsureActive();
        using var target = OpenProcess(0x0040, false, checked((uint)peer.Identity.ProcessId));
        if (target.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        peer.EnsureActive();
        var device = CreateFileW(@"\\?\GLOBALROOT\Device\RelaxDeskMicrophoneProducer", 0x40000000,
            0, 0, 3, 0, 0);
        try
        {
            if (device.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            ulong process = unchecked((ulong)target.DangerousGetHandle());
            if (!DeviceIoControl(device, Grant, in process, sizeof(ulong), out ulong epoch, sizeof(ulong), out uint returned, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (returned != sizeof(ulong) || epoch == 0)
                throw new IOException("Invalid microphone driver grant response");
            if (!DuplicateHandle(GetCurrentProcess(), device, target, out nint remoteHandle, 0, false, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new(device, remoteHandle.ToInt64(), epoch);
        }
        catch
        {
            RevokeAndClose(device);
            throw;
        }
    }

    public void Dispose() => RevokeAndClose(device);

    static void RevokeAndClose(SafeFileHandle handle)
    {
        if (handle.IsClosed) return;
        try
        {
            if (!handle.IsInvalid) DeviceIoControl(handle, Revoke, 0, 0, 0, 0, out _, 0);
        }
        finally { handle.Dispose(); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool DuplicateHandle(nint sourceProcess, SafeFileHandle source, SafeProcessHandle targetProcess,
        out nint target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition,
        uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, in ulong input, uint inputBytes,
        out ulong output, uint outputBytes, out uint returned, nint overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputBytes,
        nint output, uint outputBytes, out uint returned, nint overlapped);
}

internal sealed class BrokerMicrophoneConnection(NamedPipeClientStream pipe, SafeFileHandle handle, ulong generation) : IDisposable
{
    internal SafeFileHandle Handle { get; } = handle;
    internal ulong Generation { get; } = generation;

    internal static async ValueTask<BrokerMicrophoneConnection> Open(Guid epoch, CancellationToken cancellation)
    {
        if (!BrokerMicrophoneGrant.ReaderIsolationVerified)
            throw new UnauthorizedAccessException("Microphone driver grants are disabled");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
        var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        try
        {
            LocalAgentPipe.AuthenticateServer(pipe);
            var nonce = epoch.ToString("N");
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.MicrophoneGrantRequest, nonce), deadline.Token);
            var reply = await SessionAgentProtocol.Read(pipe, deadline.Token);
            if (reply.Kind != SessionAgentProtocol.MicrophoneGrantIssued || reply.Nonce != nonce || reply.Sequence <= 0 ||
                !ulong.TryParse(reply.Lease, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong generation) ||
                generation == 0)
                throw new UnauthorizedAccessException("Microphone broker rejected the grant");
            return new(pipe, new SafeFileHandle((nint)reply.Sequence, ownsHandle: true), generation);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { Handle.Dispose(); }
        finally { pipe.Dispose(); }
    }
}
