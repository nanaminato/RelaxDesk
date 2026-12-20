using System.Diagnostics;
using System.IO;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.HostShell.Verification;

internal static class SendToVerification
{
    // Exercise the same .lnk, argument quoting, helper and pipe as Explorer.
    // Keep the shortcut and every selection inside a private test directory.
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("RelaxDesk-SendTo-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var id = Guid.NewGuid();
            string first = Path.Combine(directory.FullName, "test & 文档.txt");
            File.WriteAllText(first, "test");
            string second = directory.CreateSubdirectory("two items").FullName;
            var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var listening = Task.Run(() => ExplorerSendTo.Listen(id, () => { }, paths =>
            {
                received.SetResult(paths);
                return Task.CompletedTask;
            }, deadline.Token));
            string path;
            using (var shortcut = new SendToShortcut(id, Environment.ProcessId, directory.FullName))
            {
                path = shortcut.FilePath;
                var launch = new ProcessStartInfo(path) { UseShellExecute = true };
                launch.ArgumentList.Add(first);
                launch.ArgumentList.Add(second);
                using var helper = Process.Start(launch);
                string[] actual = received.Task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
                if (!actual.SequenceEqual(new[] { first, second })) throw new IOException("Wrong Send To selection");
                helper?.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
                if (helper is { ExitCode: not 0 }) throw new IOException("Send To helper failed");
            }
            deadline.Cancel();
            try { listening.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            if (File.Exists(path)) throw new IOException("Stale shortcut");
            File.WriteAllText(path, "existing file");
            try
            {
                using var collision = new SendToShortcut(Guid.NewGuid(), Environment.ProcessId, directory.FullName);
                throw new InvalidOperationException("Shortcut collision");
            }
            catch (IOException) { }
            if (File.ReadAllText(path) != "existing file") throw new IOException("Foreign shortcut changed");
        }
        finally { directory.Delete(true); }
    }
}
