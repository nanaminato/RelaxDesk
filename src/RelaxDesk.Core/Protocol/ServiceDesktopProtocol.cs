using System.Buffers.Binary;
using RelaxDesk.Core.Display;

namespace RelaxDesk.Core.Protocol;

public enum ServiceDesktopKind { Default = 0, Secure = 1, Transition = 2, Unchanged = 3 }
public sealed record ServiceDesktopFrame(long Sequence, long Epoch, ServiceDesktopKind Kind, int Width, int Height, byte[] Pixels, int PointerX=0, int PointerY=0);

// Local authenticated IPC only. Raw BGRA has an exact, bounded length; no JSON
// base64 copy and no payload allocation before the header is validated.
public static class ServiceDesktopProtocol
{
    public const string Ready = "service-desktop-ready-v1", Request = "service-desktop-frame-v1";
    public const string ConsolePrimary = "console-primary-v1";
    public const string ConsoleTopologyReady = "service-console-topology-v1";
    public const int HeaderSize = 48, MaximumPixels = 8_294_400;
    private const uint Magic = 0x31445352;
    public static DisplaySessionInfo ValidateConsolePrimary(DisplaySessionInfo state)
    {
        state = DisplayProtocol.Validate(state, true);
        if (state.Generation != 1 || state.Unavailable || !DisplayTopologyAuthorization.CanTrack(state) ||
            state.Allowed is not [var allowed] ||
            allowed != state.Selected || !state.Displays.Any(display => display.Id == allowed && display.Primary))
            throw new InvalidDataException("Invalid console primary display");
        string identity = DisplayTopologyAuthorization.Target(state, allowed);
        if (state.Displays.Count(display => display.Identity == identity) != 1)
            throw new InvalidDataException("Ambiguous console primary display identity");
        return state;
    }
    public static int Validate(ServiceDesktopFrame frame)
    {
        if (frame.Sequence <= 0 || frame.Epoch is < 1 or > 1_000_000 ||
            frame.Kind is not (ServiceDesktopKind.Default or ServiceDesktopKind.Secure or ServiceDesktopKind.Transition or ServiceDesktopKind.Unchanged))
            throw new InvalidDataException("Invalid service desktop identity/state");
        if (frame.Kind == ServiceDesktopKind.Unchanged)
        {
            if (frame.Width != 0 || frame.Height != 0 || frame.Pixels.Length != 0) throw new InvalidDataException("Unexpected desktop unchanged payload");
            return 0;
        }
        if (frame.Kind != ServiceDesktopKind.Secure)
        {
            if (frame.Width != 0 || frame.Height != 0 || frame.Pixels.Length != 0 || frame.PointerX != 0 || frame.PointerY != 0) throw new InvalidDataException("Unexpected desktop status payload");
            return 0;
        }
        if (frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height > MaximumPixels)
            throw new InvalidDataException("Service desktop geometry exceeds bound");
        int length = checked(frame.Width * frame.Height * 4);
        if (frame.Pixels.Length != length) throw new InvalidDataException("Service desktop pixel length mismatch");
        return length;
    }
    public static async Task Write(Stream stream, ServiceDesktopFrame frame, CancellationToken cancellation)
    {
        int length = Validate(frame);
        byte[] header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), frame.Epoch);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), (int)frame.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), frame.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36), length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), frame.PointerX);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), frame.PointerY);
        await stream.WriteAsync(header, cancellation).ConfigureAwait(false);
        if (length != 0) await stream.WriteAsync(frame.Pixels, cancellation).ConfigureAwait(false);
    }
    public static Task<ServiceDesktopFrame> Read(Stream stream, long expectedSequence, CancellationToken cancellation) =>
        Read(stream, expectedSequence, reusableBuffer: null, cancellation);

    public static async Task<ServiceDesktopFrame> Read(Stream stream, long expectedSequence, byte[]? reusableBuffer, CancellationToken cancellation)
    {
        byte[] header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)) != 1)
            throw new InvalidDataException("Unknown service desktop frame");
        var frame = new ServiceDesktopFrame(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8)),
            BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16)), (ServiceDesktopKind)BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24)),
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28)), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32)), [],
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(40)),BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(44)));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(36));
        if (frame.Sequence != expectedSequence || frame.Epoch is < 1 or > 1_000_000 ||
            frame.Kind is not (ServiceDesktopKind.Default or ServiceDesktopKind.Secure or ServiceDesktopKind.Transition or ServiceDesktopKind.Unchanged) ||
            (frame.Kind == ServiceDesktopKind.Secure
                ? frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height > MaximumPixels || length != (long)frame.Width * frame.Height * 4
                : frame.Kind == ServiceDesktopKind.Unchanged
                    ? frame.Width != 0 || frame.Height != 0 || length != 0
                    : frame.Width != 0 || frame.Height != 0 || length != 0 || frame.PointerX != 0 || frame.PointerY != 0))
            throw new InvalidDataException("Service desktop header/binding rejected");
        if (length == 0) return frame;
        byte[] pixels = reusableBuffer is { Length: > 0 } && reusableBuffer.Length == length ? reusableBuffer : new byte[length];
        await stream.ReadExactlyAsync(pixels, cancellation).ConfigureAwait(false);
        return frame with { Pixels = pixels };
    }
}

public enum ServiceInputDesktop { UserDesktop, UacConsent, LockedConsole }

// Worker-thread state. A change of desktop or its authorization invalidates
// all input stamped while the previous image was visible.
public sealed class ServiceDesktopEpoch
{
    private ServiceInputDesktop? _desktop;
    public long Epoch { get; private set; } = 1;
    public bool Secure => _desktop is ServiceInputDesktop.UacConsent or ServiceInputDesktop.LockedConsole;
    public bool Observe(ServiceInputDesktop current)
    {
        if (!Enum.IsDefined(current)) throw new InvalidDataException("Unsupported service desktop");
        if (_desktop == current) return false;
        if (_desktop is not null)
        {
            if (Epoch == 1_000_000) throw new IOException("Desktop epoch exhausted");
            Epoch++;
        }
        _desktop = current;
        return true;
    }
    public void BeginTransition()
    {
        if (_desktop is null) return;
        if (Epoch == 1_000_000) throw new IOException("Desktop epoch exhausted");
        Epoch++; _desktop = null;
    }
    public bool Accept(long epoch) => _desktop is not null && epoch == Epoch;
}
