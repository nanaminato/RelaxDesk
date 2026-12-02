# Architecture and status

Studio and CLI depend on Compiler, Core, and optional DotNet integration. Windows implements the engine's file transaction. Bootstrapper handles arguments, integrity checks, localized prompts, and progress output. Core provides the same path rules and generated JSON serializers for the compiler and engine.

The compiler writes a deterministic Deflate archive for fixed inputs and engine bytes. It appends the archive and a length/SHA-256/magic footer to the PE. For signed output, the footer ends at the start of the PE certificate table. The footer and file hashes detect corruption. The Windows Authenticode policy establishes publisher trust when a valid trusted signature is present. Signing runs on the completed installer before checksums are written.

Native AOT x64 is the default engine because a working native executable was substantially smaller than the compressed self-contained .NET fallback. The latter remains an experimentally verified packaging option but extracts native components at startup. Studio's WPF dependencies are separate from both engines. ARM64 requires separate publishing and Windows acceptance.

## Implemented operations

| Operation | Permissions | Failure and recovery |
| --- | --- | --- |
| Extract and verify | Write access to the selected local directory's parent | Extracts into a sibling staging directory and checks every digest before replacing anything. |
| Fresh install | Same | Publishes the staged tree by a same-volume directory rename. The target must be unused. |
| Upgrade or reinstall | Same | Verifies the existing receipt and files, probes whether Windows allows existing owned files to be opened for writing before replacement, and retains a sibling backup. If Windows integration fails before post-install actions, Setup attempts to revert owned services, registry values and shortcuts, then restore the old tree. If rollback fails, Setup keeps the transaction directories for recovery. |
| Repair | Same | The installed version's package restores missing files. Modified files require manual review. |
| Uninstall | Same | Requires a matching ownership receipt and verified files. Locks, modifications and unexpected files stop removal. The standalone engine accepts the product ID and absolute destination for user installs. For machine installs it requires an elevated token and derives the destination from the product ID. A same-volume rename to a distinct removal directory commits uninstall. The engine can resume verified cleanup and restore a verified old tree when an upgrade stopped before replacing it. Conflicting transaction directories stop removal. |
| Optional log | Write access to the specified external path | Creates a new log and records stage messages and errors. |
| .NET prerequisites | Read access to standard system .NET directories | Rejects install or repair before changing the installation tree if a declared framework and architecture are missing. Uninstall skips the check. |
| Per-user shortcuts | Write access to the user's Desktop and Programs folders | The optional `group` field places a `startMenu` shortcut in a single folder under Programs. Uninstall removes the owned link and leaves the group folder and its remaining contents. Requires receipt ownership before accepting an existing link, even when its bytes match the desired link. Rechecks after pre-install actions and before committing the application tree. Interrupted upgrade and uninstall resume from their receipts. Reinstall or repair retries shortcut creation after an interrupted fresh install. |
| Per-user registry strings | Write access to selected keys under HKCU Software | Verifies existing values against their receipts before the application tree rename. On interruption, retry to reconcile values after commit. Uninstall removes matching owned values. |
| Per-user Installed Apps registration | Non-elevated write access to HKCU and the LocalAppData engine cache | With project setting `registerInstalledApp` or Setup flag `--register-app`, publishes display metadata and quiet and interactive uninstall commands. The receipt tracks these registry values. Uninstall removes matching values, and the cached executable remains available for reuse. |
| Machine Installed Apps registration | Administrator access to the product's HKLM uninstall key and Program Files container | The receipt can manage only the six registration values for the matching product. The uninstaller runs from the protected sibling cache and removes matching registry values. |
| Per-user environment variables | Write access to HKCU Environment | Uses the same ownership and recovery rules as registry strings. A best-effort Windows notification asks the shell to reload the environment after reconciliation. |
| Authorized external actions | Execute required packaged files with Setup's current token | Pre-action failure stops file commit. Post-action failure is reported after commit. Automatic recovery skips actions. Setup cannot undo external side effects. |
| Machine-scope files | Administrator token with a trusted default owner and protected Program Files permissions | Uses the existing same-volume staging and recovery inside a dedicated ACL-protected container. Setup rejects user-scope operations in a machine package. |
| Machine-scope services | Administrator access to the local Service Control Manager | Reconciles owned manual-start LocalService registrations after file commit. Stops before replacement if a registered service is running or its managed settings diverge. Interrupted work retries from the package or retained receipt. |

