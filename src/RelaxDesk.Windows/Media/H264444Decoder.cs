using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Media;

public sealed partial class H264444Codec
{
    private const int DecoderPixelPipeBytes = 256 * 1024;

    public Decoder CreateDecoder(int filterThreads = 2, bool packedBgr = true, bool allowSixThreads = false)
        => CreateDecoder(filterThreads, packedBgr, DecoderPixelPipeBytes, allowSixThreads);

    internal Decoder CreateDecoder(int filterThreads, bool packedBgr, int outputPipeBytes, bool allowSixThreads = false)
    {
        if (filterThreads is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(filterThreads));
        return new(this, filterThreads, packedBgr, outputPipeBytes, allowSixThreads);
    }

    public sealed class Decoder : IDisposable
    {
        private const int MaxTagSize = 0xFF_FFFF;
        private readonly H264444Codec _codec;
        private readonly int _filterThreads;
        private readonly bool _packedBgr;
        private readonly int _outputPipeBytes;
        private readonly bool _allowSixThreads;
        private readonly MemoryStream _input = new();
        private AvCodecNative.InProcessDecoder? _native;
        private Process? _process;
        private NamedPipeServerStream? _pixelPipe;
        private int _width, _height, _timestamp;
        internal int WorkerStarts { get; private set; }
        internal bool MeasureStages { get; set; }
        internal (double FrameHeaderMs, double PixelPipeMs, double ExpandMs)? LastStages { get; private set; }

        internal Decoder(H264444Codec codec, int filterThreads, bool packedBgr, int outputPipeBytes, bool allowSixThreads)
        {
            _codec = codec;
            _filterThreads = filterThreads;
            _packedBgr = packedBgr;
            _outputPipeBytes = outputPipeBytes;
            _allowSixThreads = allowSixThreads;
        }

        public void DecodeInto(byte[] data, int frameWidth, int frameHeight, byte[] pixels, CancellationToken cancellation,
            bool keyFrame = true)
        {
            LastStages = null;
            if (pixels.Length != PixelBytes(frameWidth, frameHeight))
                throw new ArgumentException("Unexpected BGRA buffer size", nameof(pixels));
            if (data.Length > MediaProtocol.PayloadLimit || keyFrame && !Has444Sps(data))
                throw new InvalidDataException("Invalid H.264 4:4:4 access unit");
            cancellation.ThrowIfCancellationRequested();
            if (_width != frameWidth || _height != frameHeight || _timestamp > int.MaxValue - 20)
            {
                Reset();
                _width = frameWidth;
                _height = frameHeight;
            }

            if (_codec.IsInProcess)
            {
                _native ??= AvCodecNative.InProcessDecoder.TryCreate("h264", _allowSixThreads ? 6 : 4)
                    ?? throw new IOException("In-process H.264 4:4:4 decoder unavailable");
                _native.DecodeIntoBgra(data, frameWidth, frameHeight, pixels);
                return;
            }

            try
            {
                bool reusedWorker = _process is not null;
                try
                {
                    DecodeFrame(data, pixels, keyFrame, cancellation);
                }
                catch (EndOfStreamException) when (keyFrame && reusedWorker && !cancellation.IsCancellationRequested)
                {
                    Reset();
                    DecodeFrame(data, pixels, keyFrame, cancellation);
                }
            }
            catch
            {
                Reset();
                throw;
            }
        }

        private void DecodeFrame(byte[] data, byte[] pixels, bool keyFrame, CancellationToken cancellation)
        {
            if (_process is null && !keyFrame) throw new IOException("H.264 4:4:4 reference unavailable");
            if (!WriteInput(data, _process is null, keyFrame))
            {
                // FLV uses a 24-bit tag length; the media protocol permits larger access units.
                if (!keyFrame) throw new IOException("H.264 4:4:4 predicted frame exceeds the decoder limit");
                Reset();
                _codec.DecodeSingleFrame(data, pixels, cancellation);
                return;
            }
            if (_process is null)
            {
                _process = Start();
                WorkerStarts++;
            }
            ReadFrameAsync(_process, pixels, cancellation).GetAwaiter().GetResult();
            _timestamp += 20;
        }

