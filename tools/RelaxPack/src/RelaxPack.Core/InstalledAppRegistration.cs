namespace RelaxPack.Core;

public static class InstalledAppRegistration
{
    public static string Key(string productId) =>
        "Software/Microsoft/Windows/CurrentVersion/Uninstall/RelaxPack." + productId;
}
