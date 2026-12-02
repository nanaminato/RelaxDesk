using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static unsafe partial class Program
{
    private const uint OwnProcess = 0x10;
    private const uint AcceptStopAndShutdown = 5;
    private const uint StartPending = 2;
    private const uint Running = 4;
    private const uint Stopped = 1;
    private static readonly ManualResetEventSlim Stop = new();

    private static int Main(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine("RelaxPack Windows service example");
            return 0;
        }
        if (!OperatingSystem.IsWindows())
            return 1;
        fixed (char* placeholder = "Example.Service")
        {
            var entries = stackalloc ServiceEntry[2];
            entries[0] = new ServiceEntry { Name = (nint)placeholder, Main = &ServiceMain };
            entries[1] = default;
            if (StartServiceCtrlDispatcher(entries) != 0)
                return 0;
        }
        Console.Error.WriteLine($"This example must be started by the Windows Service Control Manager ({Marshal.GetLastPInvokeError()}).");
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ServiceMain(uint argc, nint argv)
    {
        if (argc == 0 || argv == 0)
            return;
        nint service = RegisterServiceCtrlHandlerEx(*(nint*)argv, &HandleControl, 0);
        if (service == 0)
            return;
        var status = new ServiceStatus { ServiceType = OwnProcess, CurrentState = StartPending, Checkpoint = 1, WaitHint = 1000 };
        SetServiceStatus(service, in status);
        status.CurrentState = Running;
        status.ControlsAccepted = AcceptStopAndShutdown;
        status.Checkpoint = 0;
        status.WaitHint = 0;
        if (SetServiceStatus(service, in status) != 0)
            Stop.Wait();
        status.CurrentState = Stopped;
        status.ControlsAccepted = 0;
        SetServiceStatus(service, in status);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint HandleControl(uint control, uint eventType, nint eventData, nint context)
    {
        if (control is 1 or 5)
        {
            Stop.Set();
            return 0;
        }
        return control == 4 ? 0u : 120u;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceEntry
    {
        public nint Name;
        public delegate* unmanaged[Stdcall]<uint, nint, void> Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    private static partial int StartServiceCtrlDispatcher(ServiceEntry* table);

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW")]
    private static partial nint RegisterServiceCtrlHandlerEx(nint name,
        delegate* unmanaged[Stdcall]<uint, uint, nint, nint, uint> handler, nint context);

    [LibraryImport("advapi32.dll")]
    private static partial int SetServiceStatus(nint service, in ServiceStatus status);
}
