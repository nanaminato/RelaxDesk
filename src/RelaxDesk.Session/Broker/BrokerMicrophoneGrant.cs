using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Session.Broker;

internal sealed class BrokerMicrophoneGrant : IDisposable
{
    private const uint Grant = 0x0022A104, Revoke = 0x0022A108;
    internal static bool ReaderIsolationVerified => false;
    private readonly SafeFileHandle _device;

    private BrokerMicrophoneGrant(SafeFileHandle device, long remoteHandle, ulong generation)
    {
        this._device = device;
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

    public void Dispose() => RevokeAndClose(_device);

    private static void RevokeAndClose(SafeFileHandle handle)
    {
        if (handle.IsClosed) return;
        try
        {
            if (!handle.IsInvalid) DeviceIoControl(handle, Revoke, 0, 0, 0, 0, out _, 0);
        }
        finally { handle.Dispose(); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DuplicateHandle(nint sourceProcess, SafeFileHandle source, SafeProcessHandle targetProcess,
        out nint target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition,
        uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, in ulong input, uint inputBytes,
        out ulong output, uint outputBytes, out uint returned, nint overlapped);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputBytes,
        nint output, uint outputBytes, out uint returned, nint overlapped);
}

internal sealed class BrokerMicrophoneConnection(NamedPipeClientStream pipe, SafeFileHandle handle, ulong generation) : IDisposable
{
    internal SafeFileHandle Handle { get; } = handle;
    internal ulong Generation { get; } = generation;

    internal static async ValueTask<BrokerMicrophoneConnection> Open(Guid epoch, CancellationToken cancellation,
        string? publicKey = null, string? tlsFingerprint = null, Func<Packet, CancellationToken, Task<Packet>>? prove = null)
    {
        if (!BrokerMicrophoneGrant.ReaderIsolationVerified)
            throw new UnauthorizedAccessException("Microphone driver grants are disabled");
        if (publicKey is null || tlsFingerprint is null || prove is null)
            throw new UnauthorizedAccessException("Microphone device proof is required");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
        var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        try
        {
            LocalAgentPipe.AuthenticateServer(pipe);
            var nonce = epoch.ToString("N");
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.MicrophoneGrantRequest, nonce), deadline.Token);
            await Wire.Write(pipe, new(BrokerMicrophoneAuthorization.Profile, Text: tlsFingerprint, DeviceKey: publicKey),
                deadline.Token);
            var challenge = await Wire.Read(pipe, deadline.Token, 2048);
            if (challenge.Data is not { Length: 32 } challengeBytes ||
                challenge != new Packet(MicrophoneAttachment.Challenge, Data: challengeBytes))
                throw new UnauthorizedAccessException("Invalid microphone broker challenge");
            await Wire.Write(pipe, await prove(challenge, deadline.Token), deadline.Token);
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

internal static class BrokerMicrophoneAuthorization
{
    internal const string Profile = "microphone-device-profile-v1";

    internal static async Task Verify(Stream stream, Func<string, bool> trusted, CancellationToken cancellation)
    {
        var profile = await Wire.Read(stream, cancellation, 2048);
        if (profile.DeviceKey is not { } publicKey || profile.Text is not { Length: 64 } tlsFingerprint ||
            !tlsFingerprint.All(char.IsAsciiHexDigit) || profile != new Packet(Profile, Text: tlsFingerprint, DeviceKey: publicKey))
            throw new UnauthorizedAccessException("Invalid microphone device profile");
        using var key = DeviceIdentity.Import(publicKey);
        string fingerprint = DeviceIdentity.Fingerprint(key);
        if (!trusted(fingerprint)) throw new UnauthorizedAccessException("Microphone device is not trusted");
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await Wire.Write(stream, new(MicrophoneAttachment.Challenge, Data: nonce), cancellation);
        var proof = await Wire.Read(stream, cancellation, 2048);
        if (proof.Data is not { Length: 64 } signature ||
            proof != new Packet(MicrophoneAttachment.Proof, Data: signature) ||
            !DeviceIdentity.VerifyMicrophone(key, nonce, tlsFingerprint, signature) || !trusted(fingerprint))
            throw new UnauthorizedAccessException("Microphone device proof rejected");
    }
}
