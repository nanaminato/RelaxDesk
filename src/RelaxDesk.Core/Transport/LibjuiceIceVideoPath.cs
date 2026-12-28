using RelaxDesk.Core.Connection;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Core.Transport;

// libjuice owns the public UDP socket. Only opaque QUIC packets traverse ICE,
// while MsQuic binds to a separate loopback socket and still verifies Host TLS.
public sealed class LibjuiceIceVideoPath : IIceVideoPath, IIceCandidateRefresh
{
    private const string Library = "RelaxDesk.Libjuice";

    private static readonly Lazy<nint> LibraryHandle = new(() =>
    {
        string? path = Environment.GetEnvironmentVariable("RELAXDESK_ICE_LIBRARY");
        if (path is null && OperatingSystem.IsWindows()) path = Path.Combine(AppContext.BaseDirectory, "juice.dll");
        if (path is not null) return Path.IsPathFullyQualified(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
        return NativeLibrary.TryLoad("libjuice.so", typeof(LibjuiceIceVideoPath).Assembly, null, out var library) ? library : 0;
    });

    static LibjuiceIceVideoPath() => NativeLibrary.SetDllImportResolver(typeof(LibjuiceIceVideoPath).Assembly,
        (name, _, _) => name == Library ? LibraryHandle.Value : 0);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReceiveNative(nint agent, nint data, nuint size, nint user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StateNative(nint agent, int state, nint user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GatheredNative(nint agent, nint user);

    [StructLayout(LayoutKind.Sequential)]
    private struct Config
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

    private sealed class Agent : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Agent() : base(true) { }
        protected override bool ReleaseHandle() { Destroy(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "juice_set_log_level", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetLogLevel(int level);

    [DllImport(Library, EntryPoint = "juice_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern Agent Create(ref Config config);
    [DllImport(Library, EntryPoint = "juice_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint agent);
    [DllImport(Library, EntryPoint = "juice_gather_candidates", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GatherNative(Agent agent);
    [DllImport(Library, EntryPoint = "juice_get_local_description", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Description(Agent agent, [Out] byte[] data, nuint size);
    [DllImport(Library, EntryPoint = "juice_set_remote_description", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetRemote(Agent agent, [MarshalAs(UnmanagedType.LPUTF8Str)] string description);
    [DllImport(Library, EntryPoint = "juice_get_state", CallingConvention = CallingConvention.Cdecl)]
    private static extern int State(Agent agent);
    [DllImport(Library, EntryPoint = "juice_send", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Send(Agent agent, byte[] data, nuint size);

    private enum NativePreference { PreferIPv4 = 1, PreferIPv6 = 2, IPv4Only = 3, IPv6Only = 4 }

    [DllImport(Library, EntryPoint = "juice_set_address_preference", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetPreference(Agent agent, NativePreference preference);

    [DllImport(Library, EntryPoint = "juice_get_selected_candidates", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Selected(Agent agent, nint local, nuint localSize, [Out] byte[] remote, nuint remoteSize);

    public AddressFamilyPreference Preference { get; }
    public IceRemoteCandidate? SelectedRemote { get; private set; }

    private readonly Socket _proxy = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Agent _agent;
    private readonly ReceiveNative _receive;
    private readonly GatheredNative _gathered;
    private readonly StateNative _stateChanged;
    private readonly TaskCompletionSource<bool> _nomination = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _gatheringComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _uploader;
    private readonly Action<string>? _inboundProbe;
    private readonly Action<string>? _outboundProbe;
    private int _inboundSamples, _outboundSamples;
    private IPEndPoint? _localPeer;
    private int _disposed;

    public IPEndPoint LocalProxy { get; }
    public static bool Available => LibraryHandle.Value != 0;

    public static async Task VerifyRuntime()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var agent = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, null, 3478, IPAddress.Loopback.ToString());
        if (IceVideoProtocol.FilterLocalDescription(await agent.Gather(deadline.Token).ConfigureAwait(false)) is null)
            throw new IOException("libjuice could not gather a loopback candidate.");
    }

    public static LibjuiceIceVideoPath TryOpen(AddressFamilyPreference preference, IPEndPoint? localPeer = null, string? stunOverride = null,
        Action<string>? diagnostic = null, long stunAttempt = 0, Action<string>? inboundProbe = null,
        Action<string>? outboundProbe = null)
    {
        RequireRuntime();
        string? stun = SelectStunHost(stunOverride ?? Environment.GetEnvironmentVariable("RELAXDESK_STUN_HOST"),
            Environment.GetEnvironmentVariable("RELAXDESK_STUN_FALLBACK_HOSTS"), stunAttempt);
        ushort port = ushort.TryParse(Environment.GetEnvironmentVariable("RELAXDESK_STUN_PORT"), out ushort configured) && configured > 0
            ? configured : (ushort)3478;
        return new(preference, localPeer, stun, port, inboundProbe: inboundProbe, outboundProbe: outboundProbe);
    }

    public static void RequireRuntime()
    {
        if (!Available || !NativeLibrary.TryGetExport(LibraryHandle.Value, "juice_set_address_preference", out _) ||
            !NativeLibrary.TryGetExport(LibraryHandle.Value, "juice_get_selected_candidates", out _))
            throw new InvalidOperationException("Install the matching RelaxDesk libjuice library.");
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

    internal LibjuiceIceVideoPath(AddressFamilyPreference preference, IPEndPoint? localPeer, string? stunHost, ushort stunPort, string? bindAddress = null,
        Action<string>? inboundProbe = null, Action<string>? outboundProbe = null)
    {
        Preference = preference;
        _localPeer = localPeer;
        _inboundProbe = inboundProbe;
        _outboundProbe = outboundProbe;
        _receive = ReceiveFromIce;
        _stateChanged = (_, state, _) =>
        {
            // Never re-enter libjuice from a callback on the agent thread.
            if (state is 4 or 5) _nomination.TrySetResult(state == 4);
        };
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
                OnState = Marshal.GetFunctionPointerForDelegate(_stateChanged),
                OnReceive = Marshal.GetFunctionPointerForDelegate(_receive),
                OnGathered = Marshal.GetFunctionPointerForDelegate(_gathered)
            };
            SetLogLevel(6); // JUICE_LOG_LEVEL_NONE. Native logs can contain endpoints or SDP.
            _agent = Create(ref config);
            if (_agent.IsInvalid || SetPreference(_agent, preference switch
            {
                AddressFamilyPreference.PreferIPv4 => NativePreference.PreferIPv4,
                AddressFamilyPreference.PreferIPv6 => NativePreference.PreferIPv6,
                AddressFamilyPreference.IPv4Only => NativePreference.IPv4Only,
                AddressFamilyPreference.IPv6Only => NativePreference.IPv6Only,
                _ => throw new ArgumentOutOfRangeException(nameof(preference))
            }) != 0) throw new InvalidOperationException("ICE initialization failed. Check the libjuice installation.");
            _uploader = ForwardLocal();
        }
        catch
        {
            _agent?.Dispose();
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

    private async Task<IceCandidateSnapshot> GatherInitial(CancellationToken cancellation)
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

    private string? ReadDescription()
    {
        var buffer = new byte[IceVideoProtocol.NativeDescriptionBufferSize];
        if (Description(_agent, buffer, (nuint)buffer.Length) != 0) return null;
        int length = Array.IndexOf(buffer, (byte)0);
        return length > 0 ? Encoding.ASCII.GetString(buffer, 0, length) : null;
    }

    public async Task<bool> Nominate(string description, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (SetRemote(_agent, description) != 0) return false;
        // Each path owns one agent and one nomination. Confirm the pair is still live.
        if (!await _nomination.Task.WaitAsync(cancellation).ConfigureAwait(false) ||
            Volatile.Read(ref _disposed) != 0 || State(_agent) != 4) return false;
        byte[] buffer = new byte[256];
        if (Selected(_agent, 0, 0, buffer, (nuint)buffer.Length) == 0 &&
            Array.IndexOf(buffer, (byte)0) is > 0 and < 255 and var length)
            SelectedRemote = IceVideoProtocol.ParseSelected(Encoding.ASCII.GetString(buffer, 0, length));
        return !Preference.Strict() || SelectedRemote?.Family == Preference.PreferredFamily();
    }

    private async Task ForwardLocal()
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

    private void ReceiveFromIce(nint _, nint data, nuint size, nint user)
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

    private static string PacketFingerprint(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(payload, hash);
        return $"bytes={payload.Length} hash={Convert.ToHexString(hash[..12])}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _nomination.TrySetResult(false);
        _gatheringComplete.TrySetCanceled();
        _proxy.Dispose();
        _agent.Dispose();
        _uploader.GetAwaiter().GetResult();
        GC.KeepAlive(_receive);
        GC.KeepAlive(_gathered);
        GC.KeepAlive(_stateChanged);
    }
}
