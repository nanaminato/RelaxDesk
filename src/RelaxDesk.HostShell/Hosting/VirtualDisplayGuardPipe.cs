using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.HostShell;

internal static partial class VirtualDisplayGuard
{
    internal const string PipePrefix = "RelaxDesk.DisplayGuard.";

    internal static bool IsExpectedClient(NamedPipeServerStream pipe, uint expected) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint actual) && actual == expected;

    static bool IsExpectedServer(NamedPipeClientStream pipe, uint expected) =>
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actual) && actual == expected;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
