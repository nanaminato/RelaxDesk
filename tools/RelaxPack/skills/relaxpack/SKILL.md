---
name: relaxpack
description: Package already-built Windows applications with the RelaxPack CLI, preview deployment changes, and verify installer artifacts.
---

# Package Windows artifacts

Use the RelaxPack bundle for your Windows architecture. Install .NET 11 Runtime for the default CLI bundle, or use the optional self-contained bundle. Keep the bundle's CLI and engine directories together. Ask upstream for missing build or publish outputs.

From the extracted bundle, run the plain-files example in PowerShell:

```powershell
$cli = '.\cli\RelaxPack.Cli.exe'
& $cli capabilities
& $cli init ./package.json ./example/payload Example.Hello 'Example Hello' 1.0 Example
& $cli validate ./package.json
& $cli plan --deployment ./package.json
$result = & $cli compile ./package.json ./package-output | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'RelaxPack compilation failed.' }
& $cli inspect --package $result.artifactDetails[0].path --sha256 $result.artifactDetails[0].sha256
```

Check each command's exit code before continuing. Use `schema` for the supported configuration model. Use separate `sources` entries and destination prefixes to combine directories. Declare shortcuts, service definitions and launch targets explicitly. For a published .NET app, append `--entry RELATIVE_EXE` to `init` to infer supported external framework requirements. Review the inferred requirements before compiling.

Review the deployment plan for scope, paths, prerequisites, shortcuts, registry values, services and executable actions. Report the installer path, size and SHA-256 from `artifactDetails`. For `ENGINE_NOT_FOUND`, restore the bundle layout or supply a matching engine with `compile PROJECT ENGINE OUTPUT`. For a source collision, adjust mapping destinations or exclusions. For an existing output path, choose a fresh directory. Command errors are JSON on stderr and may include a configuration field path.

For authorized lifecycle tests, use an isolated target. Run the generated installer with `--silent --directory ABSOLUTE_TEST_PATH` for a user-scoped install. Run a newer package with the same product ID and target for an upgrade. Use the matching installed version's package with `--repair` for repair, or use `--uninstall` for removal. Machine packages use a fixed Program Files location and require a pre-elevated process for silent operation. License acceptance and executable actions require the corresponding explicit flags when configured.
