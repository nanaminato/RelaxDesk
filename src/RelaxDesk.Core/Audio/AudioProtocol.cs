using System.Buffers.Binary;

namespace RelaxDesk.Core;

public sealed record AudioFrame(long Sequence,long Timestamp100ns,bool Discontinuity,byte[] Data)
{
    public int Frames=>Data.Length/AudioProtocol.FrameBytes;
}

// Fixed LAN baseline: 48 kHz stereo signed little-endian PCM16. No codec dependency.
public static class AudioProtocol
{
    public const int Rate=48000,Channels=2,FrameBytes=4,MaximumFrames=4800,HeaderSize=40;
    const uint Magic=0x31414452;
    public static void Validate(AudioFrame frame)
    {
        if(frame.Sequence<=0||frame.Timestamp100ns<0||frame.Data.Length is <=0 or >MaximumFrames*FrameBytes||frame.Data.Length%FrameBytes!=0)
            throw new InvalidDataException("Invalid audio frame");
    }
    public static async Task Write(Stream stream,AudioFrame frame,CancellationToken ct=default)
    {
        Validate(frame);
        byte[] packet = new byte[HeaderSize + frame.Data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), frame.Discontinuity ? (ushort)1 : (ushort)0);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(16), frame.Timestamp100ns);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), frame.Frames);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(28), frame.Data.Length);
        frame.Data.CopyTo(packet.AsSpan(HeaderSize));
        await stream.WriteAsync(packet, ct);
    }
    public static async Task<AudioFrame> Read(Stream stream,CancellationToken ct=default)
    {
        byte[] header=new byte[HeaderSize];await stream.ReadExactlyAsync(header,ct);
        int frames=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24)),bytes=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28));
        ushort flags=BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        long sequence=BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8)),timestamp=BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
        if(BinaryPrimitives.ReadUInt32LittleEndian(header)!=Magic||BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4))!=1||flags>1||
            sequence<=0||timestamp<0||frames is <1 or >MaximumFrames||bytes!=frames*FrameBytes||BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32))!=0)
            throw new InvalidDataException("Invalid audio header");
        byte[] payload=new byte[bytes];await stream.ReadExactlyAsync(payload,ct);return new(sequence,timestamp,flags!=0,payload);
    }
    public static byte[] Gain(ReadOnlySpan<byte> data,double volume,bool muted)
    {
        if (data.Length > MaximumFrames * FrameBytes) throw new ArgumentException("Invalid audio gain");
        byte[] result = new byte[data.Length];
        ApplyGain(data, result, volume, muted);
        return result;
    }

    public static void ApplyGain(ReadOnlySpan<byte> data, Span<byte> output, double volume, bool muted)
    {
        if (!double.IsFinite(volume) || volume is < 0 or > 1 || data.Length % FrameBytes != 0 ||
            data.Length > MaximumFrames * FrameBytes || output.Length != data.Length)
            throw new ArgumentException("Invalid audio gain");
        if (muted || volume == 0)
            output.Clear();
        else if (volume == 1)
            data.CopyTo(output);
        else
        {
            for (int i = 0; i < data.Length; i += sizeof(short))
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(data[i..]);
                BinaryPrimitives.WriteInt16LittleEndian(output[i..], (short)Math.Round(sample * volume));
            }
        }
    }

    public static bool IsSilent(ReadOnlySpan<byte> data) =>
        !data.ContainsAnyExcept((byte)0);
}

// An optional audio failure must be handled by its owner, never a video queue.
public sealed class AudioJitterBuffer
{
    readonly Queue<AudioFrame> queue=new();readonly object sync=new();
    long sequence,timestamp,discontinuitySequence;int frames;
    public const int CapacityFrames=9600;
    public long Dropped{get;private set;}
    public int BufferedFrames{get{lock(sync)return frames;}}
    public long DiscontinuitySequence{get{lock(sync)return discontinuitySequence;}}
    public void Push(AudioFrame frame)
    {
        AudioProtocol.Validate(frame);
        lock(sync)
        {
            if(frame.Sequence<=sequence||!frame.Discontinuity&&frame.Timestamp100ns<timestamp)throw new InvalidDataException("Replayed or regressed audio");
            sequence=frame.Sequence;timestamp=frame.Timestamp100ns;
            if(frame.Discontinuity){Dropped+=queue.Count;queue.Clear();frames=0;discontinuitySequence=frame.Sequence;}
            while(frames+frame.Frames>CapacityFrames){var old=queue.Dequeue();frames-=old.Frames;Dropped++;}
            queue.Enqueue(frame);frames+=frame.Frames;
        }
    }
    public bool TryTake(out AudioFrame? frame){lock(sync){if(!queue.TryDequeue(out frame))return false;frames-=frame.Frames;return true;}}
    // Keep replay state when muting/flushing within a session.
    public void Flush(){lock(sync){Dropped+=queue.Count;queue.Clear();frames=0;}}
}
