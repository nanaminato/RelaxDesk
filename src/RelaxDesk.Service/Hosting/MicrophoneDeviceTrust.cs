using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Service.Hosting;

internal static class MicrophoneDeviceTrust
{
    private static readonly Guid LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, SafeAccessTokenHandle token, out nint path);

    internal static bool IsTrusted(NamedPipeServerStream pipe, string owner, string fingerprint)
    {
        bool trusted = false;
        try
        {
            // Read using the authenticated owner's own file access and profile.
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (identity?.User?.Value != owner) return;
                int result = SHGetKnownFolderPath(in LocalAppData, 0, identity.AccessToken, out nint path);
                try
                {
                    if (result != 0 || Marshal.PtrToStringUni(path) is not { Length: > 0 } directory) return;
                    trusted = DeviceTrustStore.ForLocalAppData(directory).IsTrusted(fingerprint);
                }
                finally { Marshal.FreeCoTaskMem(path); }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or JsonException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        return trusted;
    }
}
