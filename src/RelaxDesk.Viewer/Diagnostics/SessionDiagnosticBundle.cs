using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RelaxDesk.Core;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Viewer.Diagnostics;

internal sealed record SessionDiagnosticSample(PipelineSnapshot Pipeline, long Received, long GpuFrames,
    long CpuFrames, long ReadbackBytes, int Width, int Height, SessionPaths? Paths, VideoQueueStatistics? HostQueue,
    VideoNetworkStatistics? Network = null, double? ControlRttMilliseconds = null, PresentedVideoDiagnostic? PresentedVideo = null,
    int KeyframeRequests = 0, VideoPixelSize? PresentationSize = null);

internal sealed record VideoPixelSize(int Width, int Height);

internal sealed record PresentedVideoDiagnostic(long Sequence, int Generation, MediaCodec Codec, int Width, int Height,
    bool HardwareEncoded, bool? HardwareDecoded, bool Gpu, EncoderFallbackReason RuntimeFallback, PresentedEncoderDiagnostic? Encoder,
    VideoPixelSize? CaptureSize = null)
{
    internal static PresentedVideoDiagnostic From(RelaxDesk.Windows.Diagnostics.PresentedVideoPath.Snapshot snapshot)
    {
        var (frame, status) = snapshot;
        var encoder = status is { } info
            ? new PresentedEncoderDiagnostic(info.FrameRateLimit, info.TargetBitrate, info.RateMode, info.GopFrames,
                info.QualityQp, info.Fallback, info.Policy, info.RateControlAdjusted, info.GopAdjusted,
                info.QualityBudgetExceeded, info.SoftwarePacingLimited, info.BitratePacingLimited)
            : null;
        return new(frame.Sequence, frame.Generation, frame.Codec, frame.Width, frame.Height, frame.Hardware,
            frame.Codec == MediaCodec.H264444 ? false : frame.HardwareDecoded, frame.Gpu, frame.RuntimeFallback, encoder,
            status is { CaptureWidth: > 0, CaptureHeight: > 0 } source
                ? new(source.CaptureWidth, source.CaptureHeight) : null);
    }
}

// Encoder names come from the remote endpoint. Share the reported settings without copying remote text.
internal sealed record PresentedEncoderDiagnostic(int FrameRateLimit, int? TargetBitrate, EncoderRateMode RateMode,
    int? GopFrames, int? QualityQp, EncoderFallbackReason Fallback, EncoderPolicyApplied Policy, bool RateControlAdjusted,
    bool GopAdjusted, bool QualityBudgetExceeded, bool SoftwarePacingLimited, bool BitratePacingLimited);

internal static partial class SessionDiagnosticBundle
{
    private const int LogTailBytes = 128 * 1024;
    private const int MaxEvents = 128;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<SessionPath>(), new JsonStringEnumConverter<MediaCodec>(),
            new JsonStringEnumConverter<EncoderFallbackReason>(), new JsonStringEnumConverter<EncoderRateMode>(),
            new JsonStringEnumConverter<EncoderPolicyApplied>()
        }
    };

    private static readonly HashSet<string> ShareableEvents = new(StringComparer.Ordinal)
    {
        "connect-start", "connection-error", "first-frame", "first-frame-failure", "pipeline-failure",
        "pipeline-failure-signaled", "media-decode-render-end", "control-write-end", "control-read-end",
        "adaptive_path", "channel_traffic", "gpu-recovery", "gpu-occluded", "reconnect-wait",
        "statistics-unavailable", "microphone-disabled", "audio-attach-disabled",
        "Connecting", "Connected", "Retrying", "Failed", "Cancelled", "Finished"
    };

    [GeneratedRegex(@"^logger_dropped=\d+ logger_file_failures=\d+ \S+ correlation_id=([0-9a-fA-F]{32}) operation=([a-zA-Z0-9_-]+)(?:[^\r\n]*) hresult=0x([0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex EventPattern();

    public static void Write(string destination, SessionDiagnosticSample sample, string activityId, string logPath,
        Func<string> readCodecCapabilities)
    {
        string path = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                Add(zip, "system.json", new
                {
                    version = BuildIdentity.Version,
                    osVersion = Environment.OSVersion.Version.ToString(),
                    osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                    processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    logicalProcessors = Environment.ProcessorCount
                });
                Add(zip, "session.json", sample);
                Add(zip, "viewer-events.json", ReadEvents(logPath, activityId));
                Add(zip, "codec-capabilities.json", ReadCodecs(readCodecCapabilities));
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void Add<T>(ZipArchive zip, string name, T value)
    {
        using var output = zip.CreateEntry(name).Open();
        JsonSerializer.Serialize(output, value, JsonOptions);
    }

    private static object ReadCodecs(Func<string> readCodecCapabilities)
    {
        try
        {
            var json = readCodecCapabilities();
            if (json.Length > 64 * 1024) return new { status = "unavailable" };
            using var document = JsonDocument.Parse(json);
            return new { status = "available", capabilities = document.RootElement.Clone() };
        }
        catch (Exception error) when (error is ExternalException or BadImageFormatException or DllNotFoundException or
            EntryPointNotFoundException or JsonException)
        {
            return new { status = "unavailable", hresult = error.HResult };
        }
    }

    private static object ReadEvents(string logPath, string activityId)
    {
        var records = new Queue<object>();
        try
        {
            for (string? current = Path.GetFullPath(logPath); current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return new { status = "unavailable", records };
            using var input = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long offset = Math.Max(0, input.Length - LogTailBytes);
            input.Position = offset;
            byte[] tail = new byte[LogTailBytes];
            int count = input.ReadAtLeast(tail, tail.Length, throwOnEndOfStream: false);
            using var lines = new StringReader(Encoding.UTF8.GetString(tail, 0, count));
            if (offset > 0) _ = lines.ReadLine();
            while (lines.ReadLine() is { } line)
            {
                if (line.Length > 2500) continue;
                var match = EventPattern().Match(line);
                if (!match.Success || !match.Groups[1].Value.Equals(activityId, StringComparison.OrdinalIgnoreCase) ||
                    !ShareableEvents.Contains(match.Groups[2].Value)) continue;
                if (records.Count == MaxEvents) records.Dequeue();
                records.Enqueue(new { eventName = match.Groups[2].Value, hresult = "0x" + match.Groups[3].Value });
            }
            return new { status = "available", records };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new { status = "unavailable", records };
        }
    }
}
