using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Protocol;

public record Packet(string Kind, long Sequence = 0, int Width = 0, int Height = 0, byte[]? Data = null, string? Text = null, int X = 0, int Y = 0, int Code = 0, bool Up = false, double CaptureMs = 0, double EncodeMs = 0, string[]? Capabilities = null, string[]? Features = null, string? Origin = null, long Revision = 0, string? DataTicket = null, bool FileResume = false, string? FileScope = null, int InputVersion = 0, RemoteInput? Input = null, string? ClipboardTicket = null, int DisplayVersion = 0, DisplaySessionInfo? DisplayState = null, string? DisplayId = null, long DisplayGeneration = 0, string? AudioTicket = null, int VideoVersion = 0, VideoSettings? VideoSettings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NetworkMode? Network = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int QuicPort = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? QuicTicket = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuicSendStatistics? QuicSend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QueryVideoQueue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoQueueStatistics? VideoQueue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AudioSendQueueStatistics? AudioSendQueue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PointerBrotli = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QuicRecovery = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IceVideo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QuicFile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QuicAttachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QuicControl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? VideoScaling = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SessionEndReason? EndReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VideoFallbackReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReconnectOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceCredential = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ClipboardRecovery = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClipboardPull = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PointerSync = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SkipUnchanged = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RemotePointerUpdate? Pointer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LockedConsoleSas = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RdpTakeover = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DirectTcp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientPlatform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ClipboardImagePull = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MicrophoneFormat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MicrophoneUnavailable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] VideoPolicyLimits VideoLimits = VideoPolicyLimits.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoProfile? VideoProfile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequestEncoderStatus = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VideoEncoderStatus? EncoderStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hevc = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Av1 = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SignInGrant = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EndAfterSignIn = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HevcHdr = false,
    [property: JsonPropertyName("addressFamilyPreference"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? AddressFamilyPreference = null)
{
    public override string ToString() => $"Packet kind={Kind} sequence={Sequence} (payload redacted)";

    private bool HasCommonOptionalFieldsEmpty() =>
        Width == 0 && Height == 0 && Data is null && Text is null && X == 0 && Y == 0 && Code == 0 && !Up
        && CaptureMs == 0 && EncodeMs == 0 && Capabilities is null && Features is null && Origin is null && Revision == 0
        && DataTicket is null && !FileResume && FileScope is null && InputVersion == 0 && ClipboardTicket is null
        && DisplayVersion == 0 && DisplayState is null && AudioTicket is null && VideoVersion == 0 && VideoSettings is null
        && Network is null && QuicPort == 0 && QuicTicket is null && QuicSend is null && DeviceKey is null
        && VideoQueue is null && AudioSendQueue is null && PointerBrotli is null && QuicRecovery is null && IceVideo is null
        && QuicFile is null && QuicAttachments is null && QuicControl is null && VideoScaling is null && EndReason is null
        && VideoFallbackReason is null && !ReconnectOnly && DeviceCredential is null && ClipboardRecovery is null
        && ClipboardPull is null && PointerSync is null && SkipUnchanged is null && Pointer is null && !LockedConsoleSas && !RdpTakeover
        && DirectTcp is null && ClientPlatform is null && ClipboardImagePull is null && MicrophoneFormat is null
        && MicrophoneUnavailable is null && VideoLimits == VideoPolicyLimits.None && VideoProfile is null
        && !RequestEncoderStatus && EncoderStatus is null && !HevcHdr && !Hevc && !Av1 && SignInGrant is null && !EndAfterSignIn && AddressFamilyPreference is null;

    internal bool HasOnlyInputV2Fields() => QueryVideoQueue is null && HasCommonOptionalFieldsEmpty();

    internal bool IsPingWithVideoQueueOnly() =>
        Kind == "ping-v2" && QueryVideoQueue == true && Input is null && DisplayId is null && DisplayGeneration == 0
        && HasCommonOptionalFieldsEmpty();
}

[JsonSerializable(typeof(Packet))]
internal sealed partial class PacketJsonContext : JsonSerializerContext;

internal sealed class PooledFramedBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;

    public PooledFramedBufferWriter(int initialCapacity = 512)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        _written = sizeof(int);
    }

    public int BodyLength => _written - sizeof(int);

    public ReadOnlyMemory<byte> WrittenFramedMemory()
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer, BodyLength);
        return _buffer.AsMemory(0, _written);
    }

    public ReadOnlyMemory<byte> HeaderMemory()
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer, BodyLength);
        return _buffer.AsMemory(0, sizeof(int));
    }

    public ReadOnlyMemory<byte> BodyMemory() => _buffer.AsMemory(sizeof(int), BodyLength);

    public void Advance(int count) => _written += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void EnsureCapacity(int sizeHint)
    {
        int need = Math.Max(sizeHint, 256);
        if (_buffer.Length - _written >= need) return;
        int target = Math.Max(_buffer.Length * 2, _written + need);
        byte[] grown = ArrayPool<byte>.Shared.Rent(target);
        _buffer.AsSpan(0, _written).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
        _buffer = grown;
    }

    public void ClearAndDispose(bool zeroSensitive)
    {
        if (zeroSensitive)
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _written));
        ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
        _buffer = [];
        _written = 0;
    }

    public void Dispose()
    {
        if (_buffer.Length != 0)
            ClearAndDispose(zeroSensitive: false);
    }
}

