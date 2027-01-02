using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Media;

// Optional independently installed FFmpeg executable. All frames and probes use bounded pipes.
public sealed partial class H264444Codec
{


    public const string PathVariable = "RELAXDESK_FFMPEG_444";
    public const int DefaultMaxBitrate = 35_000_000;
    public const int DefaultCrf = 18;
    private readonly string? _executable;

    public bool IsInProcess { get; }
    public string BackendName => IsInProcess ? "libx264rgb (in-process)" : "libx264rgb (FFmpeg)";

    private H264444Codec(string? executable, bool inProcess)
    {
        _executable = executable;
        IsInProcess = inProcess;
    }

    public static int ClampMaxBitrate(int requestedBitrate) =>
        requestedBitrate <= 0 ? DefaultMaxBitrate : Math.Clamp(requestedBitrate, 4_000_000, 85_000_000);

    public static H264444Codec? Probe(bool decode, CancellationToken cancellation,
        ChromaBackendPreference backend = ChromaBackendPreference.InProcess)
    {
        if (backend == ChromaBackendPreference.InProcess &&
            AvCodecNative.HasEncoder("libx264rgb") && (!decode || AvCodecNative.HasDecoder("h264")))
        {
            var inProcess = new H264444Codec(null, inProcess: true);
            if (VerifyCodec(inProcess, decode, cancellation)) return inProcess;
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        string? path = File.Exists(bundled) ? bundled : Environment.GetEnvironmentVariable(PathVariable);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        var subprocess = new H264444Codec(path, inProcess: false);
        return VerifyCodec(subprocess, decode, cancellation) ? subprocess : null;
    }

    private static bool VerifyCodec(H264444Codec codec, bool decode, CancellationToken cancellation)
    {
        try
        {
            byte[] probe = new byte[32 * 32 * 4];
            for (int i = 0; i < probe.Length; i += 4)
            {
                probe[i + (i / 4 % 2 == 0 ? 0 : 2)] = 255;
                probe[i + 3] = 255;
            }
            using var encoder = codec.CreateEncoder();
            var (encoded, encodedKey) = encoder.EncodeAccessUnit(probe, 32, 32, forceKeyFrame: true, cancellation);
            for (int i = 0; i < probe.Length; i += 4)
                (probe[i], probe[i + 2]) = (probe[i + 2], probe[i]);
            var (next, nextKey) = encoder.EncodeAccessUnit(probe, 32, 32, forceKeyFrame: false, cancellation);
            if (!encodedKey || !nextKey) return false;
            if (decode)
            {
                using var decoder = codec.CreateDecoder();
                var decoded = new byte[probe.Length];
                decoder.DecodeInto(encoded, 32, 32, decoded, cancellation, keyFrame: encodedKey);
                if (decoded[0] < 220 || decoded[2] > 35 || decoded[4] > 35 || decoded[6] < 220) return false;
                decoder.DecodeInto(next, 32, 32, decoded, cancellation, keyFrame: nextKey);
                if (decoded[0] > 35 || decoded[2] < 220 || decoded[4] < 220 || decoded[6] > 35) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Encoder CreateEncoder(bool measureWorkerCpu = false, bool allowSixThreads = false, bool shortGop = false,
        int targetBitrate = DefaultMaxBitrate)
        => new(_executable, IsInProcess, measureWorkerCpu, allowSixThreads, shortGop, ClampMaxBitrate(targetBitrate));

    public sealed class Encoder : IDisposable
    {
        private readonly string? _executable;
        private readonly bool _inProcess;
        private readonly bool _measureWorkerCpu;
        private readonly bool _allowSixThreads;
        private readonly bool _shortGop;
        private readonly int _maxBitrate;
        private AvCodecNative.InProcessEncoder? _native;
        private Process? _process;
        private Task<Process?>? _refreshWorker;
        private CancellationTokenSource? _refreshWorkerStop;
        private byte[]? _packedPixels;
        private int _width;
        private int _height;

        internal Encoder(string? executable, bool inProcess, bool measureWorkerCpu, bool allowSixThreads, bool shortGop, int maxBitrate)
        {
            _executable = executable;
            _inProcess = inProcess;
            _measureWorkerCpu = measureWorkerCpu;
            _allowSixThreads = allowSixThreads;
            _shortGop = shortGop;
            _maxBitrate = maxBitrate;
        }

        public bool IsInProcess => _inProcess;
        public string BackendName => _inProcess ? "libx264rgb (in-process)" : "libx264rgb (FFmpeg)";
        public int MaxBitrate => _maxBitrate;
        public TimeSpan? WorkerCpuTime { get; private set; }
        public int GopFrames => _shortGop ? 15 : 1;
        internal bool UsedWarmWorker { get; private set; }

        internal bool WaitForWarmWorkerForVerification() => _refreshWorker?.GetAwaiter().GetResult() is not null;

        public byte[] Encode(byte[] bgra, int frameWidth, int frameHeight, CancellationToken cancellation)
            => EncodeAccessUnit(bgra, frameWidth, frameHeight, forceKeyFrame: false, cancellation).Data;

        public (byte[] Data, bool KeyFrame) EncodeAccessUnit(byte[] bgra, int frameWidth, int frameHeight,
            bool forceKeyFrame, CancellationToken cancellation)
        {
            if (bgra.Length != PixelBytes(frameWidth, frameHeight))
                throw new InvalidDataException("Invalid BGRA length");
            cancellation.ThrowIfCancellationRequested();
            bool resized = _width != frameWidth || _height != frameHeight;
            UsedWarmWorker = false;

            if (_inProcess)
            {
                if (_native is null || resized)
                {
                    _native?.Dispose();
                    int threads = CodecThreadCount(frameWidth * frameHeight, _allowSixThreads);
                    _native = AvCodecNative.InProcessEncoder.TryCreate(
                        "libx264rgb", AvCodecNative.AvPixFmtBgr24, frameWidth, frameHeight,
                        _shortGop ? 30 : 60, GopFrames, _maxBitrate, threads,
                        new Dictionary<string, string>
                        {
                            ["preset"] = _shortGop ? "veryfast" : "superfast",
                            ["tune"] = "zerolatency",
                            ["crf"] = DefaultCrf.ToString(CultureInfo.InvariantCulture),
                            ["coder"] = "vlc",
                            ["profile"] = "high444"
                        }) ?? throw new IOException("In-process libx264rgb encoder unavailable");
                    _width = frameWidth;
                    _height = frameHeight;
                }
                var unit = _native.EncodeBgra(bgra, forceKeyFrame);
                if (!_shortGop && !unit.KeyFrame)
                    throw new InvalidDataException("Expected an independent H.264 4:4:4 frame");
                return unit;
            }

            bool newStream = _process is null || resized || _shortGop && forceKeyFrame;
            if (newStream)
            {
                if (resized)
                {
                    _packedPixels = null;
                    DiscardRefreshWorker();
                }
                StopWorker();
                if (_refreshWorker is { IsCompletedSuccessfully: true } ready)
                {
                    _process = ready.Result;
                    _refreshWorker = null;
                    _refreshWorkerStop!.Dispose();
                    _refreshWorkerStop = null;
                    if (_process?.HasExited == true) StopWorker();
                    UsedWarmWorker = _process is not null;
                }
                _process ??= Start(frameWidth, frameHeight);
                _width = frameWidth;
                _height = frameHeight;
            }

            try
            {
                _packedPixels ??= GC.AllocateUninitializedArray<byte>(bgra.Length / 4 * 3);
                PackBgr(bgra, _packedPixels);
                byte[] data = EncodeAsync(_process!, _packedPixels, cancellation).GetAwaiter().GetResult();
                int sliceType = FirstSliceType(data);
                bool keyFrame = sliceType == 5;
                if (keyFrame ? !Has444Sps(data) : sliceType != 1 || !_shortGop || newStream)
                    throw new InvalidDataException("Unexpected H.264 4:4:4 access unit from FFmpeg");
                if (_shortGop && _refreshWorker is null && !UsedWarmWorker)
                    PrepareRefreshWorker(frameWidth, frameHeight, _packedPixels.Length, cancellation);
                return (data, keyFrame);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private Process Start(int frameWidth, int frameHeight, bool warmForRefresh = false)
        {
            var info = CreateStartInfo(_executable!, "quiet");
            string gopFrames = GopFrames.ToString(CultureInfo.InvariantCulture);
            string maxRate = _maxBitrate.ToString(CultureInfo.InvariantCulture);
            string bufSize = Math.Max(2_000_000, _maxBitrate / 4).ToString(CultureInfo.InvariantCulture);
            string[] gop = _shortGop
                ? ["-g", gopFrames, "-keyint_min", gopFrames, "-sc_threshold", "0", "-bf", "0", "-maxrate", maxRate, "-bufsize", bufSize]
                : ["-g", gopFrames, "-bf", "0", "-maxrate", maxRate, "-bufsize", bufSize];
            // Frame zero initializes the input and encoder. The first real frame must start a new reference chain.
            string[] refresh = warmForRefresh ? ["-force_key_frames", "expr:eq(n,1)", "-forced-idr", "1"] : [];
            string[] arguments = ["-f", "rawvideo", "-pixel_format", "bgr24", "-video_size",
                FormattableString.Invariant($"{frameWidth}x{frameHeight}"), "-framerate", _shortGop ? "30" : "60",
                "-probesize", "32", "-analyzeduration", "1", "-i", "pipe:0", "-map", "0:v",
                "-c:v", "libx264rgb", "-threads", CodecThreadCount(frameWidth * frameHeight, _allowSixThreads).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "bgr24", "-profile:v", "high444",
                // Use CAVLC for the low-latency decode path, with bounded VBV maxrate to prevent link saturation.
                "-preset", _shortGop ? "veryfast" : "superfast", "-coder", "vlc", "-tune", "zerolatency",
                "-crf", DefaultCrf.ToString(CultureInfo.InvariantCulture), ..gop, ..refresh,
                "-f", "tee", "[f=framecrc:flush_packets=1:onfail=abort]pipe:2|[f=h264:flush_packets=1:onfail=abort]pipe:1"];
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            return Process.Start(info) ?? throw new IOException("FFmpeg did not start");
        }

        private void PrepareRefreshWorker(int frameWidth, int frameHeight, int inputLength, CancellationToken cancellation)
        {
            _refreshWorkerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var stop = _refreshWorkerStop.Token;
            _refreshWorker = Task.Run(async () =>
            {
                Process? worker = null;
                bool warmed = false;
                try
                {
                    stop.ThrowIfCancellationRequested();
                    worker = Start(frameWidth, frameHeight, warmForRefresh: true);
                    await EncodeAsync(worker, new byte[inputLength], stop).ConfigureAwait(false);
                    warmed = true;
                    return worker;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or
                    UnauthorizedAccessException or OperationCanceledException)
                {
                    return null;
                }
                finally
                {
                    if (!warmed && worker is not null)
                    {
                        Stop(worker);
                        worker.Dispose();
                    }
                }
            });
        }

        private void DiscardRefreshWorker()
        {
            if (_refreshWorker is null) return;
            using var stop = _refreshWorkerStop!;
            var pending = _refreshWorker;
            _refreshWorker = null;
            _refreshWorkerStop = null;
            stop.Cancel();
            if (pending.GetAwaiter().GetResult() is { } worker) CloseWorker(worker);
        }

        private static async Task<byte[]> EncodeAsync(Process worker, byte[] bgr, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = deadline.Token;
            using var kill = ct.Register(() => Stop(worker));
            try
            {
                // The tee muxer flushes the packet size before writing the Annex B payload.
                // Read concurrently with input so a full pipe cannot stall the frame.
                var sending = worker.StandardInput.BaseStream.WriteAsync(bgr, ct).AsTask();
                try
                {
                    string? line;
                    do { line = await worker.StandardError.ReadLineAsync(ct).ConfigureAwait(false); }
                    while (line is not null && line.StartsWith('#'));
                    string[]? fields = line?.Split(',');
                    if (fields is not { Length: >= 6 } ||
                        !int.TryParse(fields[4], CultureInfo.InvariantCulture, out int size) ||
                        size <= 0 || size > MediaProtocol.PayloadLimit)
                        throw new InvalidDataException("Invalid FFmpeg encoded packet size");
                    var output = new byte[size];
                    await worker.StandardOutput.BaseStream.ReadExactlyAsync(output, ct).ConfigureAwait(false);
                    await sending.ConfigureAwait(false);
                    return output;
                }
                catch
                {
                    Stop(worker);
                    try { await sending.ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or OperationCanceledException) { }
                    throw;
                }
            }
            catch (Exception error) when (ct.IsCancellationRequested && error is IOException or OperationCanceledException or InvalidDataException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("FFmpeg timed out", error);
            }
        }

        private static void Stop(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }

        internal void TerminateWorkerForVerification() => H264444Codec.TerminateWorkerForVerification(_process);

        public void Dispose()
        {
            _packedPixels = null;
            _native?.Dispose();
            _native = null;
            try { DiscardRefreshWorker(); }
            finally { StopWorker(); }
        }

        private void StopWorker()
        {
            if (_process is null) return;
            CloseWorker(_process);
            _process = null;
        }

        private void CloseWorker(Process worker)
        {
            if (_measureWorkerCpu)
            {
                try { WorkerCpuTime = (WorkerCpuTime ?? TimeSpan.Zero) + worker.TotalProcessorTime; }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
            Stop(worker);
            worker.Dispose();
        }
    }

    private static int FirstSliceType(ReadOnlySpan<byte> data)
    {
        while (ReadNal(ref data, out var nal))
        {
            int type = nal[0] & 31;
            if (type is >= 1 and <= 5) return type;
        }
        return 0;
    }

    private static bool ReadNal(scoped ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> nal)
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

    internal static void PackBgr(ReadOnlySpan<byte> bgra, Span<byte> bgr)
    {
        if (bgra.Length % 4 != 0 || bgr.Length != bgra.Length / 4 * 3)
            throw new ArgumentException("Unexpected packed BGR buffer size", nameof(bgr));
        int source = 0, destination = 0;
        if (Ssse3.IsSupported)
        {
            var shuffle = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 128, 128, 128, 128);
            ref byte input = ref MemoryMarshal.GetReference(bgra);
            ref byte output = ref MemoryMarshal.GetReference(bgr);
            // The next iteration overwrites the four unused bytes from each store.
            while (destination <= bgr.Length - 16)
            {
                var pixels = Vector128.LoadUnsafe(ref input, (nuint)source);
                Ssse3.Shuffle(pixels, shuffle).StoreUnsafe(ref output, (nuint)destination);
                source += 16;
                destination += 12;
            }
        }
        while (source < bgra.Length)
        {
            bgra.Slice(source, 3).CopyTo(bgr[destination..]);
            source += 4;
            destination += 3;
        }
    }

    private static void TerminateWorkerForVerification(Process? worker)
    {
        if (worker is null) throw new InvalidOperationException("No running FFmpeg worker to terminate");
        worker.Kill(entireProcessTree: true);
        if (!worker.WaitForExit(2000))
            throw new TimeoutException("FFmpeg verification worker did not exit");
    }

    public byte[] Decode(byte[] data, int width, int height, CancellationToken cancellation)
    {
        byte[] pixels = new byte[PixelBytes(width, height)];
        using var decoder = CreateDecoder();
        decoder.DecodeInto(data, width, height, pixels, cancellation);
        return pixels;
    }

    private void DecodeSingleFrame(byte[] data, byte[] pixels, CancellationToken cancellation)
    {
        DecodeAsync(["-threads", "2", "-max_pixels", "8294400",
            "-f", "h264", "-i", "pipe:0", "-frames:v", "1", "-threads", "2", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"],
            data, pixels, cancellation).GetAwaiter().GetResult();
    }

    public static bool CanUseSixThreads => Environment.ProcessorCount >= 16;

    internal static int CodecThreadCount(int pixelCount, bool allowSixThreads = false)
    {
        if (pixelCount < 2560 * 1440 || Environment.ProcessorCount < 8) return 2;
        return allowSixThreads && CanUseSixThreads ? 6 : 4;
    }

    private static int PixelBytes(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 8_294_400)
            throw new InvalidDataException("Invalid H.264 4:4:4 geometry");
        return width * height * 4;
    }

    private static bool Has444Sps(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 8; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1 || (data[i + 3] & 31) != 7) continue;
            if (data[i + 4] != 244) return false;
            // The first two Exp-Golomb values after profile/constraints/level are SPS ID and chroma format.
            int bit = 0;
            var fields = data[(i + 7)..Math.Min(i + 10, data.Length)];
            int sequenceId = ReadUnsigned(fields, ref bit);
            return sequenceId is >= 0 and <= 31 && ReadUnsigned(fields, ref bit) == 3;
        }
        return false;
    }

    private static int ReadUnsigned(ReadOnlySpan<byte> bytes, ref int position)
    {
        int zeros = 0;
        while (position < bytes.Length * 8 && (bytes[position / 8] & (128 >> (position++ % 8))) == 0) zeros++;
        if (zeros > 5 || position + zeros > bytes.Length * 8) return -1;
        int value = 1;
        for (int i = 0; i < zeros; i++)
            value = (value << 1) | ((bytes[position / 8] >> (7 - position++ % 8)) & 1);
        return value - 1;
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string logLevel, int filterThreads = 2)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", logLevel, "-nostdin", "-filter_threads",
            filterThreads.ToString(CultureInfo.InvariantCulture), "-protocol_whitelist", "pipe" })
            info.ArgumentList.Add(argument);
        return info;
    }

    private async Task DecodeAsync(string[] arguments, byte[] input, byte[] destination, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var info = CreateStartInfo(_executable!, "error");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("FFmpeg did not start");
        using var kill = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        });
        async Task Send()
        {
            using var stream = process.StandardInput.BaseStream;
            await stream.WriteAsync(input, ct).ConfigureAwait(false);
        }
        try
        {
            var sending = Send();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var stdout = process.StandardOutput.BaseStream;
            int read = await stdout.ReadAtLeastAsync(destination, destination.Length, false, ct).ConfigureAwait(false);
            if (read == destination.Length && await stdout.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("FFmpeg output exceeds media bounds");
            await sending.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("FFmpeg rejected this frame");
            if (read != destination.Length) throw new InvalidDataException("Unexpected H.264 4:4:4 frame size");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("FFmpeg timed out");
        }
        finally { await deadline.CancelAsync().ConfigureAwait(false); }
    }
}
