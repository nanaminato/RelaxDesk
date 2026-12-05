# RelaxPack 0.1

RelaxPack builds a standalone Windows Setup.exe and an optional portable ZIP from one or more file directories. The CLI is the primary automation interface. The CLI and optional WPF Studio share the JSON project model and compiler. Start with [the plain-files project](examples/files/project.json) or an existing publish directory.

## Windows tools bundle

Extract the `relaxpack-tools-win-x64` or `relaxpack-tools-win-arm64` CI artifact for your Windows architecture and keep its folders together. Open `studio/RelaxPack.Studio.exe`, open `example/project.json`, and select **Build setup** on the Build tab. Studio detects the adjacent engine and defaults to `%LOCALAPPDATA%/RelaxPack/Builds`. Use **Browse** to choose a different output folder or enter a relative path from the project directory. Install the matching architecture of .NET 11 Runtime for the default CLI, or .NET 11 Desktop Runtime for Studio. The bundle includes the native Bootstrapper.

```powershell
.\cli\RelaxPack.Cli.exe compile example/project.json example-output
.\studio\RelaxPack.Studio.exe example/project.json
```

To assemble the x64 bundle from source, run `./publish-engine.ps1` and then `./publish-tools.ps1`. For ARM64, pass `-Runtime win-arm64` to both scripts. Pass `-SelfContained` to `publish-tools.ps1` or select `publish_self_contained` when manually running the Windows workflow to build an optional bundle with the runtime included. These bundles use the `-self-contained` suffix. Earlier self-contained bundles passed compilation, inspection, silent installation and uninstall on both architectures. [Verified bundles](https://github.com/nanaminato/RelaxDesk/actions/runs/47107583474#artifacts)

In Studio, **Import folder** uses existing built files. **Import runtime requirements** reads supported .NET requirements from a selected EXE and its adjacent runtime configuration.

Use the language selector to choose a Studio language or **System language**. Studio remembers the selection across restarts. The `RELAXPACK_LANGUAGE` environment variable overrides the startup selection for that process.

The built-in language catalogs live in `src/RelaxPack.Localization/Locales` and `src/RelaxPack.Studio/Locales`. Each language has its own JSON file. The build embeds the catalogs, and Setup.exe carries its built-in languages without sidecar files. Run `./verify-locales.ps1` to check keys and format placeholders before publishing.

The first CI bundle was downloaded and extracted to a Windows Home directory with spaces. Its CLI built the included example, and the generated setup passed silent install and uninstall. CI artifacts are retained for 14 days. [Windows tools workflow](https://github.com/nanaminato/RelaxDesk/actions/workflows/relaxpack-windows.yml)

On Windows Home x64, Studio from a standalone bundle in a path with spaces opened the bundled example, detected the adjacent engine, and produced Setup.exe, a portable ZIP and a checksum manifest. The bundled CLI produced identical SHA-256 values for all three artifacts. The Studio-built installer passed silent installation and uninstall.

## Publish and verify a tools bundle

Run these commands from the RelaxPack source directory in PowerShell 7. Build and publish require the pinned .NET SDK and Windows C++ build tools for Native AOT.

```powershell
./publish-engine.ps1 -Runtime win-x64 -Output out/engine
./publish-tools.ps1 -Runtime win-x64 -Engine out/engine/RelaxPack.Bootstrapper.exe -OutputDirectory out/tools-win-x64
./verify-tools.ps1 -Bundle out/tools-win-x64 -Architecture x64 -OutputDirectory out/tools-smoke
```

For ARM64, use `win-arm64` for both publish commands and `arm64` for verification. For a self-contained tools bundle, pass `-SelfContained` to both `publish-tools.ps1` and `verify-tools.ps1`. Give bundle and smoke-test runs fresh output directories. The engine script resolves relative `-Output` paths from the RelaxPack source directory. The bundle script resolves explicit paths from the caller's directory.

| Stage or error | Where to look |
| --- | --- |
| Native AOT bootstrapper publish | `publish-engine.ps1` and the preceding `dotnet publish` output. For toolchain errors, check the pinned SDK, MSVC toolset and Windows SDK for the target architecture. |
| Bootstrapper missing or PE machine mismatch | Check the file from the first command and match `-Engine` and `-Runtime` in the second. |
| CLI or Studio publish | The stage heading names the project and destination. Read the first restore or build error for that project. |
| Bundle assembly | Check `engine/RelaxPack.Bootstrapper.exe`, `example/` and `SKILL.md` in the bundle. The CLI discovers the engine relative to its folder. |
| Tools smoke test | Run `verify-tools.ps1` with the same architecture and runtime bundling mode. Check the named failing assertion and the project or Setup under the smoke-test output directory. |

## Build and run

From this directory on Windows, use stable .NET SDK 11.0.100 and Visual Studio Build Tools with the C++ desktop workload and Windows SDK for Native AOT.

```powershell
dotnet build RelaxPack.slnx -c Release
.\publish-engine.ps1
$cli = 'src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll'
dotnet $cli validate examples/files/project.json
dotnet $cli plan examples/files/project.json
dotnet $cli compile examples/files/project.json out/engine/RelaxPack.Bootstrapper.exe out/example
.\out\example\Example.PlainFiles-1.0-Setup.exe --silent --directory "$PWD/out/example-install"
.\out\example\Example.PlainFiles-1.0-Setup.exe --silent --directory "$PWD/out/example-install" --uninstall
dotnet src/RelaxPack.Tests/bin/Release/net11.0/RelaxPack.Tests.dll out/engine/RelaxPack.Bootstrapper.exe out/tests
dotnet run --project src/RelaxPack.Studio -c Release
```

Run from a fresh output directory each time. The installer matches an installed application's receipt by ID and operates at the same directory. Keep the matching Setup.exe for repair. Apps should store mutable user data in a separate user-data directory. If unexpected or modified files appear inside the install root, the engine stops and preserves them.

Before staging an install, upgrade, or repair, Setup compares the selected uncompressed payload size with free space on the destination volume. The check is a lower bound. File-system allocation, receipts, and concurrent writes can still affect available space.

Set `compression` in project JSON or use **Payload compression** in Studio. The default `optimal` uses balanced per-file Deflate. Choose `fastest` to favor build time, `smallestSize` for tighter per-file Deflate, or `none` to store files without compression.

For release builds, opt into `"compression": "solidBrotli"` with Bootstrapper 0.1.9 or later. Setup stores one streaming Brotli payload for the base installation and one per component. It verifies the bundled payload checksum as usual, then decompresses only the selected groups and checks each file's SHA-256 before committing the installation. Current tools and Setup can still read format 1 packages. Solid packages use format 2 and require current tools for inspection. Installed receipts keep format 1. The optional portable ZIP uses standard per-file Deflate at the default level when Setup uses solid Brotli.

`"compression": "solidBrotliDedup"` requires Bootstrapper 0.1.10 or later and uses package format 3. Within each group the compiler stores the first file for each length and SHA-256 pair and confirms later matches byte for byte. Setup recreates every path as an independent file, verifies it in the staging area, and retains the same receipt and transaction behavior. Each component carries its own contents, so Setup opens only the base and selected component streams. The optional portable ZIP contains each full file in standard Deflate form. Format 1 and 2 packages remain readable.

If the original Setup.exe is unavailable, a standard Windows user can uninstall a user-scoped copy with the standalone published engine. Supply the product ID and absolute installation path. The engine uses the receipt in that directory to determine ownership and to resume interrupted removal.

```powershell
.\RelaxPack.Bootstrapper.exe --uninstall-receipt --product-id Example.PlainFiles --directory "$PWD/out/example-install" --silent
```

For a machine-scoped installation, run the standalone engine from an administrator terminal. This command resolves the fixed Program Files path from the product ID and verifies the protected installation container before opening the receipt.

```powershell
.\RelaxPack.Bootstrapper.exe --uninstall-machine-receipt --product-id Example.Service --silent
```

Set `"registerInstalledApp": true` or enable **Register in Windows Installed Apps** in Studio. Setup applies the setting on install, upgrade and repair. The `--register-app` switch enables registration for a single Setup invocation. User scope writes HKCU and caches the engine in `%LOCALAPPDATA%/RelaxPack/Uninstallers`. Machine scope requires elevation, writes the product's HKLM uninstall entry and caches the executable beside the application in the protected Program Files product container. The machine interactive uninstall command requests UAC if needed. The quiet command requires an already elevated process.

Set `installedAppIcon` to the case-matching destination of a required `.exe` or `.ico` file to set the Installed Apps icon. This setting requires `registerInstalledApp` and the icon is recorded and removed with the other owned registration values. The separate `icon` field sets the icon embedded in the Setup executable.

Uninstall can remove the application after the original Setup.exe is gone. Unsigned packages cache just the engine. Signed packages cache the complete setup to preserve its signature. An install or repair that finds the same cached image verifies its SHA-256 and reuses it without writing a duplicate temporary copy. The Installed Apps size estimate counts the selected payload, rounded up to KiB. The engine removes the owned registration values during uninstall. Cached executables are retained for reuse and currently have no automatic cleanup.

Studio edits product metadata and sources, switches between forms and JSON, can import published files and static .NET runtime requirements, previews the file plan, and builds with a published bootstrapper.

When the Studio output directory already exists, Build creates a new child directory for the build. Earlier artifacts remain available and Open output opens the latest successful build for the selected project and output path.

When you save a project JSON inside a source directory, Studio adds an exclusion for that file to the affected mappings. Save As also rebases the sources and installer icon relative to the new project path.

On Windows x64, Studio was launched from the Release build and used to open a fixture, edit its product name, and cancel the unsaved-changes prompt when starting a new project. Cancelling Save As also retained the edit and project path. Save then wrote the update to the current JSON, which passed CLI validation. Two successive Build clicks left two byte-identical installers in distinct directories, both verified with `inspect --package`. A completed graphical preview used an unsaved product name, showed the file and shortcut counts, and removed its temporary package on exit. The saved JSON and installation target were unchanged.

Studio's Recent menu lists up to ten recently opened or saved project paths. The list is stored locally per Windows user.

On Windows Home, Save As wrote the fixture to a different directory and switched Studio to the new project. CLI validation accepted the saved JSON and the CLI plan resolved the rebased relative source path to the original payload file.

After building, use **Preview built setup** to open the generated installer's introduction, license, path editor, and component prompts as configured. The preview exits before staging and does not modify the installation. To preview a different language, run `Setup.exe --preview --language ja-JP`. With `--silent --preview`, setup validates its embedded manifest and exits without opening windows or performing any installation.

See the [Agent packaging skill](skills/relaxpack/SKILL.md) for a minimal CLI workflow and the [artifact packaging design](docs/ARTIFACT-PACKAGING.md) for the migration plan.

## CLI contract

Run `relaxpack --help` to list commands or `relaxpack plan --help` for a command's accepted forms.

| Command | Arguments |
| --- | --- |
| `init` | `PROJECT DIRECTORY [ID NAME VERSION PUBLISHER] [--entry EXE]` |
| `inspect` | `--package SETUP_EXE`, or `--runtime-requirements APP_EXE` |
| `validate` | `PROJECT` |
| `plan` | `PROJECT` or `--deployment PROJECT [--components ID,ID]` |
| `compile` | `PROJECT [ENGINE_EXE] NEW_OUTPUT_DIRECTORY` |
| `capabilities`, `schema`, `version` | No arguments |

Successful operations write JSON to stdout except help. Errors use stderr and return 2 for usage, 3 for invalid data, or 4 for I/O, catalog or engine discovery failures. CLI language selection uses the current UI culture, then `RELAXPACK_LANGUAGE` if set, then an explicit `--language TAG` if supplied. Global language options go before the command. Pass `--language-file PATH` to override individual messages from a JSON object such as `{"ready":"Ready to package."}`. Missing entries use the selected built-in language. An invalid catalog returns `INVALID_LANGUAGE_FILE`. JSON field names, codes and exit statuses are invariant, and underlying validation and operating system diagnostics retain their original language. Build or publish the application upstream, then pass its output directory to RelaxPack.

`inspect --package` reads a Setup.exe without executing it. It verifies the embedded archive and each file digest and reports the manifest, executable SHA-256, PE certificate table presence, and `engineArchitecture` from the executable header. The architecture describes Setup.exe. Check the manifest's runtime requirements separately for the installed application. Use SignTool to verify publisher trust.

For a downloaded installer, add `--sha256 HEX` with the expected digest from the publisher's checksum manifest. The CLI verifies the executable digest before opening the payload. A mismatch returns exit code 4 and the locale-independent code `PACKAGE_SHA256_MISMATCH` on stderr.

With only a project path and source directory, `init` uses the directory name as the product name and, when valid, the product ID. Otherwise it starts with `Example.Product`. Review the ID, version `1.0`, and publisher `Unspecified` before distributing a package. Supply all four metadata arguments to set them up front. If the new project JSON is inside the source directory, `init` adds an exclusion for that file. Choose an output directory outside the source.

Successful `compile` output includes `artifacts`, the ordered list of output paths, and `artifactDetails`, which gives each artifact's absolute `path`, size in `bytes`, and lowercase `sha256`. This includes `SHA256SUMS.txt` itself as well as the installer and any portable ZIP.

For JSON parse and deserialization errors, the CLI sends `INVALID_PROJECT` to stderr with a `diagnostic` object. Its `path` is the JSON property path, and `line` and `byteColumn` are one-based UTF-8 positions. A coordinate may be `null` if the parser could not determine it. Use these fields to locate errors independently of the message text.

Semantic validation reports `diagnostic.path` for schema version, metadata, source mappings, deployment settings, components, localized content and runtime requirements where a field can be identified. Conflicting file mappings identify the source entry that introduced the overlap. Semantic errors leave `line` and `byteColumn` as `null`.

`inspect --runtime-requirements` reads the Windows apphost architecture and adjacent or bundled runtime configuration without executing the app or invoking MSBuild. It emits a JSON array of supported framework requirements or `null` when it cannot infer external requirements. Use `inspect --deployment EXE` for the deployment type, executable architecture, single-file flag, runtime requirements and diagnostic code. Studio inspects top-level executables when importing a published directory.

When `init --entry EXE` succeeds with unconfirmed runtime metadata, its JSON output includes a `warnings` array with the diagnostic code and the entry path. In Studio, **Scan package applications** on the Runtime page scans the executable files mapped by the current project, applies source filters, and assigns inferred requirements to the same components as their applications. It adds newly detected requirements to the existing declarations. Review the results after replacing or removing an application.

For a managed executable declaring a .NET Framework target, inspection reports `net-framework` and its declared `targetFramework`. The `LEGACY_FRAMEWORK_RUNTIME_NOT_CHECKED` diagnostic indicates that the package can carry the application while Setup's runtime prerequisite check covers modern .NET frameworks. The Windows verification suite packages and runs the legacy framework example.

On Windows, `inspect --driver-inf PATH` reads an INF's `DriverVer` and asks SetupAPI to verify its signature against the associated catalog. The result reports the local INF and catalog paths, version, signer and inspector architecture. Verification failures return `DRIVER_INF_INVALID` with exit code 4. This read-only preflight covers the INF signature. Driver package member verification and deployment are separate stages described in the [driver deployment design](docs/DRIVER-AND-RUNTIME-DEPLOYMENT.md).

Run `inspect --driver-package INF x64|arm64 MEMBER [MEMBER ...]` to verify explicitly listed package members against that catalog using native SHA-256 driver trust verification. Supply paths relative to the INF and include at least one SYS. Each listed SYS must match the requested architecture. Failure returns `DRIVER_PACKAGE_INVALID` with exit code 4. This check reports the verified members. Deployment requires separate validation that the input list covers all files referenced by the INF.

Run `inspect --driver-store INF x64|arm64 MEMBER [MEMBER ...]` on a matching native Windows installation to perform the same checks and look up the package in Driver Store. The JSON result contains the package identity and a published INF name or null. Inspection failures return `DRIVER_STORE_INSPECTION_FAILED` with exit code 4.

Use `inspect --driver-root-package INF x64|arm64 HARDWARE_ID MEMBER [MEMBER ...]` to verify a ROOT package on native Windows of the target architecture. It also asks SetupAPI for the effective INF model section and checks that the requested ID is a primary hardware ID in that section. Setup repeats the check in protected staging and before creating the ROOT device.

On Windows, `inspect --driver-device INSTANCE_ID` returns the current driver binding and hardware IDs for one device, or JSON null if the instance is absent. Use `inspect --driver-hardware HARDWARE_ID` to list exact hardware ID matches, including retained non-present instances. The command preserves multiple matches. Read failures return `DRIVER_DEVICE_INSPECTION_FAILED` with exit code 4.

`inspect --driver-installation PRODUCT_ID` reports a machine installation's receipt state, backup presence, selected device instances, journal phase, pending restart and current bindings. It also looks up the verified package in Driver Store without creating files or installing drivers. Use an elevated terminal for an existing protected installation. An absent product returns `not-installed`. If the package files cannot be verified for a Store lookup, that driver's `storeDiagnostic` records the failure while the device and journal observations remain available.

Use `compile PROJECT [ENGINE] OUTPUT --driver-validation-only` to prepare a distinct driver validation executable for a dedicated VM. It requires a matching Bootstrapper 0.1.3 or later, machine scope, and an unused product installation path. See the [driver deployment design](docs/DRIVER-AND-RUNTIME-DEPLOYMENT.md) for the validation result and current deployment gate.

For a dedicated VM, `--driver-store-deployment` opts into store-mode publication with Bootstrapper 0.1.7 or later. See the design for the restricted driver directory, retry behavior, and shared ownership rules.

On a dedicated VM, `--driver-device-deployment` opts into PnP or ROOT device operations with Bootstrapper 0.1.8 or later. If Setup returns 3010, restart Windows and run the same operation again to verify the pending binding. Normal product builds keep the driver deployment gate.

`plan --deployment` reports the files selected for a fresh install, their combined uncompressed length in `payloadBytes`, the destination template, prerequisites, and operation access and failure behavior. The size describes the selected source files at planning time. It reads project files without running setup or changing installation state. The existing `plan PROJECT` continues to list every file mapping in the package.

For a driver project, `driverCompileOption` reports the explicit deployment option for the complete package. The selected driver entries describe Store staging and the device effects of their modes. Operations show signature verification before file replacement, publication after file commit, and driver removal before deleting maintenance files. The preview uses the supplied component selection and does not read an installed product's receipt.

Studio's Drivers page provides the supported architecture and deployment mode choices and opens the same deployment plan. Save the project and use the displayed compile option in the CLI when preparing a driver package for a dedicated Windows VM.

`registryTargets` lists the hive, key, value name, and Windows type for declared registry values and user environment variables. An empty value name means the default value. Studio's deployment preview displays these targets, and the CLI continues to include the original `registry` and `environmentVariables` declarations. Windows Installed Apps registration is reported separately in `installedApp`.

When applicable, `operations` includes `authorize-machine-installation`, `accept-license`, and `offer-launch`. These entries describe which phases require an administrator token or license consent, and when a non-elevated graphical installer can offer to open the installed application.

Every operation that changes an installation takes an exclusive transaction lock. The plan also lists recovery of interrupted transactions. For declared external actions, `authorize-external-actions` identifies the operations that request consent or need `--allow-actions` in silent mode. Repair does not run external actions. Inspect `externalActions` for the failure behavior of each declared program.

The `installedApp` field in a deployment plan reports the registry hive, uninstall key, and optional icon destination when the project enables Installed Apps registration. It is `null` when registration is disabled in the project.

A shortcut can reference a declared component through its `component` field. A desktop shortcut can therefore be optional even when its executable is required. The deployment plan and Setup both honor component selection. Silent callers can select components with `--components`, and Setup records the selection for repair and subsequent upgrades.

Set `launchAfterInstall` to the destination of a required `.exe` to offer an **Open application** button after a successful graphical user install or upgrade. Setup offers this choice only from a non-elevated session and verifies the installed executable before launching. The graphical preview shows the button and explains that the application stays closed. Silent deployment, repair, and uninstall also leave the application closed.

Launch acceptance covers a verified executable and a modified executable in a standard-user session, and verifies refusal on the elevated Windows runner. The hosted run also exercised Windows Service Control Manager using the elevated token. [Windows acceptance](https://github.com/nanaminato/RelaxDesk/actions/runs/47003498499)

## Sign a package

Compile with an unsigned bootstrapper and optionally pass signing options on the command line. Studio exposes the same options on its Build tab. Use the Windows SDK SignTool and a code-signing certificate with an accessible private key in the current user's Personal store. The thumbprint identifies the certificate. SignTool uses SHA-256 for the file digest and optional RFC 3161 timestamp digest.

```powershell
dotnet $cli compile project.json out/engine/RelaxPack.Bootstrapper.exe out/signed `
    --sign-tool $signTool --certificate $thumbprint --timestamp $timestampUrl
& $signTool verify /pa /v out/signed/Example.PlainFiles-1.0-Setup.exe
```

Omit `--timestamp` for offline signing. Verify the release signature with the Windows Authenticode policy before distribution. RelaxPack publishes checksums after signing and discards staged outputs if SignTool fails. Signing credentials and tool paths are build inputs supplied explicitly by the developer.

`Setup.exe` accepts `--silent`, `--gui`, `--directory PATH`, `--repair`, `--uninstall`, `--log NEW_FILE`, `--language TAG` and `--language-file FILE`. Opening Setup.exe without arguments and without redirected input shows native Windows confirmation and result dialogs. Use `--gui` with explicit options or `--silent` for automation. English, Simplified Chinese, Traditional Chinese and Japanese are available for top-level prompts and Studio forms. Detailed engine errors and Studio diagnostics currently use English. An external catalog is a JSON object mapping keys such as `confirmGui`, `complete` and `failed` to strings. Exit codes are 0 for success, 2 for usage, 4 for errors and 5 for cancellation.

When a log is open, Setup records a language-independent `RESULT SUCCESS`, `RESULT FAILED`, or `RESULT CANCELLED` line with its exit code. Failures record the exception type and HRESULT, the display message, and the original diagnostic when it differs. The log is opened after the initial argument, package and confirmation checks. Early exits and interrupted processes can leave no result line, so automation should also read the process exit code.

Setup requires the requested new log file to open before deployment begins. If the log becomes unwritable during the operation, Setup warns once on standard error and continues the transaction. The log can be incomplete, and the process exit code still reports the deployment outcome.

To ship a custom installer language, use Studio's **Installer messages** tab or set `installerCatalogs` in project JSON. Enter one row per language and message key in Studio. For example, this entry adds a French completion message to Setup.exe.

```json
"installerCatalogs": [
  { "language": "fr", "messages": { "complete": "Opération terminée." } }
]
```

Setup looks up embedded messages by exact language tag, progressively shorter parent tags and the matching built-in language tag. Built-in strings in the resolved language fill missing entries. In user scope an explicit external catalog takes precedence over embedded messages. Project branding, component descriptions and licenses additionally fall back to `en-US` when needed.

The graphical installer offers a language selector with the built-in choices and tags supplied by the project. The initial selection follows Windows. Pass `--language TAG` to choose in advance. Silent mode skips the dialog.

Studio builds a temporary unsigned preview from the current editor contents using the selected bootstrapper and removes the preview artifacts when Setup exits. Preview uses its own temporary directory and requires no release output directory. The graphical preview reports the selected components and the number of files and shortcuts that Setup would install. Both graphical and silent preview validate component IDs supplied with `--components`.

The Windows x64 plain-files fixture was also exercised with `--preview --gui --language zh-CN`. The confirmation heading and button displayed `预览` and `继续`, then the summary showed one file and zero shortcuts. The process exited without creating the selected installation directory.

The confirmation page shows the publisher, installation scope, destination, and requested version. For an existing installation, Setup reads its receipt to distinguish an upgrade from a same-version installation. For the same version, interactive Setup offers Repair or Reinstall unless an explicit component selection was supplied. The installation transaction still verifies ownership before making changes.

In graphical mode, setup advances the progress bar as it verifies files in staging. Cancel discards the staged files before the final commit. During repair or upgrade, the previous installation stays in place until commit begins.

Confirmation dialogs initially focus **Cancel**. On Windows Home x64, the plain-files installer was opened in graphical mode with a fresh destination. Pressing Enter at the confirmation returned exit code 5 and left the destination absent.

The user-scoped WPF example completed a Simplified Chinese graphical installation on Windows Home x64. **Open application** on the completion page opened the WPF window from the isolated installation directory. The installed executable matched the receipt hash, Setup returned 0, and silent uninstall removed the target directory. This run did not request elevation or register an Installed Apps entry.

To require acceptance of a license, add translations in Studio's Licenses tab or use a `licenses` array with `language` and `text` entries in the project JSON. Include an `en-US` fallback. Setup uses the selected language or the fallback and displays the text before installing or repairing. For a deployment whose terms have already been accepted, supply `--silent --accept-license`. Uninstall never requires license acceptance.

## Project format

Add `shortcuts` in JSON or use Studio's Shortcuts tab. Each entry has a `name` without the `.lnk` extension, a `location` of `desktop` or `startMenu`, and a `target` relative to the installed app. Targets must be packaged executables. Shortcuts for unselected optional components are omitted. Setup records the bytes it places in the current user's shortcut folders and refuses to replace unowned or modified links.

Add `registry` in JSON or use Studio's Registry tab. Entries have a `key` under `Software/`, a `name`, and a string `value`. An empty name sets the default value. By default Setup writes `REG_SZ` under `HKEY_CURRENT_USER` and expands `{installDir}` in the value. Choose `REG_DWORD` in Studio or set `dword: true` in JSON for values between `0` and `4294967295`. Choose `REG_QWORD` or set `qword: true` for values between `0` and `18446744073709551615`. Supply the number as a decimal string and choose only one numeric type. Setup checks both type and value against the receipt, and leaves parent keys and unrelated values in place on uninstall.

`REG_QWORD` requires RelaxPack Bootstrapper 0.1.1 or later. CLI and Studio builds check the Windows executable's version metadata without running it. If the selected engine is older, publish a current engine with `publish-engine.ps1` and select it for the build.

Choose `REG_EXPAND_SZ` in Studio or set `expandString: true` in JSON to preserve references such as `%LOCALAPPDATA%` for Windows to expand when the value is read. This setting requires Bootstrapper 0.1.2 or later and applies to per-user registry entries under `Software/`.

Add `environmentVariables` or use Studio's Environment tab to declare named string values for the current Windows user. Values can include `{installDir}`. Setup tracks these values in its receipt and sends a best-effort Windows environment-change notification after reconciling them. Existing processes keep their inherited environment. This field operates on complete values and does not merge PATH segments. See [Windows user environment behavior](https://learn.microsoft.com/en-us/dotnet/api/System.Environment.SetEnvironmentVariable).

Use Studio's Actions tab or `actions` to declare `preInstall`, `postInstall`, `preUninstall`, or `postUninstall`. The executable must be a required packaged `.exe`. Arguments are passed as a literal array with no shell parsing. The default timeout is 60 seconds. Setup asks before running actions, and silent deployments require `--allow-actions`. Actions run with the setup process's Windows token. Repair and automatic recovery skip actions.

Pre-install actions run from staging and pre-uninstall actions run from the installed directory. Failure stops the file commit. Post-install actions run from the committed app directory and post-uninstall actions run from the removal directory before file cleanup. A post-action failure is reported after commit. Authors are responsible for external side effects and for keeping managed package files unchanged.

Set `installDirectory` in JSON or use the Default installation directory field in Studio. Templates start with `{localAppData}/` and may use `{productId}` as a whole path segment. The default is `{localAppData}/Programs/{productId}`. Use forward slashes and keep the template stable across upgrades. An explicit `--directory` overrides the template for install, repair, or uninstall.

Select `scope: "machine"` or **All users (administrator)** for deployment under `{programFiles}/RelaxPack.{productId}/App`. The graphical installer requests approval through Windows UAC. Silent setup must start from an already elevated process. Machine scope uses a fixed path, validates ownership and ACLs, and supports optional Windows service registration. Per-user shortcuts, registry settings, environment changes, and external actions are unavailable in machine scope. Machine packages can use built-in and embedded installer catalogs. The elevated invocation accepts neither an external language file nor a custom log path.

Use `services` or Studio's Services tab for executables that implement the Windows service contract. Entries contain `name` (prefixed with the product ID and a dot), `displayName`, and a packaged base `.exe` path. Services run under the built-in LocalService account. Manual start is the default. Set `automaticStart` to `true` or check **Start with Windows** to start the service at system boot. Setup leaves services stopped after configuring them. Stop a running service before upgrading or uninstalling. Setup reconciles service registrations after file commit and refuses to change an existing name whose managed settings do not match its receipt.

Windows hosted acceptance verified a real SCM upgrade from manual to automatic startup, confirmed the service stayed stopped after upgrade, and removed it through the registered cached uninstaller. On Windows Home, Studio opened the automatic-start example and saved it with manual startup selected. The CLI accepted the saved project and its deployment plan reflected the edit. Boot-time startup was not exercised. [SCM acceptance](https://github.com/nanaminato/RelaxDesk/actions/runs/47011305293)

The [Windows service project](examples/windows-service/project.json) packages a self-contained Native AOT service. Publish its files, then open the same JSON in Studio or compile it with the CLI. Use the architecture of your engine for the service publish.

```powershell
dotnet publish examples/windows-service/Example.Service.csproj -c Release -r win-x64 -p:PublishAot=true -p:DebugType=None -o out/service-example-publish
dotnet $cli validate examples/windows-service/project.json
dotnet $cli compile examples/windows-service/project.json out/engine/RelaxPack.Bootstrapper.exe out/service-example-setup
```

The lifecycle harness builds two Setup.exe versions with a unique test product ID. On a disposable Windows test machine, add `-RunElevated` from an administrator PowerShell session to exercise SCM registration, start/stop, running-service rejection, upgrade and uninstall. The harness emits `service-result.json` with the paths and outcome.

```powershell
.\examples\windows-service\Test-ServicePackage.ps1 -Cli $cli -Engine out/engine/RelaxPack.Bootstrapper.exe -OutputDirectory out/service-acceptance
```

Add `-CheckUnelevated` from a regular PowerShell session to verify rejection of silent machine installation and both silent uninstall entry points. The JSON report records the three diagnostics after checking that the fixture leaves no service, Program Files container, or Installed Apps entry.

### Interactive machine-scope acceptance

Use a disposable Windows desktop with UAC enabled. Run the service harness above without `-RunElevated` from a regular PowerShell 7 window. The two Setup paths, unique product ID, and SCM service name are in `service-result.json`. Use the build that matches the Windows architecture.

1. Open the version 1.0 Setup from that window with `Start-Process -FilePath $report.packages[0].Setup -ArgumentList '--gui' -Wait -PassThru`, where `$report` is the parsed JSON report. Decline the Windows UAC prompt. Verify exit code 5 and confirm that the generated service name, its Installed Apps entry, and `Program Files/RelaxPack.<productId>/App` are absent.
2. Open the same package again, approve UAC and confirm installation. Verify the completion dialog and exit code 0. Check `Get-CimInstance Win32_Service -Filter "Name = '$($report.serviceName)'"` for a stopped LocalService worker with manual startup. In Windows Settings, open Installed Apps (Apps & features on Windows 10) and check the fixture's name, version, publisher, and size.
3. Open the version 2.0 Setup in the same way and approve elevation. Verify the displayed version and the service's automatic startup mode. The worker should remain stopped immediately after the upgrade.
4. Uninstall from the Settings entry, approve UAC, and confirm removal. Refresh Settings and verify that the entry, SCM service, and `App` directory are gone. The protected sibling uninstaller cache may remain.

Record the Windows edition, build, architecture, account type, both Setup hashes, and the observed result of each step. The elevated SCM harness covers the silent lifecycle separately.

The graphical installer lets the user edit the destination as a full Windows path before confirming an install or upgrade. **Browse parent…** opens the Windows folder picker and appends the application folder name to the selected parent. The resulting path stays editable and goes through the same validation as a typed path. Supplying `--directory` skips the editor. When repairing or uninstalling a copy installed at a custom path, pass that same path with `--directory`.

Define optional installation components in `components` with `id`, `name`, and an optional `default` flag. Set `component` on each source assigned to one component. Sources without a component supply the required base files. All component files are included in the portable ZIP. Use Studio's Components tab for definitions and Files for source assignments.

Use `Setup.exe --silent --components manual,examples` to select an explicit list when installing or upgrading. Use an empty list for just the base files. When omitted, a fresh installation uses the package defaults. Upgrades and repair preserve the recorded selection for components still present in the package.

When the graphical installer runs without `--components`, it prompts once per optional component. Yes includes it, No skips it, and Cancel stops the setup before staging. On upgrade, the recorded selection determines each prompt's default.

Use Studio's Translations tab or `componentTranslations` to set each component's name and description by language. Each entry uses `component` (the ID), `language`, `name`, and `description`. Setup tries the selected language, the installer catalog's language, then `en-US`. If none exists, the prompt displays the component's configured name.

Use Studio's Branding tab or the `branding` JSON array to localize the setup title and description. Each entry uses `language`, `title` and `description`. Include the `en-US` fallback. Omit the array to use the product name as the window title. Product identity and installed filenames are configured separately.

Set `icon` to a project-relative `.ico` path to embed the icon in the generated Setup.exe and show it in native installation dialog title bars. Studio's Branding tab edits the same setting. .NET imports pick up an existing `ApplicationIcon`. Use the published Native AOT bootstrapper for custom icons. Icon resources are written before the payload is appended and before signing.


`init --entry EXE` and Studio infer requirements from supported adjacent or bundled runtime metadata. Generated mappings exclude the project JSON when its path is inside the publication directory. Review the inferred requirements before building. Self-contained outputs use their bundled runtime. Legacy runtime policy settings, prerelease or custom frameworks, and outputs with unrecognized deployment metadata require manual review.

Framework-dependent apps can declare `runtimeRequirements` in JSON or in Studio. For example, an x64 WPF app can declare both `Microsoft.NETCore.App` and `Microsoft.WindowsDesktop.App` with `minimumVersion` set to `11.0.0` and `architecture` set to `x64`. Setup checks for runtimes before install or repair. A non-elevated user install first checks the existing absolute directory selected by `DOTNET_ROOT_<ARCH>`, `DOTNET_ROOT(x86)` for x86 on 64-bit Windows, or `DOTNET_ROOT`, in that order. An existing but incompatible override fails the prerequisite check. After eligible environment overrides, Setup checks the architecture-specific HKLM InstallLocation in the 32-bit registry view, then the standard Windows directory if registration is absent. Machine scope and elevated Setup skip environment overrides. Setup checks the preferred stable shared framework according to the declared roll-forward policy and verifies its essential runtime files. An older complete runtime does not satisfy the check if the policy selects an incomplete version. Manually declared requirements without a policy accept the requested major/minor branch at the specified patch level or higher. Uninstall remains available after the runtime is removed. [Microsoft's .NET root and apphost reference](https://learn.microsoft.com/dotnet/core/tools/dotnet-environment-variables#dotnet_root-dotnet_rootx86-dotnet_root_x86-dotnet_root_x64)

The Windows acceptance workflow publishes the matching-architecture `relaxpack-no-dotnet-vm-kit` artifact. Copy its contents to a clean Windows 10/11 VM, then run `powershell.exe -NoProfile -File .\Test-NoDotNetRuntime.ps1 -DedicatedVm` from the copied directory using Windows PowerShell 5.1. The script checks the absence of modern .NET, verifies the installer hashes, observes the missing-runtime refusal, and installs, runs and uninstalls the self-contained app. Keep the generated `vm-evidence-*/results.json` file.


In Studio, add a row on the **Runtimes** page and select the framework, architecture, and roll-forward policy. **Disable** writes `exactVersion: true`. **LatestPatch** uses the default patch-only requirement. **Minor**, **LatestMinor**, **Major**, and **LatestMajor** write the corresponding `rollForward` value. Import preserves the runtimeconfig policy, including per-framework overrides, and uses .NET's `Minor` default when unspecified. Setup checks whether an eligible runtime is present. The .NET host selects the runtime when the app starts. [Microsoft runtime roll-forward reference](https://learn.microsoft.com/en-us/dotnet/core/versions/selection)

[JSON Schema](relaxpack.schema.json) describes version 1. Run `relaxpack schema` to print the copy embedded in the CLI. Sources use paths relative to the project file and may point to sibling directories. Destinations use forward slashes and are relative to the installation root. A missing destination writes to the root. Empty or omitted include lists match all files. Excludes take precedence. `*` matches within one segment, `?` matches one character, and `**` crosses directories. Matching is case-insensitive. The compiler reports destination collisions and reparse points. Empty directories are omitted. Product IDs should stay stable across versions.

Use the same spelling and casing when multiple sources map into a shared destination directory. For example, `Tools` and `tools` refer to the same directory on a typical Windows installation but can produce separate directories when extracting a portable ZIP.

## Independent repository

Copy this whole directory, including the local build configuration and examples. Omit generated `bin`, `obj`, and `out` directories. The local Directory.Build files isolate the solution from parent build policies. The solution has no dependency on any application being packaged.

To export just the tracked files from the RelaxDesk checkout, run `git archive --format=zip --output=relaxpack-source.zip HEAD:tools/RelaxPack`. Extract the ZIP at the root of the new repository. The solution, schema, examples, and acceptance scripts are at the archive root.

The export also includes `.github/workflows/windows.yml`. Once the directory becomes the new GitHub repository root, the workflow builds and tests the tool on native Windows x64 and ARM64 runners, runs installer and service acceptance, and publishes matching tools bundles. Both CI workflows use `verify-tools.ps1` to run a bundled example through the published CLI and Setup. RelaxDesk role recipes stay in the original repository.

From a standard user PowerShell 7 session on Windows x64, run `./verify.ps1` in the copied directory. It builds the solution, publishes the x64 Native AOT engine, and runs the executable installer acceptance suite. Pass `-OutputDirectory` with a fresh path for repeat runs. The harness writes test artifacts beneath that directory. With `-Authenticode`, it also uses Windows SDK SignTool and a temporary current-user signing certificate to test signed Setup inspection and silent deployment. This test does not establish a trusted publisher or use a timestamp server. Elevated SCM checks are documented separately with the Windows service example. Select licensing terms before publishing the source.

For a focused local rerun, select one check group and use a fresh output directory.

```powershell
./verify.ps1 -Suite Installer -OutputDirectory out/retry-installer
./verify.ps1 -Suite Cli -OutputDirectory out/retry-cli
./verify.ps1 -Suite DotNet -OutputDirectory out/retry-dotnet
```

`Installer` runs the executable installer tests. `Cli` checks the command contract, driver inspection and the plain-files example. `DotNet` covers the .NET examples, produces the no-.NET VM kit and tests deployment and recovery scenarios. `-Authenticode` adds signing checks to `Installer`, `Cli` and the full run. See [the acceptance script map](AGENTS.md#find-and-rerun-an-acceptance-check) to locate a failing check.

See [architecture and status](docs/ARCHITECTURE.md) for the supported operation contract and release gates.

The acceptance script also deploys the console and WPF examples, and builds `examples/native-library` as an x64 Native AOT DLL. It packages that DLL under `native/`, checks its installed SHA-256, and runs the console example with `--native-smoke` to load and invoke the exported function from the installation directory.

The export from `3f14415a8cf49dcfe5099fe8c65ff8f22dd5e889` passed `verify.ps1 -Authenticode` on Windows x64 from a fresh directory outside any Git worktree. The run built Studio and the CLI, published the Native AOT engine, and exercised package reproducibility, deployment and recovery, Authenticode with a temporary certificate, and CLI output contracts.
