using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Core.Transport;

internal sealed class MobileQuicOpenException(int status) : IOException("Could not open mobile QUIC")
{
    public string Stage { get; } = status switch
    {
        -2 => "api-open",
        -3 => "registration",
        -4 => "configuration",
        -5 => "credentials",
        -6 => "connection-open",
        -7 => "connection-start",
        _ => "unknown"
    };
}

internal sealed class MobileQuicHandshakeException(uint? status) : IOException("Mobile QUIC handshake failed")
{
    public uint? Status { get; } = status;
}

public sealed class MobileQuicDatagrams : IQuicDatagrams, IQuicReliableStreams, IQuicPathStatistics
{
    private const string Library = "relaxdesk_quic_client";

    private static readonly Lazy<int> Supported = new(() =>
    {
        try { return Abi(); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return 0; }
    });
    public static bool Available => Supported.Value is 1 or 2 or 3 or 4;
    public static bool ReliableStreamsAvailable => Supported.Value is 3 or 4;
    public static bool RelayAvailable => Supported.Value == 4;

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() { MobileQuicDatagrams.Close(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "rd_mobile_quic_abi", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Abi();
    [DllImport(Library, EntryPoint = "rd_mobile_quic_open_relay", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenRelay(ushort port, byte[] certificate, uint size, out Handle handle);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string address, ushort port, byte[] certificate, uint size, out Handle handle);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_budget", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Budget(Handle handle);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_failure_status", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FailureStatus(Handle handle, out uint status);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_send", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Send(Handle handle, byte[] bytes, ushort size);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_receive", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Receive(Handle handle, [Out] byte[] bytes, ushort capacity);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Close(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStatistics
    {
        public uint Rtt, Variation;
        public ulong Received, Reordered, QueueDrops, Sent, SuspectedLost, SpuriousLost;
    }

    [DllImport(Library, EntryPoint = "rd_mobile_quic_statistics", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Statistics(Handle handle, out NativeStatistics result);

    private static int _statisticsUnavailable;

    public QuicPathStatistics? ReadPathStatistics()
    {
        if (_handle.IsClosed || Volatile.Read(ref _statisticsUnavailable) != 0) return null;
        try
        {
            return Statistics(_handle, out var result) == 1
                ? new(result.Rtt, result.Variation, result.Received, result.Reordered, result.QueueDrops,
                    QuicSendStatistics.FromCounters(result.Sent, result.SuspectedLost, result.SpuriousLost)) : null;
        }
        catch (EntryPointNotFoundException)
        {
            Volatile.Write(ref _statisticsUnavailable, 1);
            return null;
        }
        catch (ObjectDisposedException) { return null; }
    }

    private readonly Handle _handle;
    private readonly byte[] _receive = new byte[QuicMediaAttachment.MaxDatagramBytes];
    private readonly byte[] _send = new byte[QuicMediaAttachment.MaxDatagramBytes];

    private MobileQuicDatagrams(IPEndPoint endpoint, X509Certificate2 certificate, bool relay = false)
    {
        byte[] der = certificate.RawData;
        int status = relay ? OpenRelay(checked((ushort)endpoint.Port), der, (uint)der.Length, out _handle)
            : Open(endpoint.Address.ToString(), checked((ushort)endpoint.Port), der, (uint)der.Length, out _handle);
        if (status != 0)
        {
            _handle.Dispose();
            throw new MobileQuicOpenException(status);
        }
    }

    public static MobileQuicDatagrams ConnectRelay(int port, X509Certificate2 certificate) =>
        new(new IPEndPoint(IPAddress.Loopback, port), certificate, true);

    public static MobileQuicDatagrams Connect(IPEndPoint endpoint, X509Certificate2 certificate) => new(endpoint, certificate);

    public async Task<int> WaitForBudget(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int budget = Budget(_handle);
            switch (budget)
            {
                case < 0:
                {
                    uint? status = null;
                    try { if (FailureStatus(_handle, out uint native) == 1) status = native; }
                    catch (EntryPointNotFoundException) { }
                    throw new MobileQuicHandshakeException(status);
                }
                case > 0:
                    return budget;
                default:
                    await Task.Delay(5, cancellation).ConfigureAwait(false);
                    break;
            }
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        if (data.Length == 0 || data.Length > _send.Length) throw new ArgumentOutOfRangeException(nameof(data));
        data.CopyTo(_send);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Send(_handle, _send, (ushort)data.Length);
            switch (status)
            {
                case < 0:
                    throw new IOException("Mobile QUIC send failed");
                case > 0:
                    return;
                default:
                    await Task.Delay(2, cancellation).ConfigureAwait(false);
                    break;
            }
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation)
    {
        int delay = 2;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int length = Receive(_handle, _receive, (ushort)_receive.Length);
            switch (length)
            {
                case < 0:
                    throw new IOException("Mobile QUIC receive failed");
                case > 0:
                    return _receive.AsMemory(0, length);
                default:
                    await Task.Delay(delay, cancellation).ConfigureAwait(false);
                    delay = Math.Min(16, delay * 2);
                    break;
            }
        }
    }

    [DllImport(Library, EntryPoint = "rd_mobile_quic_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Stop(Handle endpoint);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenStream(Handle endpoint, out nint stream);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_read", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadStream(StreamHandle stream, [Out] byte[] data, uint capacity);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_write", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WriteStream(StreamHandle stream, byte[] data, uint count);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_wait", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WaitStream(StreamHandle stream, int writable, NativeQuicReadyCallback? callback, nint context);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_set_priority", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetStreamPriority(StreamHandle stream, ushort priority);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_stream_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void CloseStream(nint stream);

    private sealed class StreamHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly Handle _owner;
        public StreamHandle(Handle owner, nint value) : base(true) { _owner = owner; SetHandle(value); }
        protected override bool ReleaseHandle()
        {
            try { CloseStream(handle); }
            finally { _owner.DangerousRelease(); }
            return true;
        }
    }

    public ValueTask<Stream> OpenReliableStream(CancellationToken cancellation, ushort? priority = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!ReliableStreamsAvailable) throw new IOException("Mobile QUIC reliable streams unavailable");
        bool retained = false;
        try
        {
            _handle.DangerousAddRef(ref retained);
            if (OpenStream(_handle, out nint value) != 0) throw new IOException("Could not open mobile QUIC stream");
            var child = new StreamHandle(_handle, value);
            retained = false;
            try
            {
                if (priority is { } streamPriority)
                {
                    try
                    {
                        if (SetStreamPriority(child, streamPriority) != 0) throw new IOException("Could not set QUIC stream priority");
                    }
                    catch (EntryPointNotFoundException) { }
                }
            }
            catch { child.Dispose(); throw; }
            return ValueTask.FromResult<Stream>(new NativeQuicStream<StreamHandle>(child, ReadStream, WriteStream, WaitStream));
        }
        finally { if (retained) _handle.DangerousRelease(); }
    }

    public void EnableReliableStreams() => throw new NotSupportedException();
    public ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation, ushort? priority = null) => throw new NotSupportedException();

    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (Supported.Value is 2 or 3 or 4) Stop(_handle); }
        finally { _handle.Dispose(); }
    }
}
