using System.Security.Cryptography;

namespace RelaxDesk.Windows.Connection;

public static class WindowsDeviceKey
{
    // Keep the existing CNG key so previously enrolled fingerprints stay stable.
    private const string Name = "RelaxDesk.WorkIdentity.v1";

    public static ECDsa Open() => Open(Name);

    public static ECDsa OpenDirectoryHost() => Open("RelaxDesk.DirectoryHostIdentity.v1");

    public static ECDsa OpenViewer(Core.Rendezvous.DeviceDirectorySettings settings) =>
        Open(Core.Rendezvous.ViewerAccess.KeyName(settings));

    internal static ECDsa OpenDesktopViewer(Core.Rendezvous.DeviceDirectorySettings settings) =>
        Open("Desktop." + Core.Rendezvous.ViewerAccess.KeyName(settings));

    private static string DesktopHostName(Guid id) =>
        id == Guid.Empty ? throw new ArgumentException(nameof(id)) : $"RelaxDesk.Desktop.Host.v1.{id:N}";

    internal static CngKey OpenDesktopHost(Guid id) =>
        GetKey(DesktopHostName(id), CngProvider.MicrosoftSoftwareKeyStorageProvider);

    internal static void ForgetDesktopHost(Guid id)
    {
        var name = DesktopHostName(id);
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (!CngKey.Exists(name, provider)) return;
        using var key = CngKey.Open(name, provider);
        key.Delete();
    }

    private static ECDsa Open(string name)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        using var key = GetKey(name, provider);
        return new ECDsaCng(key);
    }

    private static CngKey GetKey(string name, CngProvider provider)
    {
        if (CngKey.Exists(name, provider)) return CngKey.Open(name, provider);
        try
        {
            return CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = provider,
                KeyUsage = CngKeyUsages.Signing,
                ExportPolicy = CngExportPolicies.None
            });
        }
        catch (CryptographicException) when (CngKey.Exists(name, provider))
        {
            // Another Viewer instance can create the same user key first.
            return CngKey.Open(name, provider);
        }
    }
}
