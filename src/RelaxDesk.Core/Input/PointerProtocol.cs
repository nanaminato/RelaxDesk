using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Input;

public enum RemoteCursorMode
{
    Default = 0,
    Shape = 1,
    Hidden = 2,
    HostManaged = 3
}

public sealed record RemotePointerUpdate(
    RemoteCursorMode Mode,
    uint PointerType = 0,
    int Width = 0,
    int Height = 0,
    int Pitch = 0,
    int HotspotX = 0,
    int HotspotY = 0,
    bool Compressed = false,
    byte[]? Data = null,
    long DisplayGeneration = 0)
{
    public override string ToString() => $"RemotePointerUpdate mode={Mode} type={PointerType} {Width}x{Height} gen={DisplayGeneration}";
}

public static class PointerProtocol
{
    public const string UpdateKind = "pointer-state-v1";
    public const int MaxWidth = 256;
    public const int MaxVisibleHeight = 256;
    public const int MaxUncompressedBytes = 256 * 1024;
    public const int MaxWireBytes = 128 * 1024;

    public static bool Empty(Packet p) => p.PointerSync is null && p.Pointer is null;

    public static Packet Encode(RemotePointerUpdate update, bool displayVersion = false)
    {
        Validate(update, displayVersion);
        return new Packet(UpdateKind, Pointer: update);
    }