        private Process Start()
        {
            var info = CreateStartInfo(_codec._executable!, "quiet", _filterThreads);
            string[] arguments = ["-probesize", "32", "-analyzeduration", "1",
                "-threads", CodecThreadCount(_width * _height, _allowSixThreads).ToString(CultureInfo.InvariantCulture),
                "-thread_type", "slice", "-flags", "+low_delay", "-max_pixels", "8294400",
                "-drop_changed", "1", "-f", "flv", "-i", "pipe:0", "-copyts", "-map", "0:v",
                "-c:v", "rawvideo", "-threads", "1", "-pix_fmt", _packedBgr ? "bgr24" : "bgra", "-fps_mode", "passthrough",
                "-enc_time_base", "1:1000", "-f", "tee",
                "[f=framecrc:flush_packets=1:onfail=abort]pipe:2|[f=rawvideo:flush_packets=1:onfail=abort]pipe:1"];
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            if (_outputPipeBytes == 0)
                return Process.Start(info) ?? throw new IOException("FFmpeg did not start");

            // Connect both ends locally before launching FFmpeg with its stdout handle.
            string name = $"RelaxDesk-444-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, _outputPipeBytes, 0);
            try
            {
                using var writer = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                try { writer.Connect(1000); }
                catch (TimeoutException error) { throw new IOException("FFmpeg pixel pipe connection timed out", error); }
                pipe.WaitForConnection();
                using var output = new SafeFileHandle(writer.SafePipeHandle.DangerousGetHandle(), ownsHandle: false);
                info.RedirectStandardOutput = false;
                info.StandardOutputHandle = output;
                var worker = Process.Start(info) ?? throw new IOException("FFmpeg did not start");
                _pixelPipe = pipe;
                return worker;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        private bool WriteInput(ReadOnlySpan<byte> data, bool first, bool keyFrame)
        {
            _input.SetLength(0);
            if (first)
            {
                // FLV carries one AVC access unit per tag, so FFmpeg need not wait for
                // the next frame or EOF to find the boundary of an Annex B stream.
                _input.Write("FLV\x01\x01\0\0\0\x09\0\0\0\0"u8);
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
                WriteTagHeader(configLength, packetType: 0, keyFrame: true);
                _input.Write([1, sps[1], sps[2], sps[3], 0xFF, 0xE1]);
                WriteNal(sps, shortLength: true);
                _input.WriteByte(1);
                WriteNal(pps, shortLength: true);
                WriteTagEnd(configLength);
            }

            int start = (int)_input.Position;
            WriteTagHeader(0, packetType: 1, keyFrame);
            bool hasSlice = false;
            while (ReadNal(ref data, out var nal))
            {
                int type = nal[0] & 31;
                if (type is >= 1 and <= 5)
                {
                    if (type != (keyFrame ? 5 : 1)) throw new InvalidDataException("Unexpected H.264 4:4:4 slice type");
                    hasSlice = true;
                }
                if (_input.Position - start - 11 + 4 + nal.Length > MaxTagSize) return false;
                WriteNal(nal, shortLength: false);
            }
            if (!hasSlice) throw new InvalidDataException("Missing H.264 4:4:4 slice");
            int length = (int)_input.Position - start - 11;
            WriteTagEnd(length);
            var header = _input.GetBuffer().AsSpan(start + 1, 3);
            header[0] = (byte)(length >> 16);
            header[1] = (byte)(length >> 8);
            header[2] = (byte)length;
            return true;
        }

        private void WriteTagHeader(int length, byte packetType, bool keyFrame)
        {
            _input.Write([9, (byte)(length >> 16), (byte)(length >> 8), (byte)length,
                (byte)(_timestamp >> 16), (byte)(_timestamp >> 8), (byte)_timestamp, (byte)(_timestamp >> 24),
                0, 0, 0, keyFrame ? (byte)0x17 : (byte)0x27, packetType, 0, 0, 0]);
        }

        private void WriteTagEnd(int length) => WriteLength(length + 11, shortLength: false);

        private void WriteNal(ReadOnlySpan<byte> nal, bool shortLength)
        {
            WriteLength(nal.Length, shortLength);
            _input.Write(nal);
        }

        private void WriteLength(int length, bool shortLength)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, length);
            _input.Write(shortLength ? bytes[2..] : bytes);
        }

