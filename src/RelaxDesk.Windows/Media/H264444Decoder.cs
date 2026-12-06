using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed partial class H264444Codec
{
    public Decoder CreateDecoder(int filterThreads = 2)
    {
        if (filterThreads is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(filterThreads));
        return new(this, filterThreads);
    }

    public sealed class Decoder : IDisposable
    {
        const int MaxTagSize = 0xFF_FFFF;
        readonly H264444Codec codec;
        readonly int filterThreads;
        readonly MemoryStream input = new();
        Process? process;
        int width, height, timestamp;

        internal Decoder(H264444Codec codec, int filterThreads)
        {
            this.codec = codec;
            this.filterThreads = filterThreads;
        }

        public void DecodeInto(byte[] data, int frameWidth, int frameHeight, byte[] pixels, CancellationToken cancellation)
        {
            if (pixels.Length != PixelBytes(frameWidth, frameHeight))
                throw new ArgumentException("Unexpected BGRA buffer size", nameof(pixels));
            if (data.Length > MediaProtocol.PayloadLimit || !Has444Sps(data))
                throw new InvalidDataException("Invalid H.264 4:4:4 access unit");
            cancellation.ThrowIfCancellationRequested();
            if (width != frameWidth || height != frameHeight || timestamp > int.MaxValue - 20)
            {
                Reset();
                width = frameWidth;
                height = frameHeight;
            }

            try
            {
                if (!WriteInput(data, process is null))
                {
                    // FLV uses a 24-bit tag length; the media protocol permits larger access units.
                    codec.DecodeSingleFrame(data, pixels, cancellation);
                    return;
                }
                process ??= Start();
                ReadFrameAsync(process, pixels, cancellation).GetAwaiter().GetResult();
                timestamp += 20;
            }
            catch
            {
                Reset();
                throw;
            }
        }

        Process Start()
        {
            var info = CreateStartInfo(codec.executable, "quiet", filterThreads);
            string[] arguments = ["-probesize", "32", "-analyzeduration", "1", "-threads", "2",
                "-thread_type", "slice", "-flags", "+low_delay", "-max_pixels", "8294400",
                "-drop_changed", "1", "-f", "flv", "-i", "pipe:0", "-copyts", "-map", "0:v",
                "-c:v", "rawvideo", "-threads", "1", "-pix_fmt", "bgra", "-fps_mode", "passthrough",
                "-enc_time_base", "1:1000", "-f", "tee",
                "[f=framecrc:flush_packets=1:onfail=abort]pipe:2|[f=rawvideo:flush_packets=1:onfail=abort]pipe:1"];
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            return Process.Start(info) ?? throw new IOException("FFmpeg did not start");
        }

        bool WriteInput(ReadOnlySpan<byte> data, bool first)
        {
            input.SetLength(0);
            if (first)
            {
                // FLV carries one AVC access unit per tag, so FFmpeg need not wait for
                // the next frame or EOF to find the boundary of an Annex B stream.
                input.Write("FLV\x01\x01\0\0\0\x09\0\0\0\0"u8);
                var remaining = data;
                ReadOnlySpan<byte> sps = default, pps = default, parameterSet;
                while (ReadNal(ref remaining, out parameterSet))
                {
                    if ((parameterSet[0] & 31) == 7 && sps.IsEmpty) sps = parameterSet;
                    if ((parameterSet[0] & 31) == 8 && pps.IsEmpty) pps = parameterSet;
                    if (!sps.IsEmpty && !pps.IsEmpty) break;
                }
                if (sps.Length is < 4 or > ushort.MaxValue || pps.IsEmpty || pps.Length > ushort.MaxValue)
                    throw new InvalidDataException("Invalid H.264 4:4:4 parameter sets");
                int configLength = 16 + sps.Length + pps.Length;
                WriteTagHeader(configLength, packetType: 0);
                input.Write([1, sps[1], sps[2], sps[3], 0xFF, 0xE1]);
                WriteNal(sps, shortLength: true);
                input.WriteByte(1);
                WriteNal(pps, shortLength: true);
                WriteTagEnd(configLength);
            }

            int start = (int)input.Position;
            WriteTagHeader(0, packetType: 1);
            bool idr = false;
            while (ReadNal(ref data, out var nal))
            {
                int type = nal[0] & 31;
                if (type is >= 1 and <= 4) throw new InvalidDataException("Expected an independent H.264 4:4:4 frame");
                idr |= type == 5;
                if (input.Position - start - 11 + 4 + nal.Length > MaxTagSize) return false;
                WriteNal(nal, shortLength: false);
            }
            if (!idr) throw new InvalidDataException("Missing H.264 4:4:4 IDR");
            int length = (int)input.Position - start - 11;
            WriteTagEnd(length);
            var header = input.GetBuffer().AsSpan(start + 1, 3);
            header[0] = (byte)(length >> 16);
            header[1] = (byte)(length >> 8);
            header[2] = (byte)length;
            return true;
        }

        static bool ReadNal(scoped ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> nal)
        {
            ReadOnlySpan<byte> prefix = [0, 0, 1];
            int start = data.IndexOf(prefix);
            if (start < 0) { nal = default; return false; }
            data = data[(start + prefix.Length)..];
            int next = data.IndexOf(prefix);
            nal = next < 0 ? data : data[..next];
            while (!nal.IsEmpty && nal[^1] == 0) nal = nal[..^1];
            if (nal.IsEmpty) throw new InvalidDataException("Empty H.264 NAL unit");
            return true;
        }

        void WriteTagHeader(int length, byte packetType)
        {
            input.Write([9, (byte)(length >> 16), (byte)(length >> 8), (byte)length,
                (byte)(timestamp >> 16), (byte)(timestamp >> 8), (byte)timestamp, (byte)(timestamp >> 24),
                0, 0, 0, 0x17, packetType, 0, 0, 0]);
        }

        void WriteTagEnd(int length) => WriteLength(length + 11, shortLength: false);

        void WriteNal(ReadOnlySpan<byte> nal, bool shortLength)
        {
            WriteLength(nal.Length, shortLength);
            input.Write(nal);
        }

        void WriteLength(int length, bool shortLength)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, length);
            input.Write(shortLength ? bytes[2..] : bytes);
        }

        async Task ReadFrameAsync(Process worker, byte[] pixels, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = deadline.Token;
            using var kill = ct.Register(() => Stop(worker));
            var sending = worker.StandardInput.BaseStream.WriteAsync(input.GetBuffer().AsMemory(0, (int)input.Length), ct).AsTask();
            try
            {
                string? line;
                bool dimensionsConfirmed = timestamp != 0;
                while ((line = await worker.StandardError.ReadLineAsync(ct).ConfigureAwait(false)) is not null && line.StartsWith('#'))
                {
                    if (line == FormattableString.Invariant($"#dimensions 0: {width}x{height}"))
                        dimensionsConfirmed = true;
                }
                string[]? fields = line?.Split(',');
                if (!dimensionsConfirmed || fields is not { Length: >= 6 } ||
                    !int.TryParse(fields[2], CultureInfo.InvariantCulture, out int pts) || pts != timestamp ||
                    !int.TryParse(fields[4], CultureInfo.InvariantCulture, out int size) || size != pixels.Length)
                    throw new InvalidDataException("Unexpected FFmpeg decoded frame");
                await worker.StandardOutput.BaseStream.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
                await sending.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Stop(worker);
                try { await sending.ConfigureAwait(false); }
                catch (Exception sendError) when (sendError is IOException or OperationCanceledException) { }
                cancellation.ThrowIfCancellationRequested();
                if (ct.IsCancellationRequested) throw new IOException("FFmpeg decode timed out", error);
                throw;
            }
        }

        static void Stop(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        internal void Reset()
        {
            timestamp = 0;
            if (process is null) return;
            Stop(process);
            process.Dispose();
            process = null;
        }

        public void Dispose()
        {
            Reset();
            input.Dispose();
        }
    }
}
