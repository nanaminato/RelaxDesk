using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public enum DriverDeploymentResult { Success, AlreadyInstalled, RebootRequired, Failed, RecoveryRequired }
public enum DriverStorePhase { Staging, Installed, StageReboot, Removing, RemoveReboot }

public sealed record DriverStoreIdentity(string Sha256, string Version, string Architecture, string? InfSha256 = null);
public sealed record DriverStoreEntry(DriverStoreIdentity Identity, string PublishedInf);
public sealed record DriverStoreReceipt(DriverStoreIdentity Identity, string? PublishedInf, bool Owned, DriverStorePhase Phase);
public sealed record DriverStageResult(DriverDeploymentResult Result, string? PublishedInf);

public interface IDriverStore
{
    // Find by exact package identity. Throw if Windows cannot establish the result.
    DriverStoreEntry? Find(DriverStoreIdentity identity);
    // Stage without overwriting. A concurrent publisher must report AlreadyInstalled.
    DriverStageResult Stage(string verifiedInf);
    // Check exact identity and refuse removal if the entry is shared or in use.
    DriverDeploymentResult Remove(DriverStoreEntry entry);
    bool RebootCompleted(DriverStoreReceipt receipt);
}

// The caller holds the product transaction lock and supplies a journal in the
// protected machine container, outside the application directory being renamed.
public sealed class DriverDeployment(IDriverStore store, string journal)
{
    public DriverDeploymentResult Install(DriverStoreIdentity identity, string verifiedInf)
    {
        ValidateIdentity(identity);
        var receipt = Read();
        if (receipt is not null)
        {
            if (receipt.Identity != identity || receipt.Phase is DriverStorePhase.Removing or DriverStorePhase.RemoveReboot)
                return DriverDeploymentResult.RecoveryRequired;
            var existing = store.Find(identity);
            if (receipt.Phase == DriverStorePhase.Staging)
            {
                // A crash after Windows staged the package but before the receipt
                // was committed leaves no proof of which process owns the entry.
                if (existing is not null)
                    return DriverDeploymentResult.RecoveryRequired;
            }
            else
            {
                if (!Matches(existing, receipt))
                    return DriverDeploymentResult.RecoveryRequired;
                if (receipt.Phase == DriverStorePhase.StageReboot)
                {
                    if (!store.RebootCompleted(receipt))
                        return DriverDeploymentResult.RebootRequired;
                    Write(receipt with { Phase = DriverStorePhase.Installed });
                }
                return DriverDeploymentResult.AlreadyInstalled;
            }
        }
        else if (store.Find(identity) is { } shared)
        {
            if (shared.Identity != identity || !IsPublishedInf(shared.PublishedInf))
                return DriverDeploymentResult.RecoveryRequired;
            Write(new(identity, shared.PublishedInf, false, DriverStorePhase.Installed));
            return DriverDeploymentResult.AlreadyInstalled;
        }

        Write(new(identity, null, false, DriverStorePhase.Staging));
        DriverStageResult result;
        try { result = store.Stage(verifiedInf); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return DriverDeploymentResult.RecoveryRequired;
        }
        if (result.Result is not (DriverDeploymentResult.Success or DriverDeploymentResult.AlreadyInstalled or DriverDeploymentResult.RebootRequired))
            return DiagnoseFailure(identity, result.Result);
        if (!IsPublishedInf(result.PublishedInf))
            return DriverDeploymentResult.RecoveryRequired;
        var updated = new DriverStoreReceipt(identity, result.PublishedInf,
            result.Result != DriverDeploymentResult.AlreadyInstalled,
            result.Result == DriverDeploymentResult.RebootRequired ? DriverStorePhase.StageReboot : DriverStorePhase.Installed);
        if (!Matches(store.Find(identity), updated))
            return DriverDeploymentResult.RecoveryRequired;
        Write(updated);
        return result.Result;
    }

