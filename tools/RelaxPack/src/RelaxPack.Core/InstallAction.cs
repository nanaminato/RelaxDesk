namespace RelaxPack.Core;

public sealed record InstallAction(string Phase, string Executable, string[]? Arguments = null, int TimeoutSeconds = 60)
{
    public static void Validate(InstallAction[]? actions)
    {
        if (actions is { Length: > 32 })
            throw new InvalidDataException("At most 32 installation actions are supported.");
        foreach (var action in actions ?? [])
        {
            if (action is null || action.Phase is not ("preInstall" or "postInstall" or "preUninstall" or "postUninstall")
                || action.TimeoutSeconds is < 1 or > 600 || action.Arguments is { Length: > 64 }
                || (action.Arguments ?? []).Any(argument => argument is null || argument.Length > 1024 || argument.Contains('\0')))
                throw new InvalidDataException("$.actions requires a known phase, bounded arguments, and a timeout between 1 and 600 seconds.");
            Paths.ValidatePayloadPath(action.Executable);
            if (!Path.GetExtension(action.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installation actions must run a packaged .exe.");
        }
    }
}
