using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Windows.Connection;

public sealed record ViewerCredential(string UserName, string Password)
{
    public override string ToString() => "ViewerCredential [redacted]";
}

// Generic credentials are protected by Windows for the current signed-in user.
// Scope includes the canonical endpoint; these are never RDP/Windows logon credentials.
public sealed class ViewerCredentialStore
{
    private const uint Generic = 1, NotFound = 1168, PersistLocalMachine = 2;
    private readonly string _prefix;
    public ViewerCredentialStore(string scope = "RelaxDesk.Viewer") => _prefix = scope;
    private string Target(string endpoint) => _prefix + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string? TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist, AttributeCount;
        public nint Attributes;
        public string? Alias, UserName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadNative(string target, uint type, uint flags, out nint credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WriteNative(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteNative(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint buffer);

    private static void Fail() => throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

    public ViewerCredential? Read(string endpoint)
    {
        if (!ReadNative(Target(endpoint), Generic, 0, out var buffer))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            Fail();
        }
        try
        {
            var value = Marshal.PtrToStructure<Credential>(buffer);
            if (value.BlobSize > PasswordVerifier.MaximumPasswordLength * 2 || value.BlobSize % 2 != 0 || !PasswordVerifier.ValidUserName(value.UserName ?? ""))
                throw new InvalidDataException("Invalid saved Viewer credential");
            string password = Marshal.PtrToStringUni(value.Blob, (int)value.BlobSize / 2) ?? "";
            if (!PasswordVerifier.ValidPasswordLength(password.Length))
                throw new InvalidDataException("Invalid saved Viewer credential");
            return new(value.UserName!, password);
        }
        finally { CredFree(buffer); }
    }

    public void Save(string endpoint, string userName, string password)
    {
        if (!PasswordVerifier.ValidUserName(userName) ||
            !PasswordVerifier.ValidPasswordLength(password.Length))
            throw new ArgumentException("Invalid Viewer credential");
        nint secret = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var value = new Credential { Type = Generic, TargetName = Target(endpoint),
                UserName = userName, Blob = secret, BlobSize = checked((uint)password.Length * 2), Persist = PersistLocalMachine };
            if (!WriteNative(ref value, 0)) Fail();
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(secret); }
    }

    public void Delete(string endpoint)
    {
        if (!DeleteNative(Target(endpoint), Generic, 0) && Marshal.GetLastWin32Error() != NotFound) Fail();
    }
}
