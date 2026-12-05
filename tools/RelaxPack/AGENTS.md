# RelaxPack

RelaxPack is a standalone Windows packaging tool. Build from this directory with .NET SDK 11.0.100 and Windows C++ build tools for Native AOT. Follow README.md and relaxpack.schema.json for CLI usage. Preserve CLI exit codes and the versioned JSON contract. Keep product-specific packaging recipes outside this tree. Run the executable acceptance tests with a freshly published bootstrapper before changing package or transaction behavior.

Treat package manifests and local receipts as input. Validate before creating, replacing or deleting files. Record Windows compatibility and deployment results separately from the solution build. Do not choose a software license.

## Find and rerun an acceptance check

Run `./verify.ps1` from the RelaxPack root for full Windows acceptance. For a focused rerun, use `-Suite Installer`, `-Suite Cli`, or `-Suite DotNet` with a fresh `-OutputDirectory`. The runner builds Release and publishes a fresh Native AOT bootstrapper before the selected checks.

| Check | Where to fix it |
| --- | --- |
| Installer packaging, repair, uninstall, and recovery assertions | `src/RelaxPack.Tests/`, via `-Suite Installer` |
| CLI help, schema, stdout/stderr contracts, digest, and plain-files setup | `acceptance/Test-CliContract.ps1`, via `-Suite Cli` |
| Driver inspection contracts and optional outer Setup signing | `acceptance/Test-DriverInspection.ps1`, via `-Suite Cli` |
| .NET example publishing and the no-.NET VM kit | `acceptance/Test-DotNetExamples.ps1`, via `-Suite DotNet` |
| Component prerequisites, timeouts, interrupted upgrades, and runtime selection | `acceptance/Test-DotNetLifecycle.ps1`, via `-Suite DotNet` |
| Built-in locale keys and placeholders | `verify-locales.ps1` |
| Published bundle layout and bundled CLI discovery | `verify-tools.ps1` |

Start with the failed stage heading and assertion. For expected CLI failures, preserve the separate stdout, stderr, and exit-code checks. Keep each scenario's paths local to its script and pass shared inputs as parameters. The .NET lifecycle checks consume fixture files produced by the .NET examples stage. Both Windows workflows consume the default `out/acceptance/engine` and `out/acceptance/no-dotnet-vm-kit` paths.

## Publish a tools bundle

Run `publish-engine.ps1` for the Native AOT bootstrapper and `publish-tools.ps1` for the CLI and Studio bundle. Both accept `-Runtime win-x64|win-arm64`. Use the same runtime for both commands. Run `Get-Help ./publish-tools.ps1 -Full` for inputs and defaults. The [publishing steps and failure lookup](README.md#publish-and-verify-a-tools-bundle) show which command to rerun. Application installer recipes belong to the application repository.

## Package an unfamiliar application

1. Locate a complete build or publish directory. Run `relaxpack init PROJECT DIRECTORY`. For a published .NET EXE, add `--entry RELATIVE_EXE` to infer supported prerequisites. Run application builds upstream.
2. Set a stable product ID, publisher, and numeric dotted version. Use `relaxpack schema` to check field names and supported values. Keep the output directory outside every payload source. Declare the needed install operations explicitly in the same JSON used by Studio.
3. Run `relaxpack validate PROJECT`, then `relaxpack plan --deployment PROJECT`. Review selected destinations, runtime requirements, permissions, and the operation list before compiling.
4. Run `relaxpack compile PROJECT OUTPUT` with the bundled Native AOT engine. Read `artifactDetails` on success. Run `relaxpack inspect --package SETUP --sha256 HEX` with the reported hash to verify the executable and embedded files without running the installer. A package digest mismatch produces `PACKAGE_SHA256_MISMATCH` on stderr and exit code 4.

Before distribution, exercise install, launch, repair or upgrade, and uninstall in an isolated Windows environment. Use a fresh test directory for user-scope packages. Machine-scope packages use the product's fixed Program Files path and require elevation. Report build, signature trust, and actual installation results as separate checks.
