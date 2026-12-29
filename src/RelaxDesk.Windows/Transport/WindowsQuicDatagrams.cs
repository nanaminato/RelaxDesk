using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Windows.Transport;

public enum QuicTlsProvider { Schannel, OpenSsl }

public sealed class QuicVideoQueueTimeoutException(int blockedMs, uint? rttUs)
    : IOException("QUIC video send queue stopped making progress")
{
    public int BlockedMilliseconds { get; } = blockedMs;
    public uint? RttMicroseconds { get; } = rttUs;
}

public sealed partial class WindowsQuicDatagrams : IQuicDatagrams, IQuicPathStatistics, IQuicReliableStreams
{
    private const string Library = "RelaxDesk.Native.dll";
    private const int Retry = unchecked((int)0x800704D5);
    private const int Timeout = unchecked((int)0x800705B4);
    private static string RuntimeDll => Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "msquic.dll");

    [DllImport(Library, EntryPoint = "rd_quic_tls_provider", CallingConvention = CallingConvention.Cdecl)]
    private static extern int QueryTlsProvider([MarshalAs(UnmanagedType.LPWStr)] string runtime, out uint provider);

    public static QuicTlsProvider? ReadTlsProvider()
    {
        try
        {
            if (QueryTlsProvider(RuntimeDll, out uint provider) != 0) return null;
            return provider switch { 0 => QuicTlsProvider.Schannel, 1 => QuicTlsProvider.OpenSsl, _ => null };
        }
        catch (Exception error) when (QuicDatagramAttachment.Recoverable(error)) { return null; }
    }

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() { CloseEndpoint(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "rd_quic_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPWStr)] string runtime,
        nint certificate, [MarshalAs(UnmanagedType.LPStr)] string address, ref ushort port, int server, out Handle endpoint);

    [DllImport(Library, EntryPoint = "rd_quic_open_relay", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenRelay([MarshalAs(UnmanagedType.LPWStr)] string runtime,
        nint certificate, ref ushort port, int server, out Handle endpoint);

    [DllImport(Library, EntryPoint = "rd_quic_open_relay_pfx", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenRelayPfx([MarshalAs(UnmanagedType.LPWStr)] string runtime,
        nint certificate, ref ushort port, byte[] pfx, uint length, byte[] password, out Handle endpoint);

    [DllImport(Library, EntryPoint = "rd_quic_open_pfx", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenPfx([MarshalAs(UnmanagedType.LPWStr)] string runtime, nint certificate,
        [MarshalAs(UnmanagedType.LPStr)] string address, ref ushort port, byte[] pfx, uint length,
        byte[] password, out Handle endpoint);

    [DllImport(Library, EntryPoint = "rd_quic_send_dscp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SendDscp(Handle endpoint, byte requested, out byte effective);

    [DllImport(Library, EntryPoint = "rd_quic_congestion_settings", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CongestionSettings(Handle endpoint, out ushort algorithm, out uint initialWindowPackets, out byte pacing);

    [DllImport(Library, EntryPoint = "rd_quic_ready", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Ready(Handle endpoint, out ushort budget);

    [DllImport(Library, EntryPoint = "rd_quic_video_send_limit", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VideoSendLimit(Handle endpoint, uint limit);

    [DllImport(Library, EntryPoint = "rd_quic_send", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Send(Handle endpoint, in byte data, ushort length);

    [DllImport(Library, EntryPoint = "rd_quic_receive", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Receive(Handle endpoint, [Out] byte[] data, ushort capacity, out ushort length, uint milliseconds);

    [DllImport(Library, EntryPoint = "rd_quic_wait", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WaitDatagram(Handle endpoint, int writable, NativeQuicReadyCallback? callback, nint context);

    [DllImport(Library, EntryPoint = "rd_quic_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void CloseEndpoint(nint endpoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePathStatistics
    {
        public uint Rtt, Variation;
        public ulong Received, Reordered, QueueDrops, Sent, SuspectedLost, SpuriousLost;
    }

    [DllImport(Library, EntryPoint = "rd_quic_statistics_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Statistics(Handle endpoint, out NativePathStatistics snapshot);

    public QuicPathStatistics? ReadPathStatistics()
    {
        if (_handle.IsClosed) return null;
        try
        {
            return Statistics(_handle, out var snapshot) == 0
                ? new(snapshot.Rtt, snapshot.Variation, snapshot.Received, snapshot.Reordered, snapshot.QueueDrops, QuicSendStatistics.FromCounters(snapshot.Sent, snapshot.SuspectedLost, snapshot.SpuriousLost))
                : null;
        }
        catch (Exception error) when (error is ObjectDisposedException or EntryPointNotFoundException) { return null; }
    }

    private sealed class WaitSlot
    {
        public readonly object ArmSync = new();
        public TaskCompletionSource? Current;
        public GCHandle Handle;

        public nint EnsureHandle()
        {
            if (!Handle.IsAllocated) Handle = GCHandle.Alloc(this);
            return GCHandle.ToIntPtr(Handle);
        }
    }

    private static readonly NativeQuicReadyCallback OnDatagramReady = static context =>
    {
        var slot = (WaitSlot)GCHandle.FromIntPtr(context).Target!;
        Interlocked.Exchange(ref slot.Current, null)?.TrySetResult();
    };

    private readonly Handle _handle;
    private readonly byte[] _input = new byte[QuicMediaAttachment.MaxDatagramBytes];
    private readonly WaitSlot _recvWait = new();
    private readonly WaitSlot _sendWait = new();
    private bool _disposed;
    private bool _nativeWaitAvailable = true;
    public int Port { get; }

    public void SetVideoSendLimit(int limit)
    {
        if (limit is < 8 or > 248) throw new ArgumentOutOfRangeException(nameof(limit));
        RequireSuccess(VideoSendLimit(_handle, (uint)limit), "set video send limit");
    }

    public byte SetSendDscp(byte requested)
    {
        if (requested > 63) throw new ArgumentOutOfRangeException(nameof(requested));
        RequireSuccess(SendDscp(_handle, requested, out byte effective), "set send DSCP");
        return effective;
    }

    public (ushort Algorithm, uint InitialWindowPackets, bool Pacing)? ReadCongestionSettings()
    {
        try
        {
            int status = CongestionSettings(_handle, out ushort algorithm, out uint initialWindowPackets, out byte pacing);
            return status < 0 ? null : (algorithm, initialWindowPackets, pacing != 0);
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    private WindowsQuicDatagrams(IPAddress address, int port, X509Certificate2 certificate, bool server,
        byte[]? pfx = null, byte[]? password = null, bool relay = false)
    {
        ushort assigned = checked((ushort)port);
        string dll = RuntimeDll;
        int status = relay && pfx is not null
            ? OpenRelayPfx(dll, certificate.Handle, ref assigned, pfx, (uint)pfx.Length, password!, out _handle)
            : relay ? OpenRelay(dll, certificate.Handle, ref assigned, server ? 1 : 0, out _handle)
            : pfx is null
            ? Open(dll, certificate.Handle, address.ToString(), ref assigned, server ? 1 : 0, out _handle)
            : OpenPfx(dll, certificate.Handle, address.ToString(), ref assigned, pfx, (uint)pfx.Length, password!, out _handle);
        GC.KeepAlive(certificate);
        if (status < 0) { _handle.Dispose(); RequireSuccess(status, "open"); }
        Port = assigned;
    }

    public static WindowsQuicDatagrams ListenRelay(X509Certificate2 certificate) =>
        new(IPAddress.Loopback, 0, certificate, true, relay: true);

    public static WindowsQuicDatagrams ConnectRelay(int localPort, X509Certificate2 certificate) =>
        new(IPAddress.Loopback, localPort, certificate, false, relay: true);

    public static WindowsQuicDatagrams Listen(IPAddress address, X509Certificate2 certificate, int port = 0) =>
        new(address, port, certificate, true);

    public static WindowsQuicDatagrams ListenWithPkcs12(IPAddress address, X509Certificate2 certificate, byte[] pfx, byte[] password,
        int port = 0, bool relay = false)
    {
        if (password.Length is < 2 or > 128 || password[^1] != 0 || password.AsSpan(0, password.Length - 1).Contains((byte)0))
            throw new ArgumentException("Expected a terminated PKCS#12 password", nameof(password));
        if (relay && (!address.Equals(IPAddress.Loopback) || port != 0))
            throw new ArgumentException("Relay listeners require ephemeral IPv4 loopback");
        return new(address, port, certificate, true, pfx, password, relay);
    }

    public static WindowsQuicDatagrams Connect(IPEndPoint remote, X509Certificate2 pinnedCertificate) =>
        new(remote.Address, remote.Port, pinnedCertificate, false);

    public async Task<int> WaitForBudget(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Ready(_handle, out ushort budget);
            if (status != Retry)
            {
                RequireSuccess(status, "handshake");
                if (budget < QuicMediaAttachment.MinDatagramBytes) throw new IOException("QUIC datagram budget too small");
                return budget;
            }
            await Task.Delay(5, cancellation);
        }
    }

    // Each producer owns its input buffer. The native API copies it before returning.
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) =>
        SendAsync(data, cancellation, detectStall: false);

    public ValueTask SendVideoWithStallLimitAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) =>
        // A blocked native queue is independent of idle desktop heartbeats.
        SendAsync(data, cancellation, detectStall: true);

    private async ValueTask WaitReadyAsync(int direction, TimeSpan? timeout, CancellationToken cancellation)
    {
        if (!_nativeWaitAvailable)
        {
            await Task.Delay(2, cancellation).ConfigureAwait(false);
            return;
        }
        WaitSlot slot = direction == 0 ? _recvWait : _sendWait;
        Task waitTask = Task.CompletedTask;
        lock (slot.ArmSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = Volatile.Read(ref slot.Current);
            if (existing is not null)
            {
                waitTask = existing.Task;
            }
            else
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref slot.Current, tcs);
                int result;
                try
                {
                    result = WaitDatagram(_handle, direction, OnDatagramReady, slot.EnsureHandle());
                }
                catch (EntryPointNotFoundException)
                {
                    Interlocked.CompareExchange(ref slot.Current, null, tcs);
                    _nativeWaitAvailable = false;
                    waitTask = Task.Delay(2, cancellation);
                    result = 0;
                }
                if (!_nativeWaitAvailable)
                {
                    // waitTask already assigned to Task.Delay fallback
                }
                else if (result > 0)
                {
                    Interlocked.CompareExchange(ref slot.Current, null, tcs);
                    return;
                }
                else if (result < 0)
                {
                    Interlocked.CompareExchange(ref slot.Current, null, tcs);
                    throw new IOException("QUIC datagram readiness registration failed");
                }
                else
                {
                    waitTask = tcs.Task;
                }
            }
        }
        if (timeout is { } limit)
        {
            try { await waitTask.WaitAsync(limit, cancellation).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        else
        {
            await waitTask.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation, bool detectStall)
    {
        if (data.Length is <= 0 or > QuicMediaAttachment.MaxDatagramBytes) throw new ArgumentOutOfRangeException(nameof(data));
        long? blockedAt = null;
        QuicPathStatistics? initial = null;
        TimeSpan limit = default;
        int liveExtensions = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Send(_handle, in MemoryMarshal.GetReference(data.Span), (ushort)data.Length);
            if (status != Retry) { RequireSuccess(status, "send"); return; }
            TimeSpan? waitTimeout = null;
            if (detectStall)
            {
                // Time only a queue stall. Each accepted fragment starts a new budget.
                if (blockedAt is null)
                {
                    blockedAt = Stopwatch.GetTimestamp();
                    initial = ReadPathStatistics();
                    limit = TimeSpan.FromMilliseconds(QuicBitrateController.CreditWaitMilliseconds(initial));
                    var grace = DatagramVideoChannel.PartialFrameGrace(data.Span);
                    if (grace > limit) limit = grace;
                }
                TimeSpan elapsed = Stopwatch.GetElapsedTime(blockedAt.Value);
                if (elapsed >= limit)
                {
                    // Each extension requires fresh return traffic. A blackout gets none.
                    if (liveExtensions < 2 && initial is { } before &&
                        ReadPathStatistics() is { } current && current.ReceivedPackets > before.ReceivedPackets)
                    {
                        initial = current;
                        limit += TimeSpan.FromMilliseconds(++liveExtensions == 1 ? 100 : 70);
                        elapsed = Stopwatch.GetElapsedTime(blockedAt.Value);
                    }
                    else throw new QuicVideoQueueTimeoutException((int)elapsed.TotalMilliseconds, initial?.RttMicroseconds);
                }
                waitTimeout = limit > elapsed ? limit - elapsed : TimeSpan.FromMilliseconds(1);
            }
            await WaitReadyAsync(1, waitTimeout, cancellation).ConfigureAwait(false);
        }
    }

    // The result remains valid until the next receive on this single-reader endpoint.
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Receive(_handle, _input, (ushort)_input.Length, out ushort length, 0);
            if (status != Timeout) { RequireSuccess(status, "receive"); return _input.AsMemory(0, length); }
            await WaitReadyAsync(0, null, cancellation).ConfigureAwait(false);
        }
    }

    private static void RequireSuccess(int status, string operation)
    {
        if (status < 0) throw new IOException($"QUIC DATAGRAM {operation} failed (0x{status:X8})")
        {
            Data = { ["QuicStatus"] = status }
        };
    }

    private void ReleaseWaitSlot(WaitSlot slot, int direction)
    {
        lock (slot.ArmSync)
        {
            _disposed = true;
            if (_nativeWaitAvailable && !_handle.IsClosed)
            {
                try { WaitDatagram(_handle, direction, null, 0); }
                catch (Exception error) when (error is ObjectDisposedException or EntryPointNotFoundException) { }
            }
            Interlocked.Exchange(ref slot.Current, null)?.TrySetException(new ObjectDisposedException(nameof(WindowsQuicDatagrams)));
            if (slot.Handle.IsAllocated) slot.Handle.Free();
        }
    }

    public void Dispose()
    {
        ReleaseWaitSlot(_recvWait, 0);
        ReleaseWaitSlot(_sendWait, 1);
        try { if (!_handle.IsClosed) StopEndpoint(_handle); }
        catch (Exception error) when (error is ObjectDisposedException or EntryPointNotFoundException) { }
        finally { _handle.Dispose(); }
    }
}
