using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Media;

/// <summary>
/// Hardware-accelerated HEVC 4:4:4 (Range Extensions / RExt) codec supporting NVIDIA NVENC
/// and Intel QSV, using in-process libavcodec when shared libraries are available or falling
/// back to the bundled FFmpeg executable.
/// </summary>
public sealed class Hevc444Codec
{
    public const int DefaultMaxBitrate = 30_000_000;
    private readonly string? _executable;

    public string HardwareEncoderName { get; }
    public bool IsInProcess { get; }
    public string BackendName => IsInProcess
        ? $"{HardwareEncoderName} 4:4:4 (in-process)"
        : $"{HardwareEncoderName} 4:4:4 (FFmpeg)";

    private Hevc444Codec(string? executable, string hardwareEncoderName, bool inProcess)
    {
        _executable = executable;
        HardwareEncoderName = hardwareEncoderName;
        IsInProcess = inProcess;
    }

    public static int ClampMaxBitrate(int requestedBitrate) =>
        requestedBitrate <= 0 ? DefaultMaxBitrate : Math.Clamp(requestedBitrate, 4_000_000, 85_000_000);

    public static Hevc444Codec? Probe(bool decodeOnly, CancellationToken cancellation,
        ChromaBackendPreference backend = ChromaBackendPreference.InProcess)
    {
        if (decodeOnly)
        {
            if (backend == ChromaBackendPreference.InProcess && AvCodecNative.HasDecoder("hevc"))
                return new Hevc444Codec(null, "hevc_rext", inProcess: true);
            string? ffmpeg = ResolveFfmpegPath();
            return ffmpeg is null ? null : new Hevc444Codec(ffmpeg, "hevc_rext", inProcess: false);
        }

        string[] hwEncoders = ["hevc_nvenc", "hevc_qsv"];

        if (backend == ChromaBackendPreference.InProcess)
        {
            foreach (string name in hwEncoders)
            {
                if (!AvCodecNative.HasEncoder(name)) continue;
                var candidate = new Hevc444Codec(null, name, inProcess: true);
                if (VerifyEncode(candidate, cancellation)) return candidate;
            }
        }

        string? exe = ResolveFfmpegPath();
        if (exe is null) return null;
        foreach (string name in hwEncoders)
        {
            var candidate = new Hevc444Codec(exe, name, inProcess: false);
            if (VerifyEncode(candidate, cancellation)) return candidate;
        }
        return null;
    }

