using RelaxDesk.SharedUI;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Windows.Audio;
using RelaxDesk.HostShell.Services;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private async Task RunMicrophoneMaintenance(bool uninstall)
    {
        if (!serviceSettings.InstallMicrophone.IsEnabled || ServiceSetupBusy || Host.Running) return;
        var status = serviceSettings.MicrophoneMaintenanceStatus;
        if (!VirtualMicrophoneDevice.PlatformSupported)
        {
            LocalizedText.Bind<TextBlock>(status, "Text", "Host.Microphone.PlatformUnsupported");
            return;
        }
        ServiceSetupBusy = true;
        UpdateServiceControls();
        LocalizedText.Bind<TextBlock>(status, "Text", "Host.Microphone.Working");
        bool packageVerified = false;
        try
        {
            string package = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_application))!, ".."));
            string helper = await Task.Run(() => MachineServiceSetup.ValidateMicrophoneMaintenancePackage(package));
            packageVerified = true;
            var startInfo = new ProcessStartInfo(helper)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(helper)!,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            startInfo.ArgumentList.Add(uninstall ? "--virtual-microphone-uninstall" : "--virtual-microphone-install");
            startInfo.ArgumentList.Add(package);
            using var process = await ServiceSetupBackend.OnSta(() =>
                Process.Start(startInfo) ?? throw new IOException("Microphone maintenance process did not start"));
            await process.WaitForExitAsync();
            LocalizedText.Bind<TextBlock>(status, "Text", process.ExitCode switch
            {
                0 => "Host.Microphone.Complete",
                3010 => "Host.Microphone.Restart",
                _ => "Microphone.DriverFailed"
            });
        }
        catch (Win32Exception error) when (packageVerified && error.NativeErrorCode == 1223)
        {
            LocalizedText.Bind<TextBlock>(status, "Text", "Ui.ServiceSetupUi.Text209");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Security.SecurityException or Win32Exception or InvalidOperationException or
            System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or FormatException)
        {
            Host.RecordLifecycle($"microphone_maintenance_failed type={error.GetType().Name}");
            LocalizedText.Bind<TextBlock>(status, "Text", packageVerified ? "Microphone.DriverFailed" : "Host.Microphone.PackageUnavailable");
        }
        finally
        {
            ServiceSetupBusy = false;
            UpdateServiceControls();
        }
    }
}
