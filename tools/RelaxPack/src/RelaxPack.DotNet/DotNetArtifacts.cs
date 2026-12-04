using System.Reflection.PortableExecutable;
using System.Text.Json;
using RelaxPack.Core;

namespace RelaxPack.DotNet;

public static class DotNetArtifacts
{
    public static RuntimeRequirement[]? InspectRuntimeRequirements(string executable)
    {
        executable = Path.GetFullPath(executable);
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a Windows .exe apphost for runtime inspection.");
        string configPath = Path.ChangeExtension(executable, ".runtimeconfig.json");
        Paths.NoLinks(configPath);
        Paths.NoLinks(executable);
        if (!File.Exists(configPath) || !File.Exists(executable))
            return null;
        using var file = File.OpenRead(configPath);
        if (file.Length > 1024 * 1024)
            throw new InvalidDataException($"Runtime configuration exceeds 1 MiB: {configPath}");
        using var document = JsonDocument.Parse(file);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("runtimeOptions", out var options)
            || options.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Missing runtimeOptions object in {configPath}.");
        if (options.TryGetProperty("includedFrameworks", out _) || !TryReadRollForward(options, "Minor", out string? globalPolicy))
            return null;

        using var appHostFile = File.OpenRead(executable);
        using var image = new PEReader(appHostFile);
        PEHeaders headers;
        try
        {
            headers = image.PEHeaders;
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException($"Invalid Windows apphost: {executable}", error);
        }
        if (headers.PEHeader is null || headers.CorHeader is not null)
            return null;
        string? architecture = headers.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64",
            Machine.I386 => "x86",
            Machine.Arm64 => "arm64",
            _ => null
        };
        if (architecture is null)
            return null;

        JsonElement[] frameworks;
        if (options.TryGetProperty("frameworks", out var plural))
        {
            if (plural.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Invalid frameworks array in {configPath}.");
            frameworks = plural.EnumerateArray().ToArray();
        }
        else if (options.TryGetProperty("framework", out var singular))
            frameworks = [singular];
        else
            return null;

        var requirements = new List<RuntimeRequirement>();
        foreach (var framework in frameworks)
        {
            if (framework.ValueKind != JsonValueKind.Object
                || !framework.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || !framework.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Invalid framework declaration in {configPath}.");
            if (!TryReadRollForward(framework, globalPolicy, out string? policy)
                || name.GetString() is not ("Microsoft.NETCore.App" or "Microsoft.WindowsDesktop.App" or "Microsoft.AspNetCore.App")
                || version.GetString()!.Contains('-'))
                return null;
            requirements.Add(new RuntimeRequirement(name.GetString()!, version.GetString()!, architecture,
                ExactVersion: policy == "Disable", RollForward: policy is "Disable" or "LatestPatch" ? null : policy));
        }
        return requirements.Count == 0 ? null : requirements.Distinct().ToArray();
    }

    private static bool TryReadRollForward(JsonElement options, string? inherited, out string? policy)
    {
        policy = inherited;
        if (options.TryGetProperty("applyPatches", out _) || options.TryGetProperty("rollForwardOnNoCandidateFx", out _))
            return false;
        if (!options.TryGetProperty("rollForward", out var configured))
            return true;
        if (configured.ValueKind != JsonValueKind.String)
            return false;
        policy = RuntimeRequirement.CanonicalPolicy(configured.GetString());
        return policy is not null;
    }

}
