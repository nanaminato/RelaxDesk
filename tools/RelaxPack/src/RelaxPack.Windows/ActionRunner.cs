using System.Diagnostics;
using RelaxPack.Core;

namespace RelaxPack.Windows;

internal static class ActionRunner
{
    public static void Run(Manifest receipt, string phase, string root, Action<string> log, CancellationToken cancellation)
    {
        foreach (var action in receipt.Actions?.Where(item => item.Phase == phase) ?? [])
        {
            cancellation.ThrowIfCancellationRequested();
            var file = receipt.Files.FirstOrDefault(item => item.Component is null
                && item.Path.Equals(action.Executable, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Action target is not owned by this package: {action.Executable}");
            string executable = Paths.Under(root, file.Path);
            Paths.NoLinks(executable);
            Installer.Verify(executable, file);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, WorkingDirectory = root
            };
            foreach (string argument in action.Arguments ?? [])
                start.ArgumentList.Add(argument);
            log($"Running {phase} action: {file.Path}");
            using var process = Process.Start(start) ?? throw new IOException($"Could not start {file.Path}.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(action.TimeoutSeconds));
            try { process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
                cancellation.ThrowIfCancellationRequested();
                throw new IOException($"Action exceeded its {action.TimeoutSeconds}-second timeout: {file.Path}.");
            }
            if (process.ExitCode != 0)
                throw new IOException($"Action exited with code {process.ExitCode}: {file.Path}.");
        }
    }
}
