namespace RelaxPack.Core;

public sealed record InstallAction(string Phase, string Executable, string[]? Arguments = null, int TimeoutSeconds = 60)
{
    public static void Validate(InstallAction[]? actions)
    {
        if (actions is null)
            return;
        if (actions.Length > 32)
            throw ProjectValidation.Error("$.actions", "Configure at most 32 installation actions.");
        for (int index = 0; index < actions.Length; index++)
        {
            var action = actions[index];
            string field = $"$.actions[{index}]";
            if (action is null)
                throw ProjectValidation.Error(field, "Supply an action object or remove this entry.");
            if (action.Phase is not ("preInstall" or "postInstall" or "preUninstall" or "postUninstall"))
                throw ProjectValidation.Error(field + ".phase", "Choose preInstall, postInstall, preUninstall, or postUninstall.");
            if (action.TimeoutSeconds is < 1 or > 600)
                throw ProjectValidation.Error(field + ".timeoutSeconds", "Set a timeout between 1 and 600 seconds.");
            if (action.Arguments is { Length: > 64 }
                || (action.Arguments ?? []).Any(argument => argument is null || argument.Length > 1024 || argument.Contains('\0')))
                throw ProjectValidation.Error(field + ".arguments", "Supply up to 64 strings of at most 1024 characters without NUL.");
            try
            {
                Paths.ValidatePayloadPath(action.Executable);
            }
            catch (InvalidDataException error)
            {
                throw ProjectValidation.Error(field + ".executable", error.Message);
            }
            if (!Path.GetExtension(action.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw ProjectValidation.Error(field + ".executable", "Choose a packaged .exe for this action.");
        }
    }
}
