# Windows driver deployment and mixed application packages

RelaxPack consumes published files. Product-specific driver identities, migration rules and application build choices live in the consuming repository. The native installer remains independent of the application runtime.

## Delivery stages

1. Let product packaging scripts invoke a precompiled CLI executable, a managed CLI DLL, or a complete tools bundle. Preserve input receipts and revision checks. Keep driver-bearing recipes gated.
2. Extend the existing runtime requirement model with component ownership. Resolve selection before prerequisite checks and use the receipt selection for maintenance. Keep existing unscoped requirements as base requirements. Report unresolved artifact classification separately from packages with a known bundled runtime. Surface the resolved prerequisites in Studio and deployment plans.
3. Add declarations and preflight for machine-scope driver packages. Each declaration identifies an INF, associated package files and optional component. A ROOT device is explicitly declared by hardware ID. Validate that all required files are selected together. Show privileges, device creation and reboot effects in the plan.
4. Integrate owned driver operations and recovery with the installer. Release the driver path only after mock coverage and dedicated VM validation. Replace RelaxDesk's driver-bearing Host guard only after the equivalent machine-scope recipe passes migration and lifecycle tests.

Use `runtimeRequirements[].component` to associate a prerequisite with an optional component. Omit the field for base requirements. Installation resolves defaults, recorded selections or explicit selections before checking runtimes. Repair uses the recorded selection. Equal selected requirements share a single check. Distinct versions or policies remain independent because each application may have different compatibility rules.

## Trust and platform boundary

For RelaxDesk's standard role ZIPs, run `scripts/package-installers.ps1 -RoleDirectory build/roles -OutputDirectory build/installers -ToolsDirectory PATH`. The directory contains `cli/RelaxPack.Cli.exe` and the bundled engine. Use `-Cli PATH -Engine PATH` to pin a specific CLI and engine. The driver-bearing recipe keeps its existing rejection until lifecycle acceptance.

Reuse MachineInstall for elevation, the protected directory, ACL checks and the transaction lock. Reject driver declarations in a user-scope package. Resolve package paths inside verified staging, identify the architecture-specific INF and catalog using Windows metadata, and verify catalog trust and package-member digests before changing driver state. Match x64 or ARM64 and let Windows enforce its PnP signature policy. Runtime prerequisites continue to use DotNetRuntime. Runtime installation and downloads require a separate feature.

Evaluate the existing consumer SetupAPI implementation for transferable API calls and ownership lessons. Use a small injectable Windows driver-store adapter. Verify INF class, provider, version and hardware IDs before effectful calls. Support staging independently of binding. For root creation, track the exact new instance, and forbid adopting an existing instance solely because it has the requested hardware ID.

The read-only driver inspection command validates the INF through SetupAPI and checks explicitly declared members against the same catalog with the Windows SHA-256 driver trust policy. It checks each listed SYS image's PE machine. The report covers the explicit list. The installer must still verify that the INF's resolved file references are covered, match the effective target platform, and reside in protected staging before using this check for deployment.

The machine-scope `drivers` configuration is available in the project schema and Studio. Each declaration specifies an ID, INF and catalog installation destinations, architecture, mode (`store`, `pnp`, or `root`), member paths relative to the INF, and an optional component. PnP and root modes require a hardware ID. Each required file must be mapped to the declaration's component or, for a base declaration, to the base payload. Plans report selected drivers and a deployment blocker while the lifecycle engine is under development. Normal compilation rejects driver declarations before creating an output directory.

For VM acceptance preparation, use `compile PROJECT [ENGINE] OUTPUT --driver-validation-only` with Bootstrapper 0.1.3 or later and the matching architecture. This creates a distinct unsigned `-DriverValidation.exe` that carries the declarations for `inspect --package`. It requires an unused machine product location. When run with an authorized administrator token, it uses the protected machine container and checks selected driver signatures and the exact catalog in the verified staging tree. It then exits with code 4 and a verification diagnostic so tooling cannot confuse it with a successful install. This path can create an empty protected product container. Driver Store and product installation state are untouched.

## Recovery contract

