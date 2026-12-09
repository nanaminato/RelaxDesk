using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Core;

// libjuice owns the public UDP socket. Only opaque QUIC packets traverse ICE,
// while MsQuic binds to a separate loopback socket and still verifies Host TLS.
public sealed class LibjuiceIceVideoPath : IIceVideoPath, IIceCandidateRefresh
{
    const string Library = "RelaxDesk.Libjuice";
    static readonly Lazy<nint> LibraryHandle = new(() =>
    {
        string? path = Environment.GetEnvironmentVariable("RELAXDESK_ICE_LIBRARY");
        if (path is null && OperatingSystem.IsWindows()) path = Path.Combine(AppContext.BaseDirectory, "juice.dll");
        if (path is not null) return Path.IsPathFullyQualified(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
        return NativeLibrary.TryLoad("libjuice.so", typeof(LibjuiceIceVideoPath).Assembly, null, out var library) ? library : 0;
    });

    static LibjuiceIceVideoPath() => NativeLibrary.SetDllImportResolver(typeof(LibjuiceIceVideoPath).Assembly,
        (name, _, _) => name == Library ? LibraryHandle.Value : 0);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void ReceiveNative(nint agent, nint data, nuint size, nint user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void GatheredNative(nint agent, nint user);

    [StructLayout(LayoutKind.Sequential)]
    struct Config
    {
        public int Mode;
        public nint StunHost;
        public ushort StunPort;
        public nint TurnServers;
        public int TurnCount;
        public nint BindAddress;
        public ushort PortBegin, PortEnd;
        public nint OnState, OnCandidate, OnGathered;
        public nint OnReceive, User;
    }

    sealed class Agent : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Agent() : base(true) { }
        protected override bool ReleaseHandle() { Destroy(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "juice_create", CallingConvention = CallingConvention.Cdecl)]
    static extern Agent Create(ref Config config);
    [DllImport(Library, EntryPoint = "juice_destroy", CallingConvention = CallingConvention.Cdecl)]
    static extern void Destroy(nint agent);
    [DllImport(Library, EntryPoint = "juice_gather_candidates", CallingConvention = CallingConvention.Cdecl)]
    static extern int GatherNative(Agent agent);
    [DllImport(Library, EntryPoint = "juice_get_local_description", CallingConvention = CallingConvention.Cdecl)]
    static extern int Description(Agent agent, [Out] byte[] data, nuint size);
    [DllImport(Library, EntryPoint = "juice_set_remote_description", CallingConvention = CallingConvention.Cdecl)]
    static extern int SetRemote(Agent agent, [MarshalAs(UnmanagedType.LPUTF8Str)] string description);
    [DllImport(Library, EntryPoint = "juice_get_state", CallingConvention = CallingConvention.Cdecl)]
    static extern int State(Agent agent);
    [DllImport(Library, EntryPoint = "juice_send", CallingConvention = CallingConvention.Cdecl)]
    static extern int Send(Agent agent, byte[] data, nuint size);

    readonly Socket _proxy = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    readonly Agent _agent;
    readonly ReceiveNative _receive;
    readonly GatheredNative _gathered;
    readonly TaskCompletionSource _gatheringComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task _uploader;
    readonly Action<string>? _inboundProbe;
    readonly Action<string>? _outboundProbe;
    int _inboundSamples, _outboundSamples;
    IPEndPoint? _localPeer;
    int _disposed;

    public IPEndPoint LocalProxy { get; }
    public static bool Available => LibraryHandle.Value != 0;

    public static async Task VerifyRuntime()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var agent = new LibjuiceIceVideoPath(null, null, 3478, IPAddress.Loopback.ToString());
        if (IceVideoProtocol.FilterLocalDescription(await agent.Gather(deadline.Token).ConfigureAwait(false)) is null)
            throw new IOException("libjuice could not gather a loopback candidate.");
    }

    public static LibjuiceIceVideoPath? TryOpen(IPEndPoint? localPeer = null, string? stunOverride = null,
        Action<string>? diagnostic = null, long stunAttempt = 0, Action<string>? inboundProbe = null,
        Action<string>? outboundProbe = null)
    {
        if (!Available)
        {
            diagnostic?.Invoke("ice_agent result=native-unavailable");
            return null;
        }
        string? stun = SelectStunHost(stunOverride ?? Environment.GetEnvironmentVariable("RELAXDESK_STUN_HOST"),
            Environment.GetEnvironmentVariable("RELAXDESK_STUN_FALLBACK_HOSTS"), stunAttempt);
        ushort port = ushort.TryParse(Environment.GetEnvironmentVariable("RELAXDESK_STUN_PORT"), out ushort configured) && configured > 0
            ? configured : (ushort)3478;
        try
        {
            var path = new LibjuiceIceVideoPath(localPeer, stun, port, inboundProbe: inboundProbe, outboundProbe: outboundProbe);
            diagnostic?.Invoke($"ice_agent result=ready stun_configured={!string.IsNullOrWhiteSpace(stun)}");
            return path;
        }
        catch (Exception error) when (error is IOException or SocketException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            diagnostic?.Invoke($"ice_agent result=open-failed type={error.GetType().Name}");
            return null;
        }
    }

    internal static string? SelectStunHost(string? primary, string? fallbacks, long attempt)
    {
        if (fallbacks is not { Length: > 0 and <= 1024 }) return primary;
        var hosts = fallbacks.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(host => Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            .Prepend(primary)
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();
        return hosts.Length == 0 ? null : hosts[Math.Max(0, attempt) % hosts.Length];
    }

    public LibjuiceIceVideoPath(IPEndPoint? localPeer, string? stunHost, ushort stunPort, string? bindAddress = null,
        Action<string>? inboundProbe = null, Action<string>? outboundProbe = null)
    {
        this._localPeer = localPeer;
        this._inboundProbe = inboundProbe;
        this._outboundProbe = outboundProbe;
        _receive = ReceiveFromIce;
        _gathered = (_, _) => _gatheringComplete.TrySetResult();
        nint stun = Marshal.StringToCoTaskMemUTF8(stunHost);
        nint bind = Marshal.StringToCoTaskMemUTF8(bindAddress);
        try
        {
            _proxy.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            LocalProxy = (IPEndPoint)_proxy.LocalEndPoint!;
            var config = new Config
            {
                StunHost = stun, StunPort = stunPort, BindAddress = bind,
                OnReceive = Marshal.GetFunctionPointerForDelegate(_receive),
                OnGathered = Marshal.GetFunctionPointerForDelegate(_gathered)
            };
            _agent = Create(ref config);
            if (_agent.IsInvalid) { _agent.Dispose(); throw new IOException("ICE agent could not start"); }
            _uploader = ForwardLocal();
        }
        catch
        {
            _proxy.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeCoTaskMem(stun);
            Marshal.FreeCoTaskMem(bind);
        }
    }

    public async Task<string?> Gather(CancellationToken cancellation) =>
        (await GatherInitial(cancellation).ConfigureAwait(false)).Description;

    Task<IceCandidateSnapshot> IIceCandidateRefresh.GatherInitial(CancellationToken cancellation) => GatherInitial(cancellation);

    async Task<IceCandidateSnapshot> GatherInitial(CancellationToken cancellation)
    {
        if (GatherNative(_agent) != 0) return new(null, true);
        // Use the available host candidates if STUN is slower than the discovery budget.
        try { await _gatheringComplete.Task.WaitAsync(TimeSpan.FromMilliseconds(650), cancellation); }
        catch (TimeoutException) { }
        cancellation.ThrowIfCancellationRequested();
        bool complete = _gatheringComplete.Task.IsCompleted;
        return new(ReadDescription(), complete);
    }

    async Task<string?> IIceCandidateRefresh.Refresh(CancellationToken cancellation)
    {
        try { await _gatheringComplete.Task.WaitAsync(TimeSpan.FromMilliseconds(350), cancellation); }
        catch (TimeoutException) { }
        cancellation.ThrowIfCancellationRequested();
        return ReadDescription();
    }

    string? ReadDescription()
    {
        var buffer = new byte[IceVideoProtocol.NativeDescriptionBufferSize];
        if (Description(_agent, buffer, (nuint)buffer.Length) != 0) return null;
        int length = Array.IndexOf(buffer, (byte)0);
        return length > 0 ? Encoding.ASCII.GetString(buffer, 0, length) : null;
    }

    public async Task<bool> Nominate(string description, CancellationToken cancellation)
    {
        if (SetRemote(_agent, description) != 0) return false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            int state = State(_agent);
            if (state == 4) return true; // libjuice COMPLETED means a pair was nominated.
            if (state == 5) return false;
            await Task.Delay(20, cancellation);
        }
    }

    async Task ForwardLocal()
    {
        var data = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                SocketReceiveFromResult result;
                try { result = await _proxy.ReceiveFromAsync(data.AsMemory(), SocketFlags.None, any).ConfigureAwait(false); }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or
                    SocketError.ConnectionRefused or SocketError.MessageSize)
                {
                    // A UDP peer can disappear while QUIC reconnects; the proxy still owns the socket.
                    await Task.Delay(10).ConfigureAwait(false);
                    continue;
                }
                if (result.RemoteEndPoint is not IPEndPoint source || !IPAddress.IsLoopback(source.Address)) continue;
                var expected = Interlocked.CompareExchange(ref _localPeer, source, null) ?? source;
                if (expected.Equals(source) && result.ReceivedBytes > 0)
                {
                    int sent = Send(_agent, data, (nuint)result.ReceivedBytes);
                    if (_outboundProbe is { } report && _outboundSamples < 256)
                    {
                        ++_outboundSamples;
                        report($"quic_ice_tx status={sent} {PacketFingerprint(data.AsSpan(0, result.ReceivedBytes))}");
                    }
                }
            }
        }
        catch (Exception error) when (error is ObjectDisposedException or SocketException) { }
    }

    void ReceiveFromIce(nint _, nint data, nuint size, nint user)
    {
        var peer = Volatile.Read(ref _localPeer);
        if (peer is null || size is 0 or > 2048 || Volatile.Read(ref _disposed) != 0) return;
        var buffer = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            Marshal.Copy(data, buffer, 0, (int)size);
            if (_inboundProbe is { } report && _inboundSamples < 256)
            {
                ++_inboundSamples;
                report($"quic_ice_rx {PacketFingerprint(buffer.AsSpan(0, (int)size))}");
            }
            _proxy.SendTo(buffer, 0, (int)size, SocketFlags.None, peer);
        }
        catch (Exception error) when (error is ObjectDisposedException or SocketException) { }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static string PacketFingerprint(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(payload, hash);
        return $"bytes={payload.Length} hash={Convert.ToHexString(hash[..12])}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _proxy.Dispose();
        _agent.Dispose();
        _uploader.GetAwaiter().GetResult();
        GC.KeepAlive(_receive);
        GC.KeepAlive(_gathered);
    }
}