    public static Packet DefaultPacket(long displayGeneration = 0) =>
        Encode(new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: displayGeneration), displayGeneration != 0);

    public static bool ValidPacket(Packet packet, bool displayVersion = false) =>
        packet.Kind == UpdateKind && packet.Pointer is { } update &&
        packet == new Packet(UpdateKind, Pointer: update) && Valid(update, displayVersion);

    public static bool Valid(RemotePointerUpdate? update, bool displayVersion = false)
    {
        try { Validate(update, displayVersion); return true; }
        catch (InvalidDataException) { return false; }
    }

    public static void Validate(RemotePointerUpdate? update, bool displayVersion = false)
    {
        if (update is null) throw new InvalidDataException("Missing pointer update");
        if (displayVersion ? update.DisplayGeneration is < 1 or > 1_000_000 : update.DisplayGeneration != 0)
            throw new InvalidDataException("Invalid pointer display generation");

        if (update.Mode is RemoteCursorMode.Default or RemoteCursorMode.Hidden or RemoteCursorMode.HostManaged)
        {
            if (update.PointerType != 0 || update.Width != 0 || update.Height != 0 || update.Pitch != 0 ||
                update.HotspotX != 0 || update.HotspotY != 0 || update.Compressed || update.Data is not null)
                throw new InvalidDataException("Unexpected payload on non-shape pointer update");
            return;
        }

        if (update.Mode != RemoteCursorMode.Shape)
            throw new InvalidDataException("Unknown remote cursor mode");

        if (update.PointerType is not (1 or 2 or 4))
            throw new InvalidDataException("Unsupported pointer shape type");
        bool mono = update.PointerType == 1;
        if (update.Width is < 1 or > MaxWidth || update.Height < 1 || (mono && update.Height % 2 != 0))
            throw new InvalidDataException("Invalid pointer shape dimensions");
        int visibleHeight = mono ? update.Height / 2 : update.Height;
        if (visibleHeight is < 1 or > MaxVisibleHeight)
            throw new InvalidDataException("Pointer visible height exceeds bound");
        int minPitch = mono ? (update.Width + 7) / 8 : update.Width * 4;
        if (update.Pitch < minPitch || update.Pitch > 4096 || (long)update.Pitch * update.Height > MaxUncompressedBytes)
            throw new InvalidDataException("Invalid pointer pitch");
        if (update.HotspotX < 0 || update.HotspotX >= update.Width || update.HotspotY < 0 || update.HotspotY >= visibleHeight)
            throw new InvalidDataException("Invalid pointer hotspot");
        if (update.Data is not { Length: > 0 and <= MaxWireBytes })
            throw new InvalidDataException("Invalid pointer payload size");

        int requiredBytes = checked(update.Pitch * update.Height);
        if (update.Compressed)
        {
            if (update.Data.Length <= 4)
                throw new InvalidDataException("Truncated compressed pointer payload");
            int rawLength = BinaryPrimitives.ReadInt32LittleEndian(update.Data);
            if (rawLength < requiredBytes || rawLength > MaxUncompressedBytes || rawLength <= update.Data.Length)
                throw new InvalidDataException("Invalid compressed pointer length");
        }
        else if (update.Data.Length < requiredBytes || update.Data.Length > MaxUncompressedBytes)
        {
            throw new InvalidDataException("Invalid raw pointer payload length");
        }
    }

    public static bool TryCreateShape(uint pointerType, int width, int height, int pitch, int hotspotX, int hotspotY,
        ReadOnlySpan<byte> shape, long displayGeneration, out RemotePointerUpdate update)
    {
        update = new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: displayGeneration);
        if (pointerType is not (1 or 2 or 4) || width is < 1 or > MaxWidth || height < 1)
            return false;
        bool mono = pointerType == 1;
        if (mono && height % 2 != 0)
            return false;
        int visibleHeight = mono ? height / 2 : height;
        if (visibleHeight is < 1 or > MaxVisibleHeight)
            return false;
        int minPitch = mono ? (width + 7) / 8 : width * 4;
        if (pitch < minPitch || pitch > 4096 || (long)pitch * height > shape.Length || shape.Length > MaxUncompressedBytes)
            return false;
        if (hotspotX < 0 || hotspotX >= width || hotspotY < 0 || hotspotY >= visibleHeight)
            return false;

        if (pointerType == 4)
        {
            for (int y = 0; y < visibleHeight; y++)
            {
                int rowOffset = y * pitch;
                for (int x = 0; x < width; x++)
                {
                    if (shape[rowOffset + x * 4 + 3] is not (0 or 255))
                        return false;
                }
            }
        }

        byte[]? compressed = null;
        if (shape.Length >= 64)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(shape.Length);
            try
            {
                if (BrotliEncoder.TryCompress(shape, scratch.AsSpan(4, shape.Length - 5), out int written, quality: 1, window: 10) &&
                    written + 4 <= MaxWireBytes)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(scratch, shape.Length);
                    compressed = scratch.AsSpan(0, written + 4).ToArray();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        if (compressed is null && shape.Length > MaxWireBytes)
            return false;

        update = new RemotePointerUpdate(
            RemoteCursorMode.Shape,
            pointerType,
            width,
            height,
            pitch,
            hotspotX,
            hotspotY,
            Compressed: compressed is not null,
            Data: compressed ?? shape.ToArray(),
            DisplayGeneration: displayGeneration);
        return true;
    }

    public static byte[] ExpandShape(RemotePointerUpdate update, bool displayVersion = false)
    {
        Validate(update, displayVersion);
        if (update.Mode != RemoteCursorMode.Shape || update.Data is null)
            throw new InvalidDataException("Pointer update does not carry a shape");

        byte[] raw;
        if (update.Compressed)
        {
            int expected = BinaryPrimitives.ReadInt32LittleEndian(update.Data);
            raw = new byte[expected];
            using var decoder = new BrotliDecoder();
            if (decoder.Decompress(update.Data.AsSpan(4), raw, out int consumed, out int written) != OperationStatus.Done ||
                consumed != update.Data.Length - 4 || written != expected)
                throw new InvalidDataException("Invalid compressed pointer bitmap");
        }
        else
        {
            raw = update.Data.ToArray();
        }

        if (update.PointerType == 4)
        {
            for (int y = 0; y < update.Height; y++)
            {
                int rowOffset = y * update.Pitch;
                for (int x = 0; x < update.Width; x++)
                {
                    if (raw[rowOffset + x * 4 + 3] is not (0 or 255))
                        throw new InvalidDataException("Invalid masked pointer alpha");
                }
            }
        }
        return raw;
    }
}