Persist intent before each external operation in the protected product container. Record driver package identity, version, published INF, hardware ID, device instance ID, ownership and pending operation. Outcomes distinguish Success, AlreadyInstalled, RebootRequired, Failed and RecoveryRequired. Treat a pre-existing store entry as shared by default. A retry first reconciles observed state with the recorded intent. If ownership or the result is ambiguous, preserve records and report RecoveryRequired.

The Driver Store transaction coordinator persists staging and removal intent with an atomic journal replacement. Its injectable store contract can distinguish an existing package from a new owned entry, confirm that a required reboot has happened, and refuse removal of an entry that is shared or in use. A stage interrupted before the ownership receipt was saved retains its journal and returns RecoveryRequired if the package is now present. Run the independent model tests with `RelaxPack.Tests --driver-store-tests WORK_DIRECTORY`. The installer must provide the protected journal location and product lock when wiring the native adapter. Device ownership and upgrades remain separate from this store-only coordinator.

The Windows adapter identifies packages by a SHA-256 digest of the paired INF and catalog hashes, the INF version, and the native architecture. `inspect --driver-store INF x64|arm64 MEMBER...` returns the matching published INF or a null value after checking the supplied signature and members. Native stage requests no overwrite, and a concurrent or existing publication remains shared. Native removal requires an explicit exclusive ownership decision, rechecks the published mapping, and passes zero removal flags so Windows enforces device usage.

For dedicated-VM testing, `compile PROJECT [ENGINE] OUTPUT --driver-store-deployment` opts into store-mode publication with Bootstrapper 0.1.4 or later. Each driver must occupy its own directory with exactly the declared files and must have no `CopyINF` directive. Windows applies its package policy when copying the INF. Setup verifies driver files before committing the application tree, then journals and attempts publication before reporting success. A failed or ambiguous publication preserves the active receipt and any backup. Retry reconciles the same driver identity. Application upgrades can keep the same driver bytes. Replacing or dropping a declared driver is gated.

Uninstall detaches shared entries from the product receipt without deleting their store files. Uninstall of a driver staged by this product currently reports RecoveryRequired and preserves application and recovery files when the driver is still present. The product-wide exclusivity decision, native removal, and PnP and ROOT device transitions are pending VM acceptance. The normal compile command and the RelaxDesk driver-bearing recipe keep their release gates.

During uninstall, reconcile driver operations before removing maintenance files and keep the worker and journal until pending reboots are confirmed. Never force-delete a driver package still used by other devices. Record the prior package and binding before upgrades. An ambiguous rollback leaves recoverable state and an error result. Generic external actions remain independent.

## Release evidence

Validate standard Viewer and Host framework-dependent and self-contained packages, plus both driver-bearing Host variants. Host service and elevated input retain self-contained deployment. Record file count, compressed size, runtime and native dependency footprint, installed bytes, and engine size and startup timing. Compare engine measurements using the same architecture, build flags and test machine.

Use mocks for ownership, access failures, retries, reboot and version conflicts. Use a disposable elevated Windows VM for real signed driver acquisition, device creation, rejection of invalid signatures, upgrade, uninstall and post-reboot confirmation. Keep Inno for the driver-bearing Host until migration has been verified. Confirm current-user packages and independent Host/Viewer uninstall remain unaffected.

Local Windows x64 baseline for the RuntimeRequirements change, using the Native AOT Release engine without debug symbols and 21 interleaved warm `--version` samples per build. The preceding UI engine measured 5,171,200 bytes and 13.72 ms median startup (12.57–19.71 ms). The component-runtime engine measured 5,178,880 bytes and 13.42 ms (12.18–16.28 ms). The size increased by 7,680 bytes. This measurement covers process startup and version output.

Using the same x64 build settings and sample count, the driver-validation engine measured 5,260,288 bytes, 81,408 bytes larger than the component-runtime engine. In this paired run, median startup was 12.19 ms (11.80–13.23 ms), versus 12.69 ms (11.82–17.58 ms) for the component-runtime engine. This is a version-command smoke measurement rather than an installation or driver benchmark.

The subsequent x64 store-publication build measured 5,425,152 bytes, an increase of 164,864 bytes from the validation build. In 21 paired warm `--version` samples per build, median startup was 12.87 ms (12.17–13.36 ms), versus 13.02 ms (12.18–30.71 ms) for the validation build.
