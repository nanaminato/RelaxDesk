namespace RelaxDesk.Core.Rendezvous;

public sealed record DeviceDirectorySettings(Uri Origin, Guid ServerId, string? CertificateSha256 = null)
{
    // Local address-book label; it is not part of the Relay identity.
    public string? DisplayName { get; init; }

    public bool UseSystemProxy { get; init; } = true;

    public static Uri? ParseOrigin(string origin)
    {
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return uri;
    }

    public static DeviceDirectorySettings? Parse(string origin, string serverId)
    {
        if (ParseOrigin(origin) is not { } uri || !Guid.TryParse(serverId.Trim(), out var id) || id == Guid.Empty) return null;
        return new(uri, id);
    }
}