public static class Wire
{
    public const int Limit = 32 * 1024 * 1024;

    private static bool IsSensitive(string kind) =>
        kind is FullControlProtocol.PasswordRequest or TotpExchange.Response or "signin-profile";

    // Keep admission and capability payloads unchanged. Omit default values
    // only for frequent established-session messages. A zero RepeatCount is
    // invalid and must survive serialization (the constructor default is 1).
    private static readonly PacketJsonContext CompactControl = new(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    });

    private static readonly PacketJsonContext StrictAdmission = new(new JsonSerializerOptions
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    });

    public static async Task Write(Stream stream, Packet packet, CancellationToken ct = default)
    {
        bool sensitive = IsSensitive(packet.Kind);
        using var framed = new PooledFramedBufferWriter(packet.Kind == "signin-profile" ? 32768 : 512);
        try
        {
            bool compact = packet.Kind is "ping-v2" or "pong-v2" && packet.Input is null ||
                packet.Kind == "input-v2" && packet.HasOnlyInputV2Fields() && packet.Input is { RepeatCount: > 0 };
            using (var writer = new Utf8JsonWriter(framed))
                JsonSerializer.Serialize(writer, packet, compact ? CompactControl.Packet : PacketJsonContext.Default.Packet);
            if (framed.BodyLength > Limit) throw new InvalidDataException("Packet too large");
            await stream.WriteAsync(framed.WrittenFramedMemory(), ct);
        }
        finally
        {
            framed.ClearAndDispose(sensitive);
        }
    }

    public static async Task<Packet> Read(Stream stream, CancellationToken ct = default, int maximumLength = Limit)
    {
        if (maximumLength is < 2 or > Limit) throw new ArgumentOutOfRangeException(nameof(maximumLength));
        byte[] header = ArrayPool<byte>.Shared.Rent(sizeof(int));
        int length;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, sizeof(int)), ct);
            length = BinaryPrimitives.ReadInt32LittleEndian(header);
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
        if (length < 2 || length > maximumLength) throw new InvalidDataException("Invalid packet length");
        byte[] body = ArrayPool<byte>.Shared.Rent(length);
        bool zero = true;
        try
        {
            await stream.ReadExactlyAsync(body.AsMemory(0, length), ct);
            var packet = JsonSerializer.Deserialize(body.AsSpan(0, length), PacketJsonContext.Default.Packet);
            if (packet is null || string.IsNullOrWhiteSpace(packet.Kind)) throw new InvalidDataException("Missing packet type");
            zero = IsSensitive(packet.Kind);
            if (FullControlProtocol.IsRequest(packet.Kind) || packet.Kind == FullControlProtocol.PasswordRequest ||
                packet.Kind is TotpExchange.Challenge or TotpExchange.Response or TotpExchange.Cancelled or
                TotpExchange.Accepted or TotpExchange.Rejected or TextInjectionProtocol.StatusKind or
                AdmissionFeedback.Capability or AdmissionFeedback.Receipt ||
                packet.Kind == HostResolutionMenu.Request ||
                packet.Kind == "input-v2" && packet.Input?.TextMode is not null)
                packet = JsonSerializer.Deserialize(body.AsSpan(0, length), StrictAdmission.Packet)!;
            return packet;
        }
        finally
        {
            if (zero) System.Security.Cryptography.CryptographicOperations.ZeroMemory(body.AsSpan(0, length));
            ArrayPool<byte>.Shared.Return(body);
        }
    }
}

