namespace RelaxPack.Core;

public static class InstallDirectory
{
    public const string Default = "{localAppData}/Programs/{productId}";
    public const string MachineDefault = "{programFiles}/RelaxPack.{productId}/App";
    private const string Prefix = "{localAppData}/";

    public static bool ValidateScope(string? scope, string? template, string productId, bool hasUserOperations)
    {
        if (scope is not (null or "user" or "machine"))
            throw new InvalidDataException("$.scope must be user or machine.");
        if (scope == "machine")
        {
            if (!Paths.IsProductId(productId) || template is not (null or MachineDefault) || hasUserOperations)
                throw new InvalidDataException("Machine scope uses the fixed Program Files directory and currently supports file deployment only.");
            return true;
        }
        RelativePath(template, productId);
        return false;
    }

    public static string RelativePath(string? template, string productId)
    {
        template ??= Default;
        if (!template.StartsWith(Prefix, StringComparison.Ordinal) || !Paths.IsProductId(productId))
            throw new InvalidDataException("$.installDirectory must start with {localAppData}/ and use a valid product ID.");

        string path = string.Join('/', template[Prefix.Length..].Split('/')
            .Select(part => part == "{productId}" ? productId : part));
        if (path.Contains('{') || path.Contains('}'))
            throw new InvalidDataException("$.installDirectory supports only {localAppData} and whole-segment {productId}.");
        Paths.ValidateRelative(path);
        return path;
    }
}