    public DriverDeploymentResult Uninstall()
    {
        var receipt = Read();
        if (receipt is null)
            return DriverDeploymentResult.Success;
        var existing = store.Find(receipt.Identity);
        if (receipt.Phase == DriverStorePhase.Staging && existing is not null)
            return DriverDeploymentResult.RecoveryRequired;
        if (receipt.Phase is (DriverStorePhase.StageReboot or DriverStorePhase.RemoveReboot) && !store.RebootCompleted(receipt))
            return DriverDeploymentResult.RebootRequired;
        if (!receipt.Owned || existing is null)
        {
            Delete();
            return DriverDeploymentResult.Success;
        }
        if (!Matches(existing, receipt))
            return DriverDeploymentResult.RecoveryRequired;

        Write(receipt with { Phase = DriverStorePhase.Removing });
        DriverDeploymentResult result;
        try { result = store.Remove(existing); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return DriverDeploymentResult.RecoveryRequired;
        }
        if (result == DriverDeploymentResult.RebootRequired)
            Write(receipt with { Phase = DriverStorePhase.RemoveReboot });
        else if (result == DriverDeploymentResult.Success)
        {
            if (store.Find(receipt.Identity) is not null)
                return DriverDeploymentResult.RecoveryRequired;
            Delete();
        }
        return result;
    }

    private DriverDeploymentResult DiagnoseFailure(DriverStoreIdentity identity, DriverDeploymentResult result)
    {
        if (result == DriverDeploymentResult.Failed && store.Find(identity) is null)
        {
            Delete();
            return result;
        }
        return DriverDeploymentResult.RecoveryRequired;
    }

    private DriverStoreReceipt? Read()
    {
        Paths.NoLinks(journal);
        FileStream stream;
        try { stream = File.OpenRead(journal); }
        catch (FileNotFoundException) { return null; }
        using (stream)
        {
            if (stream.Length > 4096)
                throw new InvalidDataException("Invalid driver transaction record.");
            var receipt = JsonSerializer.Deserialize(stream, DriverStoreJson.Default.DriverStoreReceipt)
                ?? throw new InvalidDataException("Invalid driver transaction record.");
            ValidateIdentity(receipt.Identity);
            if (!Enum.IsDefined(receipt.Phase)
                || (receipt.Phase == DriverStorePhase.Staging
                    ? receipt.Owned || receipt.PublishedInf is not null
                    : !IsPublishedInf(receipt.PublishedInf) || (receipt.Phase != DriverStorePhase.Installed && !receipt.Owned)))
                throw new InvalidDataException("Invalid driver transaction record.");
            return receipt;
        }
    }

    private void Write(DriverStoreReceipt receipt)
    {
        Paths.NoLinks(journal);
        string temporary = journal + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(stream, receipt, DriverStoreJson.Default.DriverStoreReceipt);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, journal, overwrite: true);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private void Delete()
    {
        Paths.NoLinks(journal);
        File.Delete(journal);
    }

    private static bool Matches(DriverStoreEntry? entry, DriverStoreReceipt receipt) =>
        entry is not null && entry.Identity == receipt.Identity
        && string.Equals(entry.PublishedInf, receipt.PublishedInf, StringComparison.OrdinalIgnoreCase);

    internal static bool IsPublishedInf(string? value) => value is { Length: > 7 and <= 18 }
        && value.StartsWith("oem", StringComparison.OrdinalIgnoreCase)
        && value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
        && value.AsSpan(3, value.Length - 7).IndexOfAnyExceptInRange('0', '9') < 0;

    private static void ValidateIdentity(DriverStoreIdentity? identity)
    {
        if (identity is null || identity.Sha256 is not { Length: 64 } || !identity.Sha256.All(char.IsAsciiHexDigit)
            || (identity.InfSha256 is { } infHash && (infHash.Length != 64 || !infHash.All(char.IsAsciiHexDigit)))
            || !Version.TryParse(identity.Version, out var version) || version.Revision < 0
            || identity.Architecture is not ("x64" or "arm64"))
            throw new InvalidDataException("Invalid driver store identity.");
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DriverStoreReceipt))]
internal partial class DriverStoreJson : JsonSerializerContext;
