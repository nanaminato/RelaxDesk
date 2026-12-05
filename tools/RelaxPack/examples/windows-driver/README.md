# Driver lifecycle VM fixture

Use a disposable Windows VM with a snapshot, PowerShell 7 and a RelaxPack tool bundle. Supply two versions of a signed test driver with the same hardware ID and package member paths. For ROOT mode, use a root-enumerated test device with no existing instance. For PnP mode, attach a test device with one matching instance. Start with neither supplied version in Driver Store. The example does not require RelaxDesk files.

Create a fixture JSON like the following. Replace the hardware ID and filenames with those of your signed fixture. Paths under each `members` array are relative to its INF and include all associated files other than the INF and catalog.

```json
{
  "architecture": "x64",
  "mode": "root",
  "hardwareId": "ROOT\\ExampleLabDevice",
  "v1": { "directory": "signed-v1", "inf": "sample.inf", "members": ["sample.sys"] },
  "v2": { "directory": "signed-v2", "inf": "sample.inf", "members": ["sample.sys"] }
}
```

Prepare on a Windows machine of the target architecture. Preparation checks both signed packages, creates an isolated product ID, and emits two unsigned Setup executables with complete driver payloads. It also creates a separate upgrade fixture with a deliberately damaged catalog inside an otherwise consistent Setup. With a published CLI inside a complete tools bundle, omit `-Engine` to use the adjacent Bootstrapper.

```powershell
$script = './examples/windows-driver/Test-DriverLifecycle.ps1'
$common = @{ Cli = './cli/RelaxPack.Cli.exe'; WorkDirectory = './driver-vm-run' }
& $script Prepare @common -Fixture ./fixture.json
```

Copy the entire `driver-vm-run` directory to the VM. Set `$script` and `$common` to the guest paths and verify the copied installers and original package signatures before running setup. Prepared state uses paths relative to `WorkDirectory`. Regenerate older kits that stored absolute paths.

```powershell
& $script InspectPrepared @common
& $script Install @common -DedicatedVm
& $script RejectInvalidUpgrade @common -DedicatedVm
& $script Upgrade @common -DedicatedVm
& $script Uninstall @common -DedicatedVm
```

Run each operation from an elevated terminal after the previous operation passes. If a phase returns 3010, reboot the VM and repeat the same phase. The harness records the guest boot time and will keep returning 3010 without rerunning Setup until the boot time changes. The work directory records Setup logs and `lifecycle.json` with the baseline, exit codes, and observed device and Driver Store states. Install checks the binding and Store identity. The invalid upgrade must fail in driver preflight, with the prior files, receipt, binding, and Driver Store entries intact. The valid upgrade checks the same device instance and ownership marker and verifies retirement of the old package. Uninstall checks removal of both fixture Store entries and restoration of the original PnP binding or removal of the fixture ROOT instance.

Use the snapshot for cleanup if a phase fails or if recovery is required. Preserve the work directory as evidence before restoring the snapshot.
