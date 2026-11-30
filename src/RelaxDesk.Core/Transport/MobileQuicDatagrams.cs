using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Core;

public sealed class MobileQuicDatagrams : IQuicDatagrams
{
    const string Library = "relaxdesk_quic_client";
    static readonly Lazy<bool> Supported = new(() =>
    {
        try { return Abi() == 1; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return false; }
    });
    public static bool Available => Supported.Value;

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() { MobileQuicDatagrams.Close(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "rd_mobile_quic_abi", CallingConvention = CallingConvention.Cdecl)]
    static extern int Abi();
    [DllImport(Library, EntryPoint = "rd_mobile_quic_open", CallingConvention = CallingConvention.Cdecl)]
    static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string address, ushort port, byte[] certificate, uint size, out Handle handle);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_budget", CallingConvention = CallingConvention.Cdecl)]
    static extern int Budget(Handle handle);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_send", CallingConvention = CallingConvention.Cdecl)]
    static extern int Send(Handle handle, byte[] bytes, ushort size);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_receive", CallingConvention = CallingConvention.Cdecl)]
    static extern int Receive(Handle handle, [Out] byte[] bytes, ushort capacity);
    [DllImport(Library, EntryPoint = "rd_mobile_quic_close", CallingConvention = CallingConvention.Cdecl)]
    static extern void Close(nint handle);

    readonly Handle handle;
    readonly byte[] receive = new byte[QuicMediaAttachment.MaxDatagramBytes];
    readonly byte[] send = new byte[QuicMediaAttachment.MaxDatagramBytes];

    MobileQuicDatagrams(IPEndPoint endpoint, X509Certificate2 certificate)
    {
        byte[] der = certificate.RawData;
        if (Open(endpoint.Address.ToString(), checked((ushort)endpoint.Port), der, (uint)der.Length, out handle) != 0)
        {
            handle.Dispose();
            throw new IOException("Could not open mobile QUIC");
        }
    }

    public static MobileQuicDatagrams Connect(IPEndPoint endpoint, X509Certificate2 certificate) => new(endpoint, certificate);

    public async Task<int> WaitForBudget(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int budget = Budget(handle);
            if (budget < 0) throw new IOException("Mobile QUIC handshake failed");
            if (budget > 0) return budget;
            await Task.Delay(5, cancellation).ConfigureAwait(false);
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        if (data.Length == 0 || data.Length > send.Length) throw new ArgumentOutOfRangeException(nameof(data));
        data.CopyTo(send);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Send(handle, send, (ushort)data.Length);
            if (status < 0) throw new IOException("Mobile QUIC send failed");
            if (status > 0) return;
            await Task.Delay(2, cancellation).ConfigureAwait(false);
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation)
    {
        int delay = 2;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int length = Receive(handle, receive, (ushort)receive.Length);
            if (length < 0) throw new IOException("Mobile QUIC receive failed");
            if (length > 0) return receive.AsMemory(0, length);
            await Task.Delay(delay, cancellation).ConfigureAwait(false);
            delay = Math.Min(16, delay * 2);
        }
    }

    public void Dispose() => handle.Dispose();
}
