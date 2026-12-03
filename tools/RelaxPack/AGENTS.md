# RelaxPack

RelaxPack is a standalone Windows packaging tool. Build from this directory with .NET SDK 11.0.100 and Windows C++ build tools for Native AOT. Follow README.md and relaxpack.schema.json for CLI usage. Preserve CLI exit codes and the versioned JSON contract. Keep product-specific packaging recipes outside this tree. Run the executable acceptance tests with a freshly published bootstrapper before changing package or transaction behavior.

Treat package manifests and local receipts as input. Validate before creating, replacing or deleting files. Keep optional MSBuild evaluation behind explicit trust. Record Windows compatibility and deployment results separately from the solution build. Do not choose a software license.

## Package an unfamiliar application

1. Locate a complete build or publish directory. Start with `relaxpack init PROJECT DIRECTORY` for ordinary files. For a trusted .NET source project, inspect it with `relaxpack inspect --trusted PATH`, publish with the required TFM and RID, and use `relaxpack init-dotnet --trusted PROJECT INPUT PUBLISHED`. Use `--project PATH` to select an executable project when the input solution contains several projects.
2. Set a stable product ID, publisher, and numeric dotted version. Use `relaxpack schema` to check field names and supported values. Keep the output directory outside every payload source. Declare the needed install operations explicitly in the same JSON used by Studio.
3. Run `relaxpack validate PROJECT`, then `relaxpack plan --deployment PROJECT`. Review selected destinations, runtime requirements, permissions, and the operation list before compiling.
4. Run `relaxpack compile PROJECT ENGINE OUTPUT` with an explicit Native AOT engine. Read `artifactDetails` on success. Run `relaxpack inspect --package SETUP --sha256 HEX` with the reported hash to verify the executable and embedded files without running the installer. A package digest mismatch produces `PACKAGE_SHA256_MISMATCH` on stderr and exit code 4.

Before distribution, exercise install, launch, repair or upgrade, and uninstall in an isolated Windows environment. Use a fresh test directory for user-scope packages. Machine-scope packages use the product's fixed Program Files path and require elevation. Report build, signature trust, and actual installation results as separate checks.
