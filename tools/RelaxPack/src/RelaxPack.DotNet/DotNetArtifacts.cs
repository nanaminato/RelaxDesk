using System.Reflection.PortableExecutable;
using System.Text.Json;
using RelaxPack.Core;

namespace RelaxPack.DotNet;

public sealed record DotNetArtifactInspection(string DeploymentType, string? Architecture, bool SingleFile,
    RuntimeRequirement[] RuntimeRequirements, string? Diagnostic = null);

public static class DotNetArtifacts
{
    public static RuntimeRequirement[]? InspectRuntimeRequirements(string executable) =>
        File.Exists(executable) && InspectDeployment(executable).RuntimeRequirements is { Length: > 0 } requirements
            ? requirements : null;

    public static DotNetArtifactInspection InspectDeployment(string executable)
    {
        executable = Path.GetFullPath(executable);
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a Windows .exe for deployment inspection.");
        Paths.NoLinks(executable);
        using var appHostFile = File.OpenRead(executable);
        using var image = new PEReader(appHostFile, PEStreamOptions.LeaveOpen);
        try
        {
            var headers = image.PEHeaders;
            if (headers.PEHeader is null)
                throw new InvalidDataException("Expected a Windows executable image.");
            string? architecture = headers.CoffHeader.Machine switch
            {
                Machine.Amd64 => "x64",
                Machine.I386 => "x86",
                Machine.Arm64 => "arm64",
                _ => null
            };
            if (headers.CorHeader is not null)
                return new("managed-executable", architecture, false, [], "UNRECOGNIZED_MANAGED_RUNTIME");

            long bundleOffset = DotNetExecutableMetadata.GetBundleHeaderOffset(image);
            if (bundleOffset != 0)
            {
                using var embedded = JsonDocument.Parse(DotNetExecutableMetadata.ReadBundleRuntimeConfig(appHostFile, bundleOffset));
                return InspectConfiguration(embedded.RootElement, architecture, singleFile: true);
            }

            string configPath = Path.ChangeExtension(executable, ".runtimeconfig.json");
            Paths.NoLinks(configPath);
            if (File.Exists(configPath))
            {
                using var file = File.OpenRead(configPath);
                if (file.Length > 1024 * 1024)
                    throw new InvalidDataException($"Runtime configuration exceeds 1 MiB: {configPath}");
                using var adjacent = JsonDocument.Parse(file);
                return InspectConfiguration(adjacent.RootElement, architecture, singleFile: false);
            }
            return DotNetExecutableMetadata.HasNativeAotHeader(image)
                ? new("native-aot", architecture, false, [])
                : new("unknown", architecture, false, [], "DEPLOYMENT_METADATA_NOT_FOUND");
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException($"Invalid Windows executable: {executable}", error);
        }
    }

    private static DotNetArtifactInspection InspectConfiguration(JsonElement root, string? architecture, bool singleFile)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("runtimeOptions", out var options)
            || options.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing runtimeOptions object in runtime configuration.");
        if (options.TryGetProperty("includedFrameworks", out var bundled))
        {
            if (bundled.ValueKind != JsonValueKind.Array || bundled.GetArrayLength() == 0
                || options.TryGetProperty("framework", out _) || options.TryGetProperty("frameworks", out _))
                throw new InvalidDataException("Invalid includedFrameworks declaration.");
            return new("self-contained", architecture, singleFile, []);
        }

        JsonElement[] frameworks;
        if (options.TryGetProperty("frameworks", out var plural))
        {
            if (plural.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid frameworks array in runtime configuration.");
            frameworks = plural.EnumerateArray().ToArray();
        }
        else if (options.TryGetProperty("framework", out var singular))
            frameworks = [singular];
        else
            return new("unknown", architecture, singleFile, [], "FRAMEWORK_METADATA_NOT_FOUND");
        if (architecture is null || !TryReadRollForward(options, "Minor", out string? globalPolicy))
            return new("framework-dependent", architecture, singleFile, [], "UNSUPPORTED_RUNTIME_REQUIREMENTS");

        var requirements = new List<RuntimeRequirement>();
        foreach (var framework in frameworks)
        {
            if (framework.ValueKind != JsonValueKind.Object
                || !framework.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || !framework.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid framework declaration in runtime configuration.");
            if (!TryReadRollForward(framework, globalPolicy, out string? policy)
                || name.GetString() is not ("Microsoft.NETCore.App" or "Microsoft.WindowsDesktop.App" or "Microsoft.AspNetCore.App")
                || !Version.TryParse(version.GetString(), out var parsed) || parsed.Build < 0 || parsed.Revision >= 0)
                return new("framework-dependent", architecture, singleFile, [], "UNSUPPORTED_RUNTIME_REQUIREMENTS");
            requirements.Add(new RuntimeRequirement(name.GetString()!, version.GetString()!, architecture,
                ExactVersion: policy == "Disable", RollForward: policy is "Disable" or "LatestPatch" ? null : policy));
        }
        return new("framework-dependent", architecture, singleFile, requirements.Distinct().ToArray(),
            requirements.Count == 0 ? "FRAMEWORK_METADATA_NOT_FOUND" : null);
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