    private static string? ResolveFfmpegPath()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        string? path = File.Exists(bundled) ? bundled : Environment.GetEnvironmentVariable(H264444Codec.PathVariable);
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    private static bool VerifyEncode(Hevc444Codec codec, CancellationToken cancellation)
    {
        try
        {
            byte[] probe = new byte[128 * 128 * 4];
            for (int i = 0; i < probe.Length; i += 4)
            {
                probe[i + (i / 4 % 2 == 0 ? 0 : 2)] = 255;
                probe[i + 3] = 255;
            }
            using var encoder = codec.CreateEncoder();
            var (encoded, key) = encoder.EncodeAccessUnit(probe, 128, 128, forceKeyFrame: true, cancellation);
            return encoded.Length > 16 && key;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Encoder CreateEncoder(int targetBitrate = DefaultMaxBitrate, int fps = 60)
        => new(_executable, HardwareEncoderName, IsInProcess, ClampMaxBitrate(targetBitrate), Math.Clamp(fps, 5, 144));

    public Decoder CreateDecoder() => new(_executable, IsInProcess);

    public sealed class Encoder : IDisposable
    {
        private readonly string? _executable;
        private readonly string _hwEncoder;
        private readonly bool _inProcess;
        private readonly int _maxBitrate;
        private readonly int _fps;
        private AvCodecNative.InProcessEncoder? _native;
        private Process? _process;
        private byte[]? _packedPixels;
        private int _width, _height;

        internal Encoder(string? executable, string hwEncoder, bool inProcess, int maxBitrate, int fps)
        {
            _executable = executable;
            _hwEncoder = hwEncoder;
            _inProcess = inProcess;
            _maxBitrate = maxBitrate;
            _fps = fps;
        }

        public bool IsInProcess => _inProcess;
        public string BackendName => _inProcess ? $"{_hwEncoder} 4:4:4 (in-process)" : $"{_hwEncoder} 4:4:4 (FFmpeg)";
        public int MaxBitrate => _maxBitrate;
        public int GopFrames => Math.Max(15, _fps);

        public (byte[] Data, bool KeyFrame) EncodeAccessUnit(byte[] bgra, int frameWidth, int frameHeight,
            bool forceKeyFrame, CancellationToken cancellation)
        {
            if ((frameWidth & 1) != 0 || (frameHeight & 1) != 0 || bgra.Length != frameWidth * frameHeight * 4)
                throw new InvalidDataException("Invalid BGRA geometry for HEVC 4:4:4");
            cancellation.ThrowIfCancellationRequested();

            bool resized = _width != frameWidth || _height != frameHeight;
            if (_inProcess)
            {
                if (_native is null || resized)
                {
                    _native?.Dispose();
                    var opts = _hwEncoder == "hevc_nvenc"
                        ? new Dictionary<string, string>
                        {
                            ["preset"] = "p4",
                            ["tune"] = "ull",
                            ["profile"] = "rext",
                            ["rc"] = "vbr",
                            ["cq"] = "20",
                            ["zerolatency"] = "1"
                        }
                        : new Dictionary<string, string>
                        {
                            ["profile"] = "rext",
                            ["global_quality"] = "22",
                            ["low_power"] = "1"
                        };
                    int[] pixFmts = _hwEncoder == "hevc_nvenc"
                        ? [AvCodecNative.AvPixFmtYuv444P, AvCodecNative.AvPixFmtGbrp]
                        : [AvCodecNative.AvPixFmtBgra, AvCodecNative.AvPixFmtYuv444P];
                    foreach (int pixFmt in pixFmts)
                    {
                        _native = AvCodecNative.InProcessEncoder.TryCreate(
                            _hwEncoder, pixFmt, frameWidth, frameHeight,
                            _fps, GopFrames, _maxBitrate, 2, opts);
                        if (_native is not null) break;
                    }
                    if (_native is null)
                        throw new IOException($"In-process {_hwEncoder} 4:4:4 encoder unavailable");
                    _width = frameWidth;
                    _height = frameHeight;
                }
                return _native.EncodeBgra(bgra, forceKeyFrame);
            }

            if (_process is null || resized || forceKeyFrame)
            {
                StopWorker();
                _packedPixels = null;
                _process = StartProcess(frameWidth, frameHeight);
                _width = frameWidth;
                _height = frameHeight;
            }

            try
            {
                _packedPixels ??= GC.AllocateUninitializedArray<byte>(bgra.Length / 4 * 3);
                PackBgr(bgra, _packedPixels);
                byte[] data = EncodeProcessAsync(_process!, _packedPixels, cancellation).GetAwaiter().GetResult();
                bool key = HasHevcKeyFrame(data);
                return (data, key);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private Process StartProcess(int frameWidth, int frameHeight)
        {
            var info = new ProcessStartInfo
            {
                FileName = _executable!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            string maxRate = _maxBitrate.ToString(CultureInfo.InvariantCulture);
            string bufSize = Math.Max(2_000_000, _maxBitrate / 4).ToString(CultureInfo.InvariantCulture);
            string[] hwOpts = _hwEncoder == "hevc_nvenc"
                ? ["-c:v", "hevc_nvenc", "-pix_fmt", "yuv444p", "-profile:v", "rext", "-preset", "p4", "-tune", "ull", "-rc", "vbr", "-cq", "20", "-bf", "0", "-g", GopFrames.ToString(CultureInfo.InvariantCulture), "-maxrate", maxRate, "-bufsize", bufSize]
                : ["-c:v", "hevc_qsv", "-pix_fmt", "yuv444p", "-profile:v", "rext", "-global_quality", "22", "-bf", "0", "-g", GopFrames.ToString(CultureInfo.InvariantCulture), "-maxrate", maxRate, "-bufsize", bufSize];

            string[] args = ["-hide_banner", "-loglevel", "quiet", "-nostdin",
                "-f", "rawvideo", "-pixel_format", "bgr24", "-video_size", FormattableString.Invariant($"{frameWidth}x{frameHeight}"),
                "-framerate", _fps.ToString(CultureInfo.InvariantCulture), "-probesize", "32", "-analyzeduration", "1",
                "-i", "pipe:0", "-map", "0:v", ..hwOpts,
                "-f", "tee", "[f=framecrc:flush_packets=1:onfail=abort]pipe:2|[f=hevc:flush_packets=1:onfail=abort]pipe:1"];
            foreach (string arg in args) info.ArgumentList.Add(arg);
            return Process.Start(info) ?? throw new IOException("FFmpeg HEVC 4:4:4 worker failed to start");
        }

        private static async Task<byte[]> EncodeProcessAsync(Process worker, byte[] bgr, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var ct = deadline.Token;
            using var kill = ct.Register(() => KillWorker(worker));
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
                    throw new InvalidDataException("Invalid FFmpeg HEVC 4:4:4 packet size");
                var output = new byte[size];
                await worker.StandardOutput.BaseStream.ReadExactlyAsync(output, ct).ConfigureAwait(false);
                await sending.ConfigureAwait(false);
                return output;
            }
            catch
            {
                KillWorker(worker);
                try { await sending.ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
                throw;
            }
        }

        private static bool HasHevcKeyFrame(byte[] annexB)
        {
            for (int i = 0; i + 4 < annexB.Length; i++)
            {
                int startLen = annexB[i] == 0 && annexB[i + 1] == 0
                    ? (annexB[i + 2] == 1 ? 3 : (annexB[i + 2] == 0 && annexB[i + 3] == 1 ? 4 : 0))
                    : 0;
                if (startLen == 0) continue;
                int nalIdx = i + startLen;
                if (nalIdx >= annexB.Length) break;
                int nalType = (annexB[nalIdx] >> 1) & 0x3F;
                if (nalType is 19 or 20 or 21 or 32) return true; // IDR_W_RADL, IDR_N_LP, CRA, VPS
                i = nalIdx;
            }
            return false;
        }

        private static void PackBgr(byte[] bgra, byte[] bgr)
        {
            int dst = 0;
            for (int src = 0; src < bgra.Length; src += 4)
            {
                bgr[dst++] = bgra[src];
                bgr[dst++] = bgra[src + 1];
                bgr[dst++] = bgra[src + 2];
            }
        }

        private void StopWorker()
        {
            if (_process is null) return;
            KillWorker(_process);
            _process.Dispose();
            _process = null;
        }

        private static void KillWorker(Process p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }

        public void Dispose()
        {
            _packedPixels = null;
            _native?.Dispose();
            _native = null;
            StopWorker();
        }
    }

    public sealed class Decoder : IDisposable
    {
        private readonly string? _executable;
        private readonly bool _inProcess;
        private AvCodecNative.InProcessDecoder? _native;
        private Process? _process;
        private NamedPipeServerStream? _pixelPipe;
        private int _width, _height;

        internal Decoder(string? executable, bool inProcess)
        {
            _executable = executable;
            _inProcess = inProcess;
        }

        public void DecodeInto(byte[] data, int frameWidth, int frameHeight, byte[] pixels, CancellationToken cancellation, bool keyFrame = true)
        {
            if (pixels.Length != frameWidth * frameHeight * 4)
                throw new ArgumentException("Unexpected BGRA buffer size", nameof(pixels));
            cancellation.ThrowIfCancellationRequested();

            if (_width != frameWidth || _height != frameHeight)
            {
                Reset();
                _width = frameWidth;
                _height = frameHeight;
            }

            if (_inProcess)
            {
                _native ??= AvCodecNative.InProcessDecoder.TryCreate("hevc", 4)
                    ?? throw new IOException("In-process HEVC 4:4:4 decoder unavailable");
                _native.DecodeIntoBgra(data, frameWidth, frameHeight, pixels);
                return;
            }

            if (_process is null) StartSubprocess(frameWidth, frameHeight, cancellation);
            try
            {
                _process!.StandardInput.BaseStream.Write(data);
                _process.StandardInput.BaseStream.Flush();
                _pixelPipe!.ReadExactly(pixels);
            }
            catch
            {
                Reset();
                throw;
            }
        }

        private void StartSubprocess(int width, int height, CancellationToken cancellation)
        {
            string pipeName = "RelaxDesk.Hevc444." + Guid.NewGuid().ToString("N");
            _pixelPipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 256 * 1024, 0);
            var info = new ProcessStartInfo
            {
                FileName = _executable!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = true
            };
            string[] args = ["-hide_banner", "-loglevel", "quiet",
                "-fflags", "+nobuffer", "-flags", "low_delay",
                "-f", "hevc", "-i", "pipe:0",
                "-pix_fmt", "bgra", "-s", FormattableString.Invariant($"{width}x{height}"),
                "-f", "rawvideo", "-flush_packets", "1", $@"\\.\pipe\{pipeName}"];
            foreach (string arg in args) info.ArgumentList.Add(arg);
            _process = Process.Start(info) ?? throw new IOException("FFmpeg HEVC 4:4:4 decoder failed to start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            _pixelPipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
        }

        internal void Reset()
        {
            _native?.Reset();
            _pixelPipe?.Dispose();
            _pixelPipe = null;
            if (_process is not null)
            {
                try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                _process.Dispose();
                _process = null;
            }
        }

        public void Dispose()
        {
            _native?.Dispose();
            _native = null;
            Reset();
        }
    }
}
