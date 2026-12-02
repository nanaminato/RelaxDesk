using System.Runtime.InteropServices;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "example_double")]
    internal static int Double(int value) => value * 2;
}
