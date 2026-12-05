using System;
using System.IO;
using System.Runtime.InteropServices;

if (args is ["--native-smoke"])
{
    string path = Path.Combine(AppContext.BaseDirectory, "native", "Example.Native.dll");
    nint library = NativeLibrary.Load(path);
    try
    {
        nint export = NativeLibrary.GetExport(library, "example_double");
        return Marshal.GetDelegateForFunctionPointer<DoubleValue>(export)(21) == 42 ? 0 : 1;
    }
    finally { NativeLibrary.Free(library); }
}

Console.WriteLine("Hello from a .NET console app.");
if (args is ["--wait-for-input"])
    Console.ReadLine();
if (args is ["--wait-for-timeout"])
    System.Threading.Thread.Sleep(TimeSpan.FromSeconds(30));
return 0;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int DoubleValue(int value);