        private async Task ReadFrameAsync(Process worker, byte[] pixels, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = deadline.Token;
            using var kill = ct.Register(() => Stop(worker));
            long started = MeasureStages ? Stopwatch.GetTimestamp() : 0;
            var sending = worker.StandardInput.BaseStream.WriteAsync(_input.GetBuffer().AsMemory(0, (int)_input.Length), ct).AsTask();
            try
            {
                string? line;
                bool dimensionsConfirmed = _timestamp != 0;
                while ((line = await worker.StandardError.ReadLineAsync(ct).ConfigureAwait(false)) is not null && line.StartsWith('#'))
                {
                    if (line == FormattableString.Invariant($"#dimensions 0: {_width}x{_height}"))
                        dimensionsConfirmed = true;
                }
                if (line is null) throw new EndOfStreamException("FFmpeg decoder closed its frame pipe");
                int outputBytes = _packedBgr ? pixels.Length / 4 * 3 : pixels.Length;
                string[]? fields = line?.Split(',');
                if (!dimensionsConfirmed || fields is not { Length: >= 6 } ||
                    !int.TryParse(fields[2], CultureInfo.InvariantCulture, out int pts) || pts != _timestamp ||
                    !int.TryParse(fields[4], CultureInfo.InvariantCulture, out int size) || size != outputBytes)
                    throw new InvalidDataException("Unexpected FFmpeg decoded frame");
                long headerRead = MeasureStages ? Stopwatch.GetTimestamp() : 0;
                Stream output = _pixelPipe is null ? worker.StandardOutput.BaseStream : _pixelPipe;
                await output.ReadExactlyAsync(pixels.AsMemory(0, outputBytes), ct).ConfigureAwait(false);
                long pixelsRead = MeasureStages ? Stopwatch.GetTimestamp() : 0;
                if (_packedBgr) ExpandBgr(pixels, outputBytes);
                if (MeasureStages)
                    LastStages = (Stopwatch.GetElapsedTime(started, headerRead).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(headerRead, pixelsRead).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(pixelsRead).TotalMilliseconds);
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

        private static void ExpandBgr(byte[] pixels, int source)
        {
            int destination = pixels.Length;
            // Walk backward so the expanded pixels cannot overwrite unconsumed BGR.
            if (Ssse3.IsSupported)
            {
                var shuffle = Vector128.Create((byte)4, 5, 6, 128, 7, 8, 9, 128,
                    10, 11, 12, 128, 13, 14, 15, 128);
                var opaque = Vector128.Create(0xFF000000u).AsByte();
                ref byte buffer = ref MemoryMarshal.GetArrayDataReference(pixels);
                while (source >= 16)
                {
                    var bgr = Vector128.LoadUnsafe(ref buffer, (nuint)(source - 16));
                    destination -= 16;
                    (Ssse3.Shuffle(bgr, shuffle) | opaque).StoreUnsafe(ref buffer, (nuint)destination);
                    source -= 12;
                }
            }
            while (source != 0)
            {
                pixels[--destination] = 255;
                pixels[--destination] = pixels[--source];
                pixels[--destination] = pixels[--source];
                pixels[--destination] = pixels[--source];
            }
        }

        private static void Stop(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        internal void Reset()
        {
            _timestamp = 0;
            _native?.Reset();
            _pixelPipe?.Dispose();
            _pixelPipe = null;
            if (_process is null) return;
            Stop(_process);
            _process.Dispose();
            _process = null;
        }

        internal void TerminateWorkerForVerification() => H264444Codec.TerminateWorkerForVerification(_process);

        public void Dispose()
        {
            _native?.Dispose();
            _native = null;
            Reset();
            _input.Dispose();
        }
    }
}
