using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Transfers;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.HostShell.Hosting;

// One temporary Explorer "Send to" destination for the approved Android session.
// Never replace or delete an unrelated shortcut in the user's SendTo directory.
internal sealed class SendToShortcut : IDisposable
{
    readonly byte[] digest;
    internal readonly string FilePath;
    internal readonly Guid Id;

    internal SendToShortcut(Guid id, int pid, string directory)
    {
        Id = id;
        if (string.IsNullOrEmpty(directory) || pid <= 0) throw new IOException();
        string executable = Environment.ProcessPath ?? throw new IOException();
        string prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"\"{Assembly.GetExecutingAssembly().Location}\" " : "";
        string label = Strings.Get("Host.SendToLabel");
        FilePath = Path.Combine(directory, label + ".lnk");
        string temporary = Path.Combine(Path.GetTempPath(), $"RelaxDesk-{id:N}.lnk");
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic link = ((dynamic)shell).CreateShortcut(temporary);
            try
            {
                link.TargetPath = executable;
                link.Arguments = $"{prefix}--send-to {id:N} {pid}";
                link.WorkingDirectory = AppContext.BaseDirectory;
                link.Description = Strings.Get("Host.SendToHint");
                link.IconLocation = executable + ",0";
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject(link); }

            digest = SHA256.HashData(File.ReadAllBytes(temporary));
            File.Move(temporary, FilePath, overwrite: false);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
            File.Delete(temporary);
        }
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length < 1024 * 1024 &&
                SHA256.HashData(File.ReadAllBytes(FilePath)).SequenceEqual(digest))
                File.Delete(FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Send(Guid id, uint pid, string[] paths)
    {
        string title = Strings.Get("Host.SendToLabel");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task.Run(() => ExplorerSendTo.Submit(id, pid, paths, timeout.Token)).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            OperationCanceledException or TimeoutException or ArgumentException or NotSupportedException)
        {
            Environment.ExitCode = 1;
            FluentDialog.ShowMessage(null, Strings.Get(paths.Length > SendToProtocol.MaximumItems ?
                "Host.SendToLimit" : "Host.SendToFailure"), title, FluentDialogTone.Warning);
            return;
        }

        var message = new TextBlock
        {
            Text = Strings.Format("Host.SendToSent", paths.Length), TextWrapping = TextWrapping.Wrap, LineHeight = 21
        };
        var dialog = FluentDialog.CreateShell(null, title, message, out var actions, 410, FluentDialogTone.Info, title);
        var close = FluentDialog.CreateButton(Strings.Get("Host.SendToClose"), primary: true, isDefault: true, isCancel: true);
        close.Click += (_, _) => dialog.Close();
        actions.Children.Add(close);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => timer.Stop();
        timer.Start();
        dialog.ShowDialog();
    }
}
