using System.Text.Json;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Connection;

public enum VideoCodecPreference { Auto, Hevc, H264, Av1 }

public enum VideoDecodeMode { Auto, HardwarePreferred, Software }

public enum WindowsShortcutMode { FullScreenOnly, Local, Remote }

public sealed record ViewerLoginName(string Endpoint, string UserName);

// Local preferences and login names only; never passwords or Host grants.
public sealed record ViewerPreferences
{
    public static ViewerPreferences OfficeDefaults => VideoExperiencePresets.Apply(new(), VideoExperiencePreset.Office);
    public int Format { get; init; } = 2;
    public bool FullScreen { get; init; } = true;
    public WindowsShortcutMode WindowsShortcuts { get; init; }
    public bool Gpu { get; init; } = true;
    public bool VerticalSync { get; init; }
    public VideoScalingFilter ScalingFilter { get; init; }
    public VideoDecodeMode DecodeMode { get; init; }
    public VideoEncoderPreference EncoderPreference { get; init; }
    public int VideoGopSeconds { get; init; } = VideoProfile.MaximumGopSeconds;
    public bool QsvIntraRefresh { get; init; } = true;
    public bool NetworkRecommendations { get; init; } = true;
    public VideoRateControlPreference VideoRateControl { get; init; }
    public int VideoQualityQp { get; init; }
    public VideoExperiencePreset ExperiencePreset { get; init; }
    public bool RememberConnections { get; init; } = true;
    public int Network { get; init; }
    public int FileRate { get; init; }
    public int ClipboardFileLimit { get; init; } = ClipboardFiles.DefaultMaximumEntries;
    public int Zoom { get; init; } = 100;
    public int FramesPerSecond { get; init; } = 30;
    public int Bitrate { get; init; } = 8_000_000;
    public int? VideoMaximumHeight { get; init; }
    public bool AutomaticVideoQuality { get; init; }
    public AutomaticQualityPreference AutomaticQualityPreference { get; init; }
    public bool AutomaticResolutionReduction { get; init; } = true;
    public bool AdaptiveVideoReorder { get; init; } = true;
    public int PredictionParityBudgetPercent { get; init; } = 6;
    public SystemAudioQuality AudioQuality { get; init; }
    public VideoCodecPreference CodecPreference { get; init; }
    public bool RgbLossless { get; init; }
    public bool H264444 { get; init; }
    public bool Hevc444 { get; init; }
    public bool HybridTextRefinement { get; init; } = true;
    public ChromaBackendPreference ChromaBackend { get; init; } = ChromaBackendPreference.InProcess;
    public AutoCodecPriority AutoCodecPriority { get; init; } = AutoCodecPriority.Av1HevcH264;
    public string? MicrophoneDeviceId { get; init; }
    public double MicrophoneGain { get; init; } = 1;
    public bool MicrophoneMuted { get; init; }
    public ViewerLoginName[] LoginNames { get; init; } = [];

    public void Validate()
    {
        if (!Enum.IsDefined(CodecPreference) || !Enum.IsDefined(ChromaBackend) || !Enum.IsDefined(AutoCodecPriority) || Format != 2 || Network is < 0 or > 2 || FileRate is < 0 or > 7 ||
            PredictionParityBudgetPercent is not (0 or 3 or 6) ||
            ClipboardFileLimit is < ClipboardFiles.DefaultMaximumEntries or > ClipboardFiles.MaximumEntries || !Enum.IsDefined(AudioQuality) ||
            !Enum.IsDefined(AutomaticQualityPreference) || !Enum.IsDefined(WindowsShortcuts) || !Enum.IsDefined(ScalingFilter) || !Enum.IsDefined(DecodeMode) || !new VideoProfile(EncoderPreference, VideoGopSeconds, VideoRateControl, VideoQualityQp, AutoCodecPriority).IsValid || !Enum.IsDefined(ExperiencePreset) || !new ViewportOptions(Zoom).Valid)
            throw new InvalidDataException("Invalid Viewer preferences");
        VideoSettingsProtocol.Validate(new(FramesPerSecond, Bitrate, 1, VideoMaximumHeight));
        if (!double.IsFinite(MicrophoneGain) || MicrophoneGain is < 0 or > 1 ||
            MicrophoneDeviceId is { } device && (string.IsNullOrWhiteSpace(device) || device.Length > 512 || device.Any(char.IsControl)))
            throw new InvalidDataException("Invalid Viewer microphone preferences");
        if (LoginNames is null || LoginNames.Length > 20 || LoginNames.Any(entry => entry is null ||
            !ConnectionHistory.IsCanonicalEndpoint(entry.Endpoint) || !PasswordVerifier.ValidUserName(entry.UserName)) ||
            LoginNames.Select(entry => entry.Endpoint).Distinct(StringComparer.Ordinal).Count() != LoginNames.Length)
            throw new InvalidDataException("Invalid remembered login names");
    }
}

public sealed class ViewerPreferencesStore(string file)
{
    private readonly string _path = Path.GetFullPath(file);

    private void Guard()
    {
        for (string? current = _path; current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Preferences path is redirected"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    public ViewerPreferences Load()
    {
        Guard();
        if (!File.Exists(_path)) return ViewerPreferences.OfficeDefaults;
        using var input = File.OpenRead(_path);
        if (input.Length > 16_384) throw new InvalidDataException("Preferences file too large");
        var result = JsonSerializer.Deserialize<ViewerPreferences>(input) ?? throw new InvalidDataException("Missing preferences");
        // Format 2 removed optional resource requests; retain fields common to both formats.
        if (result.Format == 1) result = result with { Format = 2 };
        result.Validate();
        return result;
    }
    public void Save(ViewerPreferences value)
    {
        value.Validate(); Guard();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!); Guard();
        string temporary = Path.Combine(Path.GetDirectoryName(_path)!, "viewer-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value));
            Guard(); File.Move(temporary, _path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