public sealed class AccessGate
{
    private readonly object _sync = new();
    private bool _approved;

    private volatile bool _inputAllowed, _inputRevoked;
    // For an already admitted asynchronous write, after it acquires the IPC writer.
    public bool InputAuthorized => _inputAllowed && !_inputRevoked;
    private readonly HashSet<string> _features = [];
    public bool Approved { get { lock (_sync) return _approved; } }
    private long _sequence;
    private int _inputVersion;
    private int _displayVersion;
    private int _videoVersion;
    private bool _videoScaling;
    private bool _allowTextMode;

    public void Approve(IEnumerable<string>? grantedFeatures = null, int inputVersion = 0, int displayVersion = 0, int videoVersion = 0, bool allowInput = true, bool videoScaling = false, bool allowTextMode = false)
    {
        if (inputVersion is not (0 or InputProtocol.Version)) throw new InvalidDataException("Unsupported input version");
        if (!DisplayProtocol.Supported(displayVersion) || displayVersion != 0 && inputVersion != InputProtocol.Version) throw new InvalidDataException("Unsupported display version");
        if (!VideoSettingsProtocol.Supported(videoVersion) || videoScaling && (videoVersion != VideoSettingsProtocol.Version || displayVersion != DisplayProtocol.TopologyVersion))
            throw new InvalidDataException("Unsupported video version or scaling profile");
        var grants = SessionCapabilities.Validate(grantedFeatures?.ToArray());
        lock (_sync)
        {
            _approved = true;
            _inputAllowed = allowInput;
            _inputRevoked = false;
            _inputVersion = inputVersion;
            _displayVersion = displayVersion;
            _videoVersion = videoVersion;
            _videoScaling = videoScaling;
            _allowTextMode = allowTextMode && inputVersion == InputProtocol.Version;
            _sequence = 0;
            _features.Clear();
            foreach (string feature in grants) { _features.Add(feature); }
        }
    }

    public void Revoke() { lock (_sync) { _approved = false; _inputAllowed = false; _inputVersion = 0; _allowTextMode = false; _features.Clear(); } }
    public void RevokeFeature(string feature) { lock (_sync) _features.Remove(feature); }
    public bool Allows(string feature) { lock (_sync) return _approved && _features.Contains(feature); }
    public void RevokeInput() { lock (_sync) _inputRevoked = true; }

    public bool Accept(Packet p) => AcceptInput(p, discardRevoked: false);

