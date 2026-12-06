using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// Optional independently installed FFmpeg executable. All frames and probes use bounded pipes.
public sealed class H264444Codec
{


    public const string PathVariable = "RELAXDESK_FFMPEG_444";
    readonly string executable;

    H264444Codec(string executable) => this.executable = executable;

    public static H264444Codec? Probe(bool decode, CancellationToken cancellation)
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        string? path = File.Exists(bundled) ? bundled : Environment.GetEnvironmentVariable(PathVariable);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        var codec = new H264444Codec(path);
        try
        {
            byte[] probe = new byte[32 * 32 * 4];
            for (int i = 0; i < probe.Length; i += 4)
            {
                probe[i + (i / 4 % 2 == 0 ? 0 : 2)] = 255;
                probe[i + 3] = 255;
            }
            byte[] encoded = codec.Encode(probe, 32, 32, cancellation);
            if (decode)
            {
                byte[] decoded = codec.Decode(encoded, 32, 32, cancellation);
                if (decoded[0] < 220 || decoded[2] > 35 || decoded[4] > 35 || decoded[6] < 220) return null;
            }
            return codec;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public byte[] Encode(byte[] bgra, int width, int height, CancellationToken cancellation)
    {
        int size = PixelBytes(width, height);
        if (bgra.Length != size) throw new InvalidDataException("Invalid BGRA length");
        var bytes = Run(["-f", "rawvideo", "-pixel_format", "bgra", "-video_size",
            FormattableString.Invariant($"{width}x{height}"), "-i", "pipe:0", "-frames:v", "1",
            "-c:v", "libx264rgb", "-threads", "2", "-pix_fmt", "bgr24", "-profile:v", "high444",
            "-preset", "ultrafast", "-tune", "zerolatency", "-crf", "16", "-g", "1", "-f", "h264", "pipe:1"],
            bgra, MediaProtocol.PayloadLimit, cancellation);
        if (!Has444Sps(bytes)) throw new InvalidDataException("Encoder did not produce H.264 chroma_format_idc 3");
        return bytes;
    }

    public byte[] Decode(byte[] data, int width, int height, CancellationToken cancellation)
    {
        byte[] pixels = new byte[PixelBytes(width, height)];
        DecodeInto(data, width, height, pixels, cancellation);
        return pixels;
    }

    internal void DecodeInto(byte[] data, int width, int height, byte[] pixels, CancellationToken cancellation)
    {
        int size = PixelBytes(width, height);
        if (pixels.Length != size) throw new ArgumentException("Unexpected BGRA buffer size", nameof(pixels));
        if (!Has444Sps(data)) throw new InvalidDataException("Missing H.264 4:4:4 SPS");
        _ = RunAsync(["-threads", "2", "-max_pixels", "8294400",
            "-f", "h264", "-i", "pipe:0", "-frames:v", "1", "-threads", "2", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"],
            data, size, cancellation, pixels).GetAwaiter().GetResult();
    }

    static int PixelBytes(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 8_294_400)
            throw new InvalidDataException("Invalid H.264 4:4:4 geometry");
        return width * height * 4;
    }

    static bool Has444Sps(ReadOnlySpan<byte> data)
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

    static int ReadUnsigned(ReadOnlySpan<byte> bytes, ref int position)
    {
        int zeros = 0;
        while (position < bytes.Length * 8 && (bytes[position / 8] & (128 >> (position++ % 8))) == 0) zeros++;
        if (zeros > 5 || position + zeros > bytes.Length * 8) return -1;
        int value = 1;
        for (int i = 0; i < zeros; i++)
            value = (value << 1) | ((bytes[position / 8] >> (7 - position++ % 8)) & 1);
        return value - 1;
    }

    byte[] Run(string[] arguments, byte[] input, int limit, CancellationToken cancellation) =>
        RunAsync(arguments, input, limit, cancellation).GetAwaiter().GetResult();

    async Task<byte[]> RunAsync(string[] arguments, byte[] input, int limit, CancellationToken cancellation, byte[]? destination = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-filter_threads", "2", "-protocol_whitelist", "pipe" })
            info.ArgumentList.Add(argument);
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
            byte[] output;
            bool shortFrame = false;
            if (destination is not null)
            {
                int read = await stdout.ReadAtLeastAsync(destination, destination.Length, false, ct).ConfigureAwait(false);
                shortFrame = read != destination.Length;
                if (!shortFrame && await stdout.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("FFmpeg output exceeds media bounds");
                output = destination;
            }
            else
            {
                using var result = new MemoryStream();
                var buffer = new byte[65536];
                int size;
                while ((size = await stdout.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (result.Length + size > limit) throw new InvalidDataException("FFmpeg output exceeds media bounds");
                    result.Write(buffer, 0, size);
                }
                output = result.ToArray();
            }
            await sending.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("FFmpeg rejected this frame");
            if (shortFrame) throw new InvalidDataException("Unexpected H.264 4:4:4 frame size");
            return output;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("FFmpeg timed out");
        }
        finally { await deadline.CancelAsync().ConfigureAwait(false); }
    }
}
