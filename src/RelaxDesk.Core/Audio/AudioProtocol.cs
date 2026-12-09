using System.Buffers.Binary;

namespace RelaxDesk.Core.Audio;

public sealed record AudioFrame(long Sequence,long Timestamp100Ns,bool Discontinuity,byte[] Data)
{
    public int Frames=>Data.Length/AudioProtocol.FrameBytes;
}

// Fixed LAN baseline: 48 kHz stereo signed little-endian PCM16. No codec dependency.
public static class AudioProtocol
{
    public const int Rate=48000,Channels=2,FrameBytes=4,MaximumFrames=4800,HeaderSize=40;
    private const uint Magic=0x31414452;
    // Below half a PCM16 sample even at full scale, so rounding gives the same output.
    private const double PcmGainTolerance = 0.5 / -(double)short.MinValue;

    public static bool IsUnityGain(double gain) => gain <= 1 && 1 - gain < PcmGainTolerance;
    public static void Validate(AudioFrame frame)
    {
        if(frame.Sequence<=0||frame.Timestamp100Ns<0||frame.Data.Length is <=0 or >MaximumFrames*FrameBytes||frame.Data.Length%FrameBytes!=0)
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
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(16), frame.Timestamp100Ns);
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
        if (muted || volume < PcmGainTolerance)
            output.Clear();
        else if (IsUnityGain(volume))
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
    private readonly Queue<AudioFrame> _queue=new();
    private readonly object _sync=new();
    private long _sequence,_timestamp,_discontinuitySequence;
    private int _frames;
    public const int CapacityFrames=9600;
    public long Dropped{get;private set;}
    public int BufferedFrames{get{lock(_sync)return _frames;}}
    public long DiscontinuitySequence{get{lock(_sync)return _discontinuitySequence;}}
    public void Push(AudioFrame frame)
    {
        AudioProtocol.Validate(frame);
        lock(_sync)
        {
            if(frame.Sequence<=_sequence||!frame.Discontinuity&&frame.Timestamp100Ns<_timestamp)throw new InvalidDataException("Replayed or regressed audio");
            _sequence=frame.Sequence;_timestamp=frame.Timestamp100Ns;
            if(frame.Discontinuity){Dropped+=_queue.Count;_queue.Clear();_frames=0;_discontinuitySequence=frame.Sequence;}
            while(_frames+frame.Frames>CapacityFrames){var old=_queue.Dequeue();_frames-=old.Frames;Dropped++;}
            _queue.Enqueue(frame);_frames+=frame.Frames;
        }
    }
    public bool TryTake(out AudioFrame? frame){lock(_sync){if(!_queue.TryDequeue(out frame))return false;_frames-=frame.Frames;return true;}}
    // Keep replay state when muting/flushing within a session.
    public void Flush(){lock(_sync){Dropped+=_queue.Count;_queue.Clear();_frames=0;}}
}
