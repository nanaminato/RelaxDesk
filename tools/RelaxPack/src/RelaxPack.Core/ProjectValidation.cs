namespace RelaxPack.Core;

public static class ProjectValidation
{
    private const string FieldPathKey = "RelaxPack.ProjectFieldPath";

    public static InvalidDataException Error(string path, string message)
    {
        var error = new InvalidDataException(message);
        error.Data[FieldPathKey] = path;
        return error;
    }

    public static string? FieldPath(InvalidDataException error) => error.Data[FieldPathKey] as string;
}
