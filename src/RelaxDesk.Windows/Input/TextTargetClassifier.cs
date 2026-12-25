namespace RelaxDesk.Windows.Input;

public enum TextTargetCategory
{
    Ordinary = 0,
    Unknown = 1,
    VerifiedVmConsole = 2,
    SecureDesktop = 3
}

public readonly record struct TextTargetMatch(TextTargetCategory Category, string ReasonCode);

public sealed class TextTargetClassifier
{
    public static readonly TextTargetClassifier Default = new();

    private static readonly HashSet<string> VmwareProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "vmware.exe",
        "vmplayer.exe",
        "vmware-vmx.exe"
    };

    private static readonly HashSet<string> VmwareConsoleClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MKSEmbedded",
        "MKSWindow#0",
        "VMware.GuestWindow"
    };

    private static readonly HashSet<string> RdpConsoleClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "IHWindowClass",
        "OPContainerClass",
        "TscShellContainerClass",
        "RAIL_WINDOW"
    };

    public TextTargetMatch Classify(ForegroundWindowSnapshot snapshot, bool allowNestedRdp = true)
    {
        if (snapshot.IsSecureDesktop || !string.Equals(snapshot.InputDesktop, "Default", StringComparison.OrdinalIgnoreCase))
            return new(TextTargetCategory.SecureDesktop, "secure_desktop");

        if (snapshot.Hwnd == 0 || snapshot.ProcessId == 0 || string.IsNullOrEmpty(snapshot.ProcessName) ||
            string.IsNullOrEmpty(snapshot.WindowClass))
            return new(TextTargetCategory.Unknown, "target_unavailable");

        // Never auto-classify standard dialogs or owned popups (settings, file pickers, prompts).
        if (string.Equals(snapshot.WindowClass, "#32770", StringComparison.Ordinal) ||
            string.Equals(snapshot.RootWindowClass, "#32770", StringComparison.Ordinal) ||
            snapshot.OwnerHwnd != 0)
            return new(TextTargetCategory.Ordinary, "dialog_or_owned");

        if (VmwareProcesses.Contains(snapshot.ProcessName))
        {
            if (VmwareConsoleClasses.Contains(snapshot.WindowClass) || VmwareConsoleClasses.Contains(snapshot.RootWindowClass))
                return new(TextTargetCategory.VerifiedVmConsole, "vmware_console");
            return new(TextTargetCategory.Ordinary, "vmware_non_console");
        }

        if (string.Equals(snapshot.ProcessName, "VirtualBoxVM.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (IsVirtualBoxConsoleClass(snapshot.WindowClass) || IsVirtualBoxConsoleClass(snapshot.RootWindowClass))
                return new(TextTargetCategory.VerifiedVmConsole, "virtualbox_console");
            return new(TextTargetCategory.Ordinary, "virtualbox_non_console");
        }

        if (string.Equals(snapshot.ProcessName, "vmconnect.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (RdpConsoleClasses.Contains(snapshot.WindowClass))
                return new(TextTargetCategory.VerifiedVmConsole, "hyperv_vmconnect");
            return new(TextTargetCategory.Ordinary, "hyperv_non_console");
        }

        if (allowNestedRdp && string.Equals(snapshot.ProcessName, "mstsc.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (RdpConsoleClasses.Contains(snapshot.WindowClass))
                return new(TextTargetCategory.VerifiedVmConsole, "nested_mstsc");
            return new(TextTargetCategory.Ordinary, "mstsc_non_console");
        }

        return new(TextTargetCategory.Ordinary, "ordinary_window");
    }

    private static bool IsVirtualBoxConsoleClass(string windowClass) =>
        (windowClass.StartsWith("Qt", StringComparison.Ordinal) && windowClass.EndsWith("QWindowIcon", StringComparison.Ordinal))
        || string.Equals(windowClass, "QWidget", StringComparison.Ordinal);
}
