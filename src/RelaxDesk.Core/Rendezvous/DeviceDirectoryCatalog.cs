namespace RelaxDesk.Core.Rendezvous;

/// <summary>Shared rules for the Viewer's explicit Relay server catalog.</summary>
public static class DeviceDirectoryCatalog
{
    public static bool IsValid(DeviceDirectorySettings? settings) =>
        settings?.Origin is { IsAbsoluteUri: true } origin &&
        DeviceDirectorySettings.Parse(origin.AbsoluteUri, settings.ServerId.ToString("D")) is not null &&
        (settings.CertificateSha256 is null || DeviceDirectoryProtocol.IsHash(settings.CertificateSha256));

    public static bool Same(DeviceDirectorySettings first, DeviceDirectorySettings second) =>
        first.Origin == second.Origin && first.ServerId == second.ServerId;

    /// <summary>
    /// Deduplicates by server identity. The first entry wins its proxy choice; a later
    /// pinned certificate is retained when the earlier copy was not pinned.
    /// </summary>
    public static DeviceDirectorySettings[] Merge(IEnumerable<DeviceDirectorySettings?> settings)
    {
        var merged = new List<DeviceDirectorySettings>();
        foreach (var candidate in settings)
        {
            if (candidate is null || !IsValid(candidate)) continue;
            int index = merged.FindIndex(existing => Same(existing, candidate));
            if (index < 0)
            {
                merged.Add(candidate);
                continue;
            }
            if (merged[index].CertificateSha256 is null && candidate.CertificateSha256 is not null)
                merged[index] = merged[index] with { CertificateSha256 = candidate.CertificateSha256 };
        }
        return [.. merged];
    }
}
