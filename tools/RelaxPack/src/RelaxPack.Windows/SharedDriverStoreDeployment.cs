using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record DriverStoreClaim(string ProductId, string DriverId, string? DeviceInstance = null);
internal sealed record DriverStoreClaims(DriverStoreIdentity Identity, DriverStoreClaim[] Consumers, bool Releasing = false);

// The directory must be protected by the machine installation ACL. A caller
// acquires its product lock before entering this shared lock.
public sealed class SharedDriverStoreDeployment(string directory, Func<bool, IDriverStore> createStore)
{
    public DriverDeploymentResult Acquire(DriverStoreClaim claim, DriverStoreIdentity identity, string verifiedInf)
    {
        ValidateClaim(claim);
        using var transaction = OpenLock();
        var (claimsPath, ownershipPath) = GetPaths(identity);
        var claims = ReadClaims(claimsPath, identity);
        if (claims?.Releasing == true)
            return DriverDeploymentResult.RecoveryRequired;
        if (claims is null)
        {
            // An ownership journal without claims is not ours to adopt.
            Paths.NoLinks(ownershipPath);
            if (File.Exists(ownershipPath))
                return DriverDeploymentResult.RecoveryRequired;
            claims = new(identity, [claim]);
            WriteClaims(claimsPath, claims);
        }
        else
        {
            var prior = claims.Consumers.FirstOrDefault(item => SameClaim(item, claim));
            if (prior is null)
                WriteClaims(claimsPath, claims with { Consumers = [.. claims.Consumers, claim] });
            else if (!string.Equals(prior.DeviceInstance, claim.DeviceInstance, StringComparison.OrdinalIgnoreCase))
                return DriverDeploymentResult.RecoveryRequired;
        }

        return new DriverDeployment(createStore(false), ownershipPath).Install(identity, verifiedInf);
    }

    public DriverDeploymentResult Release(DriverStoreClaim claim, DriverStoreIdentity identity,
        Func<DriverDeploymentResult>? removeDevice = null)
    {
        ValidateClaim(claim);
        using var transaction = OpenLock();
        var (claimsPath, ownershipPath) = GetPaths(identity);
        var claims = ReadClaims(claimsPath, identity);
        if (claims is null || !claims.Consumers.Any(item => SameClaim(item, claim)))
            return removeDevice is null ? DriverDeploymentResult.Success : DriverDeploymentResult.RecoveryRequired;
        if (claims.Consumers.Length > 1)
        {
            if (removeDevice is not null)
            {
                var consumer = claims.Consumers.Single(item => SameClaim(item, claim));
                if (consumer.DeviceInstance is null || claims.Consumers.Any(item => !SameClaim(item, claim)
                    && string.Equals(item.DeviceInstance, consumer.DeviceInstance, StringComparison.OrdinalIgnoreCase)))
                    return DriverDeploymentResult.RecoveryRequired;
                var device = removeDevice();
                if (device != DriverDeploymentResult.Success)
                    return device;
            }
            WriteClaims(claimsPath, claims with
            {
                Consumers = claims.Consumers.Where(item => !SameClaim(item, claim)).ToArray()
            });
            return DriverDeploymentResult.Success;
        }
        // Freeze new acquisition during last-consumer recovery, including reboot.
        if (!claims.Releasing)
            WriteClaims(claimsPath, claims with { Releasing = true });
        if (removeDevice is not null)
        {
            var device = removeDevice();
            if (device != DriverDeploymentResult.Success)
                return device;
        }
        var result = new DriverDeployment(createStore(true), ownershipPath).Uninstall();
        if (result == DriverDeploymentResult.Success)
            File.Delete(claimsPath);
        return result;
    }

    private FileStream OpenLock()
    {
        string path = Path.Combine(directory, ".driver-store.lock");
        Paths.NoLinks(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private (string Claims, string Ownership) GetPaths(DriverStoreIdentity identity)
    {
        if (identity.Sha256 is not { Length: 64 } || !identity.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid shared driver identity.");
        string stem = Path.Combine(directory, identity.Sha256.ToLowerInvariant());
        return (stem + ".claims.json", stem + ".ownership.json");
    }

    private static DriverStoreClaims? ReadClaims(string path, DriverStoreIdentity identity)
    {
        Paths.NoLinks(path);
        FileStream file;
        try { file = File.OpenRead(path); }
        catch (FileNotFoundException) { return null; }
        using (file)
        {
            if (file.Length > 256 * 1024)
                throw new InvalidDataException("The shared driver claims journal is too large.");
            var claims = JsonSerializer.Deserialize(file, DriverStoreClaimsJson.Default.DriverStoreClaims);
            if (claims?.Identity != identity || claims.Consumers is not { Length: > 0 and <= 1024 }
                || (claims.Releasing && claims.Consumers.Length != 1))
                throw new InvalidDataException("The shared driver claims journal does not match the driver identity.");
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var claim in claims.Consumers)
            {
                ValidateClaim(claim);
                if (!keys.Add(claim.ProductId + "/" + claim.DriverId))
                    throw new InvalidDataException("The shared driver claims journal contains a duplicate consumer.");
            }
            return claims;
        }
    }

    private static void WriteClaims(string path, DriverStoreClaims claims)
    {
        if (claims.Consumers.Length > 1024)
            throw new InvalidDataException("The shared driver consumer limit is exceeded.");
        Paths.NoLinks(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(file, claims, DriverStoreClaimsJson.Default.DriverStoreClaims);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private static bool SameClaim(DriverStoreClaim left, DriverStoreClaim right) =>
        string.Equals(left.ProductId, right.ProductId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.DriverId, right.DriverId, StringComparison.OrdinalIgnoreCase);

    private static void ValidateClaim(DriverStoreClaim? claim)
    {
        if (claim is null || !Paths.IsProductId(claim.ProductId) || !Paths.IsProductId(claim.DriverId)
            || (claim.DeviceInstance is { } instance && (instance.Length is 0 or > 200
                || !instance.Contains('\\') || instance.Any(char.IsControl))))
            throw new InvalidDataException("Invalid driver consumer identity.");
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DriverStoreClaims))]
internal partial class DriverStoreClaimsJson : JsonSerializerContext;
