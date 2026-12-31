using RelaxDesk.HostShell.Connection;
using RelaxDesk.SharedUI;
using System.Windows;
using RelaxDesk.Core;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.HostShell.Verification;

namespace RelaxDesk.HostShell;

public sealed class App:Application
{
    public App()
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/RelaxDesk.HostShell;component/Themes/ModernTheme.xaml", UriKind.Relative)
        });
        DesktopAppearance.Initialize(this, "Host");
    }

    [STAThread] public static void Main(string[] args)
    {
        bool verificationMode = args.Any(value => value.StartsWith("--", StringComparison.Ordinal));
#if DEBUG
        bool debugModulesOk = RelaxDesk.Windows.Diagnostics.DebugRuntimeSync.SyncAndVerify(out string debugModulesWarning);
#endif
        FluentMotion.SuppressAnimations = verificationMode;
        switch (args)
        {
            case ["--version"]:
                Console.WriteLine(BuildIdentity.Version);return;
            case ["--virtual-display-preflight"]:
                Environment.ExitCode=VirtualDisplayGuard.Preflight();return;
            case ["--local-input-console-lab", var localInputLabOutput]:
                LocalInputConsoleVerification.Run(new App(), localInputLabOutput);return;
            case ["--virtual-display-lab"]:
                Environment.ExitCode=VirtualDisplayVerification.Run().GetAwaiter().GetResult();return;
            case ["--virtual-display-host-lab", var displayLabHost]:
                Environment.ExitCode=VirtualDisplayVerification.Run(displayLabHost).GetAwaiter().GetResult();return;
            case ["--virtual-display-host-lab", var displayWpfHost, var displayWpfViewer]:
                Environment.ExitCode=VirtualDisplayVerification.Run(displayWpfHost, displayWpfViewer).GetAwaiter().GetResult();return;
            case ["--virtual-display-lab-owner"]:
                Environment.ExitCode=VirtualDisplayVerification.RunOwner().GetAwaiter().GetResult();return;
            case ["--virtual-display-guard", "private" or "extended", var displayPipe, var displayParent] when
                uint.TryParse(displayParent, out uint displayParentPid):
                Environment.ExitCode = VirtualDisplayGuard.Run(args[1] == "private", displayPipe, displayParentPid); return;
            case ["--uac-consent-request"]:
                Environment.ExitCode=UacConsentTrigger.Request();return;
            case ["--uac-consent-trigger",var triggerOutput]:
                Environment.ExitCode=UacConsentTrigger.Trigger(triggerOutput);return;
            case ["--restricted-host-contracts",var restrictedContractHost]:
                try { Environment.ExitCode=RestrictedHostLaunchVerification.RunContracts(restrictedContractHost); }
                catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}
                return;
            case ["--restricted-host-launch-probe",var restrictedHost,var restrictedOutput]:
                Environment.ExitCode=RestrictedHostLaunchVerification.Run(restrictedHost,restrictedOutput);
                return;
        }

        var app=new App();
        switch (args)
        {
            case ["--send-to-contracts"]:
                try { SendToVerification.Run(); Console.WriteLine("PASS Send To shell link, Unicode file and folder, helper, IPC, cleanup and collision checks"); }
                catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
                break;
            case ["--send-to", var destination, var process, .. var files] when
                Guid.TryParseExact(destination, "N", out var id) && uint.TryParse(process, out var pid):
                SendToShortcut.Send(id, pid, files);
                break;
            case ["--secure-desktop-probe",var secureOutput]:
                SecureDesktopVerification.Run(app,secureOutput);
                break;
            case ["--directory-ui-contracts"]:
                DeviceDirectoryWindow.Verify(app, new HostWindow(), "openDirectorySettings", viewer: false);
                break;
            case ["--physical-taskbar-input-probe",var taskbarOutput]:
                TaskbarInputVerification.Run(app,taskbarOutput);
                break;
            case ["--physical-input-elevated-target",var elevatedState]:
                PhysicalInputSwitchVerification.RunElevatedTarget(app,elevatedState);
                break;
            case ["--physical-input-elevated-probe",var targetState,var elevatedOutput]:
                PhysicalInputSwitchVerification.RunElevated(app,targetState,elevatedOutput);
                break;
            case ["--physical-input-switch-probe",var inputMode,var inputOutput]:
                PhysicalInputSwitchVerification.Run(app,inputMode,inputOutput);
                break;
            case ["--password-login-contracts",var loginHost,var loginOutput]:
                HostWindow.VerifyPasswordLogin(app,loginHost,loginOutput);
                break;
            case ["--localization-contracts",var languageOutput]:
                HostWindow.VerifyLocalization(app,languageOutput);
                break;
            case ["--layout-contracts",var layoutOutput]:
                HostWindow.VerifyLayout(app,layoutOutput);
                break;
            case ["--video-policy-ui-contracts"]:
                HostWindow.VerifyVideoPolicy(app);
                break;
            case ["--service-setup-ui-contracts",var setupHost,var setupOutput]:
                ServiceSetupVerification.Run(app,setupHost,setupOutput);
                break;
            case ["--service-contracts",var serviceHost,var service]:
                ServiceVerification.Run(app,serviceHost,service);
                break;
            case ["--rdp-attach-contracts",var attachHost,var attachService]:
                RdpAttachVerification.Run(app,attachHost,attachService);
                break;
            case ["--recovery-contracts",var recoveryHost]:
                RecoveryVerification.Run(app,recoveryHost);
                break;
            default:
            {
                bool logon=args.Contains("--logon"),serviceMode=args.Contains("--service-agent");
                if(args.Any(value=>value is not ("--logon" or "--service-agent"))||args.Distinct().Count()!=args.Length){Environment.ExitCode=2;return;}
                using var instance=new Mutex(false,$"Local\\RelaxDesk.HostShell.{System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}");
                bool acquired;
                try{acquired=instance.WaitOne(0);}catch(AbandonedMutexException){acquired=true;}
                if(!acquired)return;
                try
                {
#if DEBUG
                    if (!verificationMode && !logon && !serviceMode && !debugModulesOk)
                        MessageBox.Show(debugModulesWarning, "RelaxDesk Host (Debug)", MessageBoxButton.OK, MessageBoxImage.Warning);
#endif
                    var window=new HostWindow(){ShowActivated=!logon};
                    if (serviceMode) window.ServiceRequired = true;
                    window.Loaded += async (_, _) => await window.RestoreService(logon, serviceMode);
                    app.Run(window);
                }
                finally{instance.ReleaseMutex();}

                break;
            }
        }
    }
}
