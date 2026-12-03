namespace RelaxPack.Core;

public static class InstallDirectory
{
    public const string Default = "{localAppData}/Programs/{productId}";
    public const string MachineDefault = "{programFiles}/RelaxPack.{productId}/App";
    private const string Prefix = "{localAppData}/";

    public static bool ValidateScope(string? scope, string? template, string productId, bool hasUserOperations)
    {
        if (scope is not (null or "user" or "machine"))
            throw ProjectValidation.Error("$.scope", "Select user or machine installation scope.");
        if (scope == "machine")
        {
            if (!Paths.IsProductId(productId))
                throw ProjectValidation.Error("$.product.id", "Use a valid product ID for the Program Files directory.");
            if (template is not (null or MachineDefault))
                throw ProjectValidation.Error("$.installDirectory", $"Omit the directory or use {MachineDefault} for machine scope.");
            if (hasUserOperations)
                throw ProjectValidation.Error("$.scope", "Choose user scope or remove per-user shortcuts, registry values, environment variables and external actions.");
            return true;
        }
        RelativePath(template, productId);
        return false;
    }

    public static string RelativePath(string? template, string productId)
    {
        template ??= Default;
        if (!template.StartsWith(Prefix, StringComparison.Ordinal) || !Paths.IsProductId(productId))
            throw ProjectValidation.Error("$.installDirectory", "Start the install directory with {localAppData}/ and use a valid product ID.");

        string path = string.Join('/', template[Prefix.Length..].Split('/')
            .Select(part => part == "{productId}" ? productId : part));
        if (path.Contains('{') || path.Contains('}'))
            throw ProjectValidation.Error("$.installDirectory", "Use only {localAppData} and whole-segment {productId}.");
        try
        {
            Paths.ValidateRelative(path);
        }
        catch (InvalidDataException error)
        {
            throw ProjectValidation.Error("$.installDirectory", error.Message);
        }
        return path;
    }
}
