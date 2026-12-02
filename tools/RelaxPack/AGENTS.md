# RelaxPack

RelaxPack is a standalone Windows packaging tool. Build from this directory with .NET SDK 11.0.100 and Windows C++ build tools for Native AOT. Follow README.md and relaxpack.schema.json for CLI usage. Preserve CLI exit codes and the versioned JSON contract. Keep product-specific packaging recipes outside this tree. Run the executable acceptance tests with a freshly published bootstrapper before changing package or transaction behavior.

Treat package manifests and local receipts as input. Validate before creating, replacing or deleting files. Keep optional MSBuild evaluation behind explicit trust. Record Windows compatibility and deployment results separately from the solution build. Do not choose a software license.
