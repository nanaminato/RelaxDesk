using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxPack.Windows;

internal static unsafe partial class DriverCatalog
{
    private static readonly Guid DriverPolicy = new("F750E6C3-38EE-11D1-85E5-00C04FC295EE");

    public static void VerifyMember(string catalog, string member, SafeFileHandle file)
    {
        if (!CryptCATAdminAcquireContext2(out nint admin, in DriverPolicy, "SHA256", 0, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            Span<byte> hash = stackalloc byte[32];
            uint length = (uint)hash.Length;
            fixed (byte* bytes = hash)
            {
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref length, bytes, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (length != hash.Length)
                    throw new InvalidDataException();
                string tag = Convert.ToHexString(hash);
                fixed (char* catalogPath = catalog, memberPath = member, memberTag = tag)
                {
                    var info = new CatalogInfo
                    {
                        Size = (uint)sizeof(CatalogInfo), CatalogPath = catalogPath, MemberTag = memberTag,
                        MemberPath = memberPath, MemberFile = file.DangerousGetHandle(), Hash = bytes,
                        HashLength = length, Admin = admin
                    };
                    var trust = new TrustData
                    {
                        Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 2,
                        Catalog = &info
                    };
                    int status = WinVerifyTrust(-1, in DriverPolicy, ref trust);
                    if (status != 0)
                        throw new Win32Exception(status);
                }
            }
        }
        finally { CryptCATAdminReleaseContext(admin, 0); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CatalogInfo
    {
        public uint Size, Version;
        public char* CatalogPath;
        public char* MemberTag;
        public char* MemberPath;
        public nint MemberFile;
        public byte* Hash;
        public uint HashLength;
        public nint CatalogContext, Admin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint PolicyCallbackData, SipClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public CatalogInfo* Catalog;
        public uint StateAction;
        public nint State, Url;
        public uint ProviderFlags, UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptCATAdminAcquireContext2(out nint admin, in Guid policy, string algorithm,
        nint strongHashPolicy, uint flags);

    [LibraryImport("wintrust.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptCATAdminCalcHashFromFileHandle2(nint admin, SafeFileHandle file, ref uint length,
        byte* hash, uint flags);

    [LibraryImport("wintrust.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptCATAdminReleaseContext(nint admin, uint flags);

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, in Guid policy, ref TrustData data);
}
