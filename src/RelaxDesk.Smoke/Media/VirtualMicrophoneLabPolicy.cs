using System.Runtime.InteropServices;
using System.Security.Principal;
using RelaxDesk.Windows.Audio;

namespace RelaxDesk.Smoke.Media;

internal static class VirtualMicrophoneLabPolicy
{
    internal static bool Check(bool installing)
    {
        if (!VirtualMicrophoneDevice.PlatformSupported)
        {
            Console.Error.WriteLine("Virtual microphone lab requires Windows x64 build 19041 or newer.");
            return false;
        }

        const uint systemCodeIntegrityInformation = 103;
        const uint structureBytes = 8;
        const uint enabled = 1, testSigning = 2;
        var info = new CodeIntegrityInformation { Length = structureBytes };
        int status = NtQuerySystemInformation(systemCodeIntegrityInformation, ref info, structureBytes, out uint returned);
        if (status != 0 || returned != structureBytes)
        {
            Console.Error.WriteLine($"Virtual microphone lab cannot verify code integrity (NTSTATUS=0x{status:X8}).");
            return false;
        }
        Console.WriteLine($"Virtual microphone lab code integrity options=0x{info.Options:X}");
        if ((info.Options & (enabled | testSigning)) != (enabled | testSigning))
        {
            Console.Error.WriteLine("Use a dedicated Windows test machine with kernel code integrity and test signing already enabled.");
            return false;
        }
        if (!installing) return true;
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return true;
        Console.Error.WriteLine("Virtual microphone lab installation requires an elevated administrator.");
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CodeIntegrityInformation
    {
        public uint Length;
        public uint Options;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(uint informationClass, ref CodeIntegrityInformation information,
        uint informationLength, out uint returnLength);
}