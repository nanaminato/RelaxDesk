using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

namespace RelaxDesk.Host.Diagnostics;

// The helper accepts no PID. Only a pipe created by this same executable
// can identify the target. No dump files, locals, arguments or symbol servers.
internal static class ProducerStackProbe
{
    internal const string ChildMode = "--producer-stack-child";
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(nint pipe, out uint pid);

    internal static void ReadParent()
    {
        try
        {
            if (!GetNamedPipeServerProcessId(GetStdHandle(-10), out uint pid) || pid == Environment.ProcessId)
                return;
            using var parent = Process.GetProcessById(checked((int)pid));
            if (!string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(Console.ReadLine(), out int id) || id <= 0) return;
            using var target = DataTarget.AttachToProcess(parent.Id, suspend: false,
                new DataTargetOptions { SymbolPaths = [], AllowPrivateSymbolServers = false });
            string dac = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "mscordaccore.dll");
            using var runtime = target.ClrVersions.Single().CreateRuntime(dac);
            var thread = runtime.Threads.FirstOrDefault(t => t.ManagedThreadId == id);
            if (thread is null) { Console.WriteLine("result=thread-gone"); return; }
            var state = parent.Threads.Cast<ProcessThread>().FirstOrDefault(t => t.Id == thread.OSThreadId);
            string wait = state?.ThreadState == System.Diagnostics.ThreadState.Wait ? state.WaitReason.ToString() : "running";
            var cpu = state?.TotalProcessorTime;
            var frames = thread.EnumerateStackTrace(false, 48).Take(24).Select(f =>
            {
                var method = f.Method;
                if (method is null) return f.Kind.ToString();
                int il = method.GetILOffset(f.InstructionPointer);
                string offset = il >= 0 ? $"IL_{il:X4}" :
                    method.NativeCode != 0 && f.InstructionPointer >= method.NativeCode &&
                    f.InstructionPointer - method.NativeCode < 0x100000 ?
                    $"native_{f.InstructionPointer - method.NativeCode:X}" : "unknown";
                return $"{method.Type?.Name}.{method.Name}+{offset}";
            }).ToArray();
            Thread.Sleep(120);
            var elapsedCpu = state?.TotalProcessorTime - cpu;
            Console.WriteLine($"result={(frames.Length > 0 ? "ok" : "empty")} os_thread={thread.OSThreadId} wait={wait} cpu_delta_ms={elapsedCpu?.TotalMilliseconds:F1} frames={string.Join(" <- ", frames)}");
        }
        catch (Exception e) { Console.WriteLine($"result=unavailable type={e.GetType().Name}"); }
    }

    internal static async Task<string> Capture(int threadId, CancellationToken stop)
    {
        if (threadId <= 0 || Environment.ProcessPath is not { } file ||
            Path.GetFileNameWithoutExtension(file).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return "result=no-apphost";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var child = new Process { StartInfo = new(file, ChildMode)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        } };
        if (!child.Start()) return "result=start-failed";
        try
        {
            await child.StandardInput.WriteLineAsync(threadId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var response = await child.StandardOutput.ReadLineAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            return response is { Length: > 0 } ? response[..Math.Min(1700, response.Length)] : $"result=no-response exit={child.ExitCode}";
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Verify()
    {
        var producer = typeof(RelaxDesk.Host.Media.VideoHostSession).GetMethod("Produce",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException("VideoHostSession.Produce");
        long start = Stopwatch.GetTimestamp();
        RuntimeHelpers.PrepareMethod(producer.MethodHandle);
        Console.WriteLine($"producer_prepare_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} flags={producer.MethodImplementationFlags}");
        if (!producer.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.NoOptimization))
            Environment.ExitCode = 1;

        int id = Environment.CurrentManagedThreadId;
        string result = Task.Run(() => Capture(id, CancellationToken.None)).GetAwaiter().GetResult();
        Console.WriteLine(result);
        if (!result.Contains("ProducerStackProbe.Verify")) Environment.ExitCode = 1;
    }
}