    private bool AcceptInput(Packet p, bool discardRevoked)
    {
        lock (_sync)
        {
            if (p.MicrophoneFormat is not null || p.MicrophoneUnavailable is not null) return false;
            if (!PointerProtocol.Empty(p) || p.ClipboardPull is not null || p.ClipboardRecovery is not null || p.ClipboardImagePull is not null || !_inputAllowed || _inputRevoked && !discardRevoked || p.PointerBrotli is not null || p.Network is not null || p.QuicPort != 0 || p.QuicTicket is not null || p.QuicSend is not null || p.DeviceKey is not null || p.QueryVideoQueue is not null || p.VideoQueue is not null || p.AudioSendQueue is not null || !VideoSettingsProtocol.Empty(p)) return false;
            if (p.Kind == "input-v2")
            {
                if (!_approved || _inputVersion != InputProtocol.Version || p.Sequence <= _sequence || !InputProtocol.ValidPacket(p, _displayVersion != 0, _allowTextMode)) return false;
                _sequence = p.Sequence;
                return true;
            }
            if (p.Input is not null || p.InputVersion != 0 || p.ClipboardTicket is not null || p.AudioTicket is not null || !DisplayProtocol.Empty(p) || _displayVersion != 0) return false;
            if (!_approved || p.Sequence <= _sequence || p.Kind != "input" || p.Code < 0 || p.Code > 259 || p.X < 0 || p.X > 65535 || p.Y < 0 || p.Y > 65535) return false;
            _sequence = p.Sequence;
            return true;
        }
    }

    public bool AcceptControl(Packet p)
    {
        lock (_sync)
        {
            if (!PointerProtocol.Empty(p) || p.MicrophoneFormat is not null || p.MicrophoneUnavailable is not null ||
                p.ClipboardPull is not null || p.ClipboardRecovery is not null || p.ClipboardImagePull is not null || p.VideoQueue is not null || p.AudioSendQueue is not null ||
                (p.QueryVideoQueue is not null && !p.IsPingWithVideoQueueOnly())) return false;
            if (p.PointerBrotli is not null || p.Network is not null || p.QuicPort != 0 || p.QuicTicket is not null || p.QuicSend is not null || p.DeviceKey is not null) return false;
            if (p.Kind == VideoSettingsProtocol.RequestKind)
            {
                if (!_approved || _videoVersion != VideoSettingsProtocol.Version || p.Sequence <= _sequence || !VideoSettingsProtocol.ValidCommand(p, _videoScaling)) return false;
                _sequence = p.Sequence;
                return true;
            }
            if (!VideoSettingsProtocol.Empty(p)) return false;
            switch (p.Kind)
            {
                case "input" or "input-v2":
                    return Accept(p);
                case HostResolutionMenu.Request:
                    if (!_approved || !InputAuthorized || _displayVersion != DisplayProtocol.TopologyVersion ||
                        p.Sequence <= _sequence || !HostResolutionMenu.ValidRequest(p)) return false;
                    _sequence = p.Sequence;
                    return true;
                case "display-select-v2" or "display-ready-v2" or "display-configured-v2":
                {
                    if (!_approved || _displayVersion == 0 || p.Kind == "display-configured-v2" && _displayVersion != DisplayProtocol.TopologyVersion || p.Sequence <= _sequence || !DisplayProtocol.ValidCommand(p)) return false;
                    _sequence = p.Sequence;
                    return true;
                }
            }

            if (p.Input is not null || p.InputVersion != 0 || p.ClipboardTicket is not null || p.AudioTicket is not null || !DisplayProtocol.Empty(p)) return false;
            if (!_approved || p.Sequence <= _sequence || p.Kind is not ("keyframe-v2" or "ping-v2")) return false;
            _sequence = p.Sequence;
            return true;
        }
    }

    // Revocation serializes with inline injection. Asynchronous forwarding reserves
    // its place here and rechecks authorization before writing to the worker.
    public bool TryExecuteInput(Packet packet, Action inject)
    {
        lock (_sync) { if (!AcceptInput(packet, discardRevoked: true)) return false; if (!_inputRevoked) inject(); return true; }
    }

    public bool TryExecuteFeature(string feature, Action action)
    {
        lock (_sync) { if (!_approved || !_features.Contains(feature)) return false; action(); return true; }
    }
}
