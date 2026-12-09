using System.Buffers.Binary;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Audio;

// This ABI carries only framing and PCM. The caller identity and Windows
// target must come from the privileged producer handle and verified token.
internal static class VirtualMicrophoneProducerProtocol
{
    internal const uint Magic = 0x31434D52;
    internal const int HeaderBytes = 16;
    internal const byte Bind = 1, Write = 2, Revoke = 3;

    internal static void Lifecycle(Span<byte> request, byte operation, ulong generation)
    {
        if (request.Length != HeaderBytes || operation is not (Bind or Revoke))
            throw new ArgumentException("Invalid microphone lifecycle request");
        Header(request, operation, generation);
    }

    internal static void Frame(Span<byte> request, ReadOnlySpan<short> samples, ulong generation)
    {
        if (samples.Length != MicrophoneProtocol.SamplesPerFrame ||
            request.Length != HeaderBytes + samples.Length * sizeof(short))
            throw new ArgumentException("Invalid microphone PCM frame");
        Header(request, Write, generation);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(request[(HeaderBytes + i * sizeof(short))..], samples[i]);
    }

    private static void Header(Span<byte> request, byte operation, ulong generation)
    {
        if (generation == 0) throw new ArgumentOutOfRangeException(nameof(generation));
        BinaryPrimitives.WriteUInt32LittleEndian(request, Magic);
        request[4] = operation;
        request[5..8].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(request[8..], generation);
    }
}