Cancel during staged extraction with Ctrl+C or the graphical progress window. The graphical extraction bar reports uncompressed bytes copied and keeps updating within a single large file. File verification and the final commit follow extraction. Recovery handles interrupted rename and ordinary partial backup cleanup. Process kill during staging can leave an orphan named `.relaxpack-stage-<id>`. Windows launch/file locks and custom install directory behavior must be tested on every supported OS. Reparse checks are path based and assume the parent has no hostile concurrent writers. Machine scope confines mutations to a dedicated Program Files container under a checked ACL and rejects pre-existing files or folders with untrusted owner or write permissions.

### Installed uninstaller process

The bundle can recover an unsigned engine from its validated PE prefix without a second compressed engine entry. The prefix includes up to seven alignment bytes. The acceptance harness runs the recovered executable and uses it for receipt-based uninstall. Signed Setup files are rejected by this extraction path because removing the package overlay would invalidate Authenticode.

On Windows build 26300, a local workspace test copied a Windows executable, launched it, and renamed the image while it was still running. Both ordinary file deletion and `SetFileInformationByHandle` with `FileDispositionInfoEx`, DELETE access, and POSIX delete flags returned access denied while the image was mapped. The result applies to the tested workspace and OS. A launcher placed inside the installation must exit before a worker outside the installation can remove and verify its image. The launcher and worker also need a way to report the actual uninstall exit status for silent deployment. See [Windows file disposition flags](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-_file_disposition_information_ex).

## Release gates still open

- Elevated machine-scope and interactive UAC acceptance on clean Windows 10/11 Home. Graphical Settings acceptance is still open.
- Other registry value types, machine-scope shell and registry integration, and PATH merging. Elevated service lifecycle, restart and local account compatibility need real SCM acceptance. Per-user registry and shortcut deployment use forward recovery after application commit. Desktop and Start-menu folder redirection changes during an existing installation remain unverified. Optional file components support CLI selection, localized graphical prompts and a recorded selection for upgrade and repair.
- A full installation wizard and package-specific visual assets. The Bootstrapper supports localized titles and descriptions, a scrollable localized license dialog, native confirmation, cancellable progress during staging, and result dialogs, plus console interaction and silent operation.
- Studio's tabs, forms, help, table headers, confirmation prompts and application-level diagnostics support English, Simplified Chinese, Traditional Chinese and Japanese. Underlying SDK, compiler and operating system messages retain their original wording. The selection follows the UI culture or `RELAXPACK_LANGUAGE` at launch, can be changed for the session, and is forwarded to the built installer's preview.
- Prerequisite inference for custom runtime policies or embedded runtime configuration, custom .NET runtime locations, and a broader publish compatibility matrix.
- Authenticode acceptance with a trusted release certificate and timestamp service, and complete interruption/power-loss coverage.
- Matched Inno Setup comparison, full application role packages and Windows 10/11 Home validation. Keep existing releases on their existing recipe until parity is verified.

## Studio desktop acceptance

On Windows x64 build 26300, Studio imported a plain payload directory, enabled current-user Installed Apps registration, selected smallest-output compression, saved the project, and built Setup.exe from the Build tab. The CLI validated the saved JSON and built the same project using the same Native AOT engine. Both installers had SHA-256 `12FEE09E9EA274738A953E998F5EC179AC9B37419B0C736FE020D26B923C3281`.

For .NET import, Studio opened a two-project `.slnx`, selected the second project, and saved its metadata and relative publish source. The CLI compiled the saved project and the resulting installer installed, ran, and uninstalled the selected console application. The legacy `.sln` filter and signing controls still need separate desktop checks.
