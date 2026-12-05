using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Win32;
using RelaxPack.Compiler;
using RelaxPack.Core;
using RelaxPack.DotNet;
using RelaxPack.Windows;

if (args is ["--runtime-root-tests", var runtimeTestsDirectory])
{
    TestRuntimeRoots(Path.Combine(Path.GetFullPath(runtimeTestsDirectory), Guid.NewGuid().ToString("N")),
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
    Console.WriteLine("PASS runtime root search precedence.");
    return 0;
}
if (args is ["--driver-store-tests", var driverTestsDirectory])
{
    DriverStoreTests.Run(Path.Combine(Path.GetFullPath(driverTestsDirectory), Guid.NewGuid().ToString("N")));
    DriverDeviceTests.Run(Path.Combine(Path.GetFullPath(driverTestsDirectory), Guid.NewGuid().ToString("N")));
    return 0;
}
if (args is ["--driver-store-preflight", var driverRoot, var driverInf, var driverCatalog, var driverTarget, _, ..])
{
    DriverPackagePreflight.Verify(driverRoot,
        [new("preflight", driverInf, driverCatalog, driverTarget, "store", args[5..])]);
    Console.WriteLine("PASS native Driver Store preflight (no write operations).");
    return 0;
}
if (args is ["--driver-device-preflight", var instance, var hardware])
{
    var adapter = new NativeDriverDevices(hardware);
    var current = adapter.Read(instance) ?? throw new InvalidOperationException("The nominated device was not found.");
    Guid boot = adapter.BootId;
    if (boot != new NativeDriverDevices(hardware).BootId || current.Binding.PublishedInf is null
        || !adapter.CanBind(current, current.Binding)
        || adapter.CanBind(current with { Binding = new(null, null) }, current.Binding))
        throw new InvalidOperationException("Native PnP preflight or snapshot comparison failed.");
    Console.WriteLine("PASS native device driver selection and boot identity (no binding changes).");
    return 0;
}
if (args is ["--driver-root-preflight", var publishedInf, var driverVersion])
{
    const string rootHardware = @"ROOT\RELAXPACK_ROOT_PREFLIGHT";
    var adapter = new NativeDriverDevices(rootHardware);
    var target = new DriverDeviceTarget(rootHardware + @"\0000", rootHardware, new(publishedInf, driverVersion), true);
    if (!adapter.TryResolveRootClass(target, out var deviceClass) || deviceClass == Guid.Empty
        || adapter.TryResolveRootClass(target with { InstanceId = @"ROOT\DIFFERENT\0000" }, out _)
        || adapter.TryResolveRootClass(target with { Binding = new(publishedInf, "0.0.0.1") }, out _))
        throw new InvalidOperationException("Native ROOT device class or instance preflight failed.");
    Console.WriteLine("PASS native ROOT class, instance and version checks (no device creation).");
    return 0;
}
if (args.Length is not (2 or 4))
{
    Console.Error.WriteLine("Usage: RelaxPack.Tests ENGINE.EXE WORK_DIRECTORY [SIGNTOOL.EXE CERTIFICATE_THUMBPRINT]");
    return 2;
}

string engine = Path.GetFullPath(args[0]);
string work = Path.Combine(Path.GetFullPath(args[1]), "acceptance-" + Guid.NewGuid().ToString("N"));
DriverStoreTests.Run(Path.Combine(work, "driver-store-model"));
DriverDeviceTests.Run(Path.Combine(work, "driver-device-model"));
string source = Path.Combine(work, "files");
string root = Path.Combine(work, "installed");
string file = Path.Combine(root, "nested", "app.txt");
string projectPath = Path.Combine(work, "project.json");
Directory.CreateDirectory(Path.Combine(source, "nested"));
string shortcut = Path.Combine(work, "Windows Shell test.lnk");
string futureTarget = Path.Combine(work, "future install", "app.exe");
ShellLink.WriteNew(shortcut, futureTarget);
byte[] firstShortcut = File.ReadAllBytes(shortcut);
Require(firstShortcut.Length > 76 && BitConverter.ToInt32(firstShortcut) == 76, "Windows did not write a Shell Link header");
Expect<IOException>(() => ShellLink.WriteNew(shortcut, engine));
Require(File.ReadAllBytes(shortcut).SequenceEqual(firstShortcut), "Creating a shortcut overwrote an existing file");
File.WriteAllText(Path.Combine(source, "nested", "app.txt"), "version 1");
File.WriteAllText(Path.Combine(source, "nested", "skip.tmp"), "ignored");
File.WriteAllText(Path.Combine(source, "keep.txt"), "v1-only");

var project = new Project(1, new Product("Example.Acceptance", "Acceptance", "1.0", "Example"),
    [new Source("files", Exclude: ["**/*.tmp"])], PortableZip: true);

string driverDirectory = Path.Combine(work, "example-driver");
Directory.CreateDirectory(driverDirectory);
foreach (string fileName in new[] { "sample.inf", "sample.cat", "sample.sys" })
    File.WriteAllText(Path.Combine(driverDirectory, fileName), "Mapping fixture only");
string driverArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
var rootDriver = new InstallDriver("example", "Drivers/sample.inf", "Drivers/sample.cat", driverArchitecture, "root",
    ["sample.sys"], @"ROOT\RelaxPackExample", "driver");
var driverProject = project with
{
    Scope = "machine",
    Drivers = [rootDriver],
    Components = [new("driver", "Example driver")],
    Sources = [.. project.Sources, new Source("example-driver", "Drivers", Component: "driver")]
};
Require(ProjectValidation.FieldPath(Expect<InvalidDataException>(() =>
    PackageCompiler.Plan(driverProject with { Scope = null }, projectPath))) == "$.scope", "Driver was accepted in user scope");
Require(ProjectValidation.FieldPath(Expect<InvalidDataException>(() =>
    PackageCompiler.Plan(driverProject with { Drivers = [rootDriver with { Members = ["../sample.sys"] }] }, projectPath)))
    == "$.drivers[0].members[0]", "Unsafe relative driver member was accepted");
Require(ProjectValidation.FieldPath(Expect<InvalidDataException>(() =>
    PackageCompiler.Plan(driverProject with { Sources = [.. project.Sources, new Source("example-driver", "Drivers")] }, projectPath)))
    == "$.drivers[0].inf", "A driver file mapped to another component was accepted");
string undeclaredMember = Path.Combine(driverDirectory, "unlisted.bin");
File.WriteAllText(undeclaredMember, "not a declared driver member");
try
{
    Require(ProjectValidation.FieldPath(Expect<InvalidDataException>(() =>
        PackageCompiler.Plan(driverProject, projectPath))) == "$.drivers[0].inf",
        "Driver mapping accepted an undeclared file in the driver directory");
}
finally { File.Delete(undeclaredMember); }
var noDriverPlan = DeploymentPlan.Create(driverProject, projectPath, []);
Require(noDriverPlan.Drivers is { Length: 0 } && !noDriverPlan.Operations.Any(item => item.Id.Contains("driver", StringComparison.Ordinal)),
    "Plan included an unselected driver or its operations");
var rootPlan = DeploymentPlan.Create(driverProject, projectPath, ["DRIVER"]);
Require(rootPlan is
    { CompilationBlocker: "DRIVER_DEPLOYMENT_UNAVAILABLE", DriverCompileOption: "--driver-device-deployment",
      Drivers: [{ Package.Mode: "root", Effects: [_, "create-and-bind-owned-root-device", ..] }] },
    "Plan did not expose the selected driver and deployment gate");
var planSteps = rootPlan.Operations.Select(operation => operation.Id).ToList();
Require(planSteps.IndexOf("verify-driver-packages") < planSteps.IndexOf("replace-installation")
    && planSteps.IndexOf("publish-driver-deployments") > planSteps.IndexOf("publish-new-installation")
    && planSteps.IndexOf("remove-driver-deployments") < planSteps.IndexOf("remove-installation"),
    "Plan did not describe driver operations in installer order");
string gatedOutput = Path.Combine(work, "driver-deployment-unavailable");
Expect<InvalidDataException>(() => PackageCompiler.Compile(driverProject, projectPath, engine, gatedOutput));
Require(!Directory.Exists(gatedOutput), "Blocked driver build created an output directory");
var validationPackage = PackageCompiler.CompileWithArtifacts(driverProject with { PortableZip = false }, projectPath,
    engine, Path.Combine(work, "driver-validation"), driverValidationOnly: true)[0];
Require(validationPackage.Path.EndsWith("-DriverValidation.exe", StringComparison.Ordinal)
    && PackageCompiler.Inspect(validationPackage.Path, validationPackage.Sha256).Manifest is
        { DriverValidationOnly: true, Drivers: [{ Id: "example", Members: ["sample.sys"] }] },
    "Validation package did not preserve the driver declaration and positive validation-only marker.");
string invalidDriver = Path.Combine(work, "bad-driver-preflight");
Directory.CreateDirectory(invalidDriver);
File.Copy(Path.Combine(driverDirectory, "sample.inf"), Path.Combine(invalidDriver, "sample.inf"));
var driverFailure = Expect<DriverPackageValidationException>(() => DriverPackagePreflight.Verify(invalidDriver,
    [rootDriver with { Inf = "sample.inf", Catalog = "sample.cat" }]));
Require(driverFailure.DriverId == rootDriver.Id && driverFailure.InnerException is not null,
    "Invalid driver staging did not report the rejected declaration.");
var storeDriver = rootDriver with { Mode = "store", HardwareId = null };
var storeSetup = PackageCompiler.CompileWithArtifacts(driverProject with { Drivers = [storeDriver], PortableZip = false },
    projectPath, engine, Path.Combine(work, "driver-store-artifact"), driverStoreDeployment: true)[0];
Require(PackageCompiler.Inspect(storeSetup.Path, storeSetup.Sha256).Manifest is
    { DriverStoreDeployment: true, SharedDriverClaims: true, DriverUpgradeRecovery: true, DriverValidationOnly: false,
        Drivers: [{ Mode: "store" }] },
    "Store package did not preserve its deployment mode.");
Expect<InvalidDataException>(() => PackageCompiler.CompileWithArtifacts(driverProject, projectPath, engine,
    Path.Combine(work, "driver-store-root-rejected"), driverStoreDeployment: true));
var deviceSetup = PackageCompiler.CompileWithArtifacts(driverProject with { PortableZip = false }, projectPath,
    engine, Path.Combine(work, "driver-device-artifact"), driverDeviceDeployment: true)[0];
Require(PackageCompiler.Inspect(deviceSetup.Path, deviceSetup.Sha256).Manifest is
    { DriverStoreDeployment: true, DriverDeviceDeployment: true, DriverValidationOnly: false, Drivers: [{ Mode: "root" }] },
    "Device package did not preserve its explicit deployment mode.");
var registeredDeviceSetup = PackageCompiler.CompileWithArtifacts(
    driverProject with { PortableZip = false, RegisterInstalledApp = true }, projectPath, engine,
    Path.Combine(work, "driver-device-registered"), driverDeviceDeployment: true)[0];
Require(PackageCompiler.Inspect(registeredDeviceSetup.Path).Manifest is
    { Scope: "machine", DriverDeviceDeployment: true, RegisterInstalledApp: true },
    "Device setup did not preserve the machine Installed Apps declaration.");
Require(ProjectValidation.FieldPath(Expect<InvalidDataException>(() => PackageCompiler.CompileWithArtifacts(
    driverProject with { PortableZip = false, RegisterInstalledApp = true }, projectPath, engine,
    Path.Combine(work, "driver-validation-registered"), driverValidationOnly: true))) == "$.registerInstalledApp",
    "Validation-only driver setup accepted Installed Apps registration.");
foreach (string path in new[] { "../x", "aux.txt", "name:stream", "c:/foo", "a/..", @"a\b", "a." })
    Expect<InvalidDataException>(() => Paths.ValidateRelative(path));
Expect<InvalidDataException>(() => PackageCompiler.Plan(project with { Sources = [new("files"), new("files")] }, projectPath));
var caseConflict = Expect<InvalidDataException>(() => PackageCompiler.Plan(project with
{
    Sources = [new("files", "Tools", Include: ["keep.txt"]), new("files", "tools", Include: ["**/app.txt"])]
}, projectPath));
Require(caseConflict.Message.Contains("Tools and tools", StringComparison.Ordinal)
    && ProjectValidation.FieldPath(caseConflict) == "$.sources[1]",
    "Case-only directory conflict did not identify the source mapping and both spellings");
Require(PackageCompiler.Plan(project with
{
    Sources = [new("files", "Tools", Include: ["keep.txt"]), new("files", "Tools", Include: ["**/app.txt"])]
}, projectPath).Length == 2, "Consistently cased directory mappings should merge");
Expect<InvalidDataException>(() => PackageCompiler.Plan(project with { Sources = [new("files", ".relaxpack.json")] }, projectPath));
File.WriteAllText(projectPath, "{\"schemaVersion\":1,\"unexpected\":true}");
Expect<JsonException>(() => PackageCompiler.Load(projectPath));

var first = PackageCompiler.Compile(project, projectPath, engine, Path.Combine(work, "v1"));
string driveRoot = Path.GetPathRoot(work)!;
string driveError = RunProcess(first[0], 4, ["--silent", "--directory", driveRoot, "--language", "en-US"]);
Require(driveError.Contains("Choose a folder below the root of a local fixed drive.", StringComparison.Ordinal)
    && driveError.Contains(driveRoot, StringComparison.Ordinal), "Setup did not identify the rejected drive root");
string busyRoot = Path.Combine(work, "busy-install");
using (var heldLock = new FileStream(busyRoot + ".relaxpack-lock", FileMode.CreateNew, FileAccess.ReadWrite,
    FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose))
{
    string output = RunProcess(first[0], 4, ["--silent", "--directory", busyRoot, "--language", "en-US"]);
    Require(output.Contains("Another setup operation is using this installation directory.", StringComparison.Ordinal)
        && output.Contains(busyRoot, StringComparison.Ordinal) && !Directory.Exists(busyRoot),
        "A competing installer did not report the busy directory or changed the installation");
}
RunProcess(first[0], 0, ["--silent", "--directory", busyRoot]);
RunProcess(first[0], 0, ["--silent", "--directory", busyRoot, "--uninstall"]);
string receiptRoot = Path.Combine(work, "receipt-install");
string receiptSetup = PackageCompiler.Compile(project, projectPath, engine, Path.Combine(work, "receipt-package"))[0];
string extractedEngine = Path.Combine(work, "ExtractedEngine.exe");
using (var setupInput = File.OpenRead(receiptSetup))
using (var engineOutput = new FileStream(extractedEngine, FileMode.CreateNew))
{
    using var archive = Bundle.Open(setupInput, out var uninstaller);
    using (uninstaller)
    {
        Bundle.ReadManifest(archive);
        uninstaller.CopyTo(engineOutput);
    }
}
Require(new FileInfo(receiptSetup).Length > new FileInfo(extractedEngine).Length, "Extracted engine still contains the payload");
RunProcess(extractedEngine, 0, ["--version"]);
RunProcess(receiptSetup, 0, ["--silent", "--directory", receiptRoot]);
string nestedInstall = Path.Combine(receiptRoot, "new-parent", "nested-install");
string nestedError = RunProcess(first[0], 4, ["--silent", "--directory", nestedInstall, "--language", "en-US"]);
Require(nestedError.Contains("Choose a folder outside the existing RelaxPack installation.", StringComparison.Ordinal)
    && nestedError.Contains(nestedInstall, StringComparison.Ordinal), "Setup did not identify the rejected nested directory");
Require(!Directory.Exists(Path.GetDirectoryName(nestedInstall)), "Nested setup changed the existing installation");
Directory.CreateDirectory(nestedInstall);
RunProcess(first[0], 4, ["--silent", "--directory", nestedInstall]);
Require(!Directory.EnumerateFileSystemEntries(nestedInstall).Any(), "Nested setup populated an existing empty directory");
Directory.Delete(nestedInstall);
Directory.Delete(Path.GetDirectoryName(nestedInstall)!);
File.Delete(receiptSetup);
if (OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
{
    string[] ReceiptArguments(string id) => ["--silent", "--uninstall-receipt", "--product-id", id, "--directory", receiptRoot];
    RunProcess(engine, 4, ReceiptArguments("Example.Different"));
    string unknown = Path.Combine(receiptRoot, "user-data.txt");
    File.WriteAllText(unknown, "preserve");
    RunProcess(engine, 4, ReceiptArguments(project.Product.Id));
    Require(File.ReadAllText(unknown) == "preserve", "Receipt uninstall changed unowned data");
    File.Delete(unknown);
    RunProcess(extractedEngine, 0, ReceiptArguments(project.Product.Id));
    Require(!Directory.Exists(receiptRoot), "Standalone engine failed to uninstall after deleting Setup");
    RunProcess(first[0], 0, ["--silent", "--directory", receiptRoot]);
    Directory.Move(receiptRoot, receiptRoot + ".relaxpack-removal");
    RunProcess(engine, 0, ReceiptArguments(project.Product.Id));
    Require(!Directory.Exists(receiptRoot) && !Directory.Exists(receiptRoot + ".relaxpack-removal"),
        "Standalone engine failed to finish uninstall after deleting Setup");
    RunProcess(first[0], 0, ["--silent", "--directory", receiptRoot]);
    string interruptedUpgrade = receiptRoot + ".relaxpack-backup";
    Directory.Move(receiptRoot, interruptedUpgrade);
    Directory.CreateDirectory(receiptRoot + ".relaxpack-removal");
    RunProcess(engine, 4, ReceiptArguments(project.Product.Id));
    Require(File.Exists(Path.Combine(interruptedUpgrade, "nested", "app.txt")),
        "Conflicting transaction state changed the previous installation");
    Directory.Delete(receiptRoot + ".relaxpack-removal");
    RunProcess(engine, 0, ReceiptArguments(project.Product.Id));
    Require(!Directory.Exists(receiptRoot) && !Directory.Exists(interruptedUpgrade),
        "Standalone uninstall failed after an interrupted upgrade");
}
var inspected = PackageCompiler.Inspect(first[0]);
Require(!inspected.HasCertificateTable && inspected.Manifest.Product == project.Product
    && inspected.Manifest.Files.Length == 2, "Inspection did not return the package manifest");
string nativeArchitecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
Require(inspected.EngineArchitecture == nativeArchitecture, "Inspection did not report the native bootstrapper architecture");
Require(File.ReadAllLines(first[^1])[0] == $"{inspected.Sha256} *{Path.GetFileName(first[0])}",
    "Inspection reported the wrong package checksum");
using (var input = File.OpenRead(first[0]))
using (var archive = Bundle.Open(input))
{
    var oversized = inspected.Manifest with { Files = [inspected.Manifest.Files[0] with { Bytes = long.MaxValue }] };
    var error = Expect<InstallDiskSpaceException>(() => Installer.Apply(root, archive, oversized, "install", _ => { }));
    Require(error.Drive == Path.GetPathRoot(root) && error.RequiredBytes == long.MaxValue
        && error.AvailableBytes >= 0 && error.AvailableBytes < error.RequiredBytes && !Directory.Exists(root)
        && !Directory.EnumerateDirectories(work, "installed.relaxpack-stage-*").Any(),
        "Destination space preflight did not reject an impossible payload before staging");
}
using (var input = File.OpenRead(first[0]))
using (var archive = Bundle.Open(input))
{
    var failedWriter = new FailingDeploymentWriter();
    var logFailures = new List<Exception>();
    using (var log = new DeploymentLog(failedWriter, logFailures.Add))
        Installer.Apply(root, archive, inspected.Manifest, "install", log.WriteLine);
    Require(File.Exists(Path.Combine(root, "nested", "app.txt")) && failedWriter.Attempts == 1
        && logFailures is [IOException { Message: "Test log write failure." }],
        "A failing log interrupted the transaction or reported repeated failures");
}
Run(first[0], 0, "--uninstall");
Require(!Directory.Exists(root), "The installation from the log failure test could not be uninstalled");
if (OperatingSystem.IsWindows())
{
    using var input = File.OpenRead(first[0]);
    using var archive = Bundle.Open(input);
    FileStream? heldFile = null;
    bool retried = false;
    try
    {
        Installer.Apply(root, archive, inspected.Manifest, "install", message =>
        {
            if (message.StartsWith("Windows deferred the publish rename", StringComparison.Ordinal))
            {
                retried = true;
                heldFile?.Dispose();
            }
        }, beginCommit: () =>
        {
            string staging = Directory.EnumerateDirectories(work, "installed.relaxpack-stage-*").Single();
            heldFile = new FileStream(Path.Combine(staging, "nested", "app.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        });
    }
    finally { heldFile?.Dispose(); }
    Require(retried && File.Exists(Path.Combine(root, "nested", "app.txt"))
        && !Directory.EnumerateDirectories(work, "installed.relaxpack-stage-*").Any(),
        "Setup did not retry a temporarily locked staging rename or left staging behind");
    Run(first[0], 0, "--uninstall");
}
using (var input = File.OpenRead(first[0]))
using (var archive = Bundle.Open(input))
using (var cancel = new CancellationTokenSource())
{
    var manifest = Bundle.ReadManifest(archive);
    Expect<OperationCanceledException>(() => Installer.Apply(root, archive, manifest, "install", _ => { },
        cancel.Token, reportProgress: (count, _) =>
        {
            Require(count == 1, "Progress continued after cancellation");
            cancel.Cancel();
        }));
    Require(!Directory.Exists(root) && !Directory.EnumerateDirectories(work, "installed.relaxpack-stage-*").Any(),
        "Cancellation exposed a partial install or left staging files");
}
string progressSource = Path.Combine(work, "progress-data");
Directory.CreateDirectory(progressSource);
const int LargeFileBytes = 256 * 1024;
File.WriteAllBytes(Path.Combine(progressSource, "large.bin"), new byte[LargeFileBytes]);
var progressSetup = PackageCompiler.Compile(project with { Sources = [new("progress-data")] }, projectPath, engine,
    Path.Combine(work, "byte-progress"));
using (var input = File.OpenRead(progressSetup[0]))
using (var archive = Bundle.Open(input))
using (var cancel = new CancellationTokenSource())
{
    var manifest = Bundle.ReadManifest(archive);
    int reports = 0;
    Expect<OperationCanceledException>(() => Installer.Apply(root, archive, manifest, "install", _ => { },
        cancel.Token, reportBytes: (copied, total, path) =>
        {
            Require(copied > 0 && copied < total && total == LargeFileBytes && path == "large.bin",
                "Byte progress did not report from within a single file");
            reports++;
            cancel.Cancel();
        }));
    Require(reports == 1 && !Directory.Exists(root) && !Directory.EnumerateDirectories(work, "installed.relaxpack-stage-*").Any(),
        "In-file cancellation exposed a partial installation or left staging files");
}
string failedSigningOutput = Path.Combine(work, "failed-signing");
Expect<IOException>(() => PackageCompiler.Compile(project, projectPath, engine, failedSigningOutput,
    new AuthenticodeOptions(Path.Combine(work, "missing-signtool.exe"), new string('0', 40))));
Require(!Directory.Exists(failedSigningOutput)
    && !Directory.EnumerateDirectories(work, "failed-signing.tmp-*").Any(), "A signing failure published artifacts");
var repeated = PackageCompiler.Compile(project, projectPath, engine, Path.Combine(work, "v1-repeat"));
Require(File.ReadAllBytes(first[0]).SequenceEqual(File.ReadAllBytes(repeated[0])), "Identical inputs produced different setup bytes");
using (var portable = ZipFile.OpenRead(first[1]))
    Require(portable.Entries.Select(entry => entry.FullName).SequenceEqual(new[] { "keep.txt", "nested/app.txt" }), "Unexpected portable files");

string setupUsageError = RunProcess(first[0], 2, ["--silent", "--gui", "--language", "ja-JP"]);
Require(setupUsageError.Contains("いずれかを選択してください", StringComparison.Ordinal),
    "Setup did not localize incompatible options before reading the package");
Run(first[0], 0);
Require(File.ReadAllText(file) == "version 1", "Install did not write the expected payload");
File.Delete(file);
Run(first[0], 0, "--repair");
Require(File.ReadAllText(file) == "version 1", "Repair did not restore the missing file");
File.WriteAllText(Path.Combine(source, "nested", "app.txt"), "version 2");
File.Delete(Path.Combine(source, "keep.txt"));
var second = PackageCompiler.Compile(project with { Product = project.Product with { Version = "2.0" } },
    projectPath, engine, Path.Combine(work, "v2"));

if (OperatingSystem.IsWindows())
{
    string retryRoot = Path.Combine(work, "rename-recovery");
    string retryBackup = retryRoot + ".relaxpack-backup";
    string? retryStaging = null;
    RunProcess(first[0], 0, ["--silent", "--directory", retryRoot]);
    using var input = File.OpenRead(second[0]);
    using var archive = Bundle.Open(input);
    FileStream? heldStagingFile = null;
    FileStream? heldBackupFile = null;
    IOException failure;
    try
    {
        failure = Expect<IOException>(() => Installer.Apply(retryRoot, archive, Bundle.ReadManifest(archive), "install", message =>
        {
            if (message.StartsWith("Windows deferred the publish rename", StringComparison.Ordinal))
                heldBackupFile ??= new FileStream(Path.Combine(retryBackup, "nested", "app.txt"), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite);
        }, beginCommit: () =>
        {
            retryStaging = Directory.EnumerateDirectories(work, "rename-recovery.relaxpack-stage-*").Single();
            heldStagingFile = new FileStream(Path.Combine(retryStaging, "nested", "app.txt"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite);
        }));
    }
    finally
    {
        heldBackupFile?.Dispose();
        heldStagingFile?.Dispose();
    }
    Require(failure.InnerException is AggregateException { InnerExceptions.Count: 2 }
        && failure.Message.Contains("The backup could not be restored", StringComparison.Ordinal)
        && !Directory.Exists(retryRoot) && retryStaging is not null
        && File.ReadAllText(Path.Combine(retryStaging, "nested", "app.txt")) == "version 2"
        && File.ReadAllText(Path.Combine(retryBackup, "nested", "app.txt")) == "version 1",
        "Blocked publication and restoration did not retain both versions and errors");
    bool recoveryRetried = false;
    using (var originalInput = File.OpenRead(first[0]))
    using (var originalArchive = Bundle.Open(originalInput))
    using (var recoveryLock = new FileStream(Path.Combine(retryBackup, "nested", "app.txt"), FileMode.Open,
        FileAccess.Read, FileShare.ReadWrite))
    {
        Installer.Apply(retryRoot, originalArchive, Bundle.ReadManifest(originalArchive), "repair", message =>
        {
            if (message.StartsWith("Windows deferred the recover rename", StringComparison.Ordinal))
            {
                recoveryRetried = true;
                recoveryLock.Dispose();
            }
        });
    }
    Require(recoveryRetried && File.ReadAllText(Path.Combine(retryRoot, "nested", "app.txt")) == "version 1"
        && !Directory.Exists(retryBackup), "Repair did not recover the previous installation after retrying the paused rename");
    RunProcess(second[0], 0, ["--silent", "--directory", retryRoot]);
    Require(File.ReadAllText(Path.Combine(retryRoot, "nested", "app.txt")) == "version 2",
        "The recovered installation could not be upgraded");
    RunProcess(second[0], 0, ["--silent", "--directory", retryRoot, "--uninstall"]);
    Require(!Directory.Exists(retryRoot), "Uninstall left the recovered test installation");
    Directory.Delete(retryStaging!, recursive: true);
}

using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    Run(second[0], 4);
Require(File.ReadAllText(file) == "version 1", "Failed upgrade changed the old installation");
File.WriteAllText(Path.Combine(root, "local-data.txt"), "keep");
Run(second[0], 4);
Require(File.ReadAllText(Path.Combine(root, "local-data.txt")) == "keep", "Upgrade removed local data");
File.Delete(Path.Combine(root, "local-data.txt"));

string backup = root + ".relaxpack-backup";
File.Delete(file);
Directory.Move(root, backup);
Run(first[0], 0, "--repair");
Require(File.ReadAllText(file) == "version 1" && !Directory.Exists(backup), "Interrupted repair did not recover");
Directory.Move(root, backup);
Directory.CreateDirectory(root);
Run(second[0], 4);
Require(Directory.Exists(root) && Directory.Exists(backup), "Recovery erased an unowned empty install root");
Directory.Delete(root);
Run(second[0], 0);
Require(File.ReadAllText(file) == "version 2" && !File.Exists(Path.Combine(root, "keep.txt"))
    && !Directory.Exists(backup), "Recovery or upgrade left incorrect files");
Run(first[0], 4);
Require(File.ReadAllText(file) == "version 2", "Downgrade changed files");
File.WriteAllText(Path.Combine(root, "local-data.txt"), "keep");
Run(second[0], 4, "--uninstall");
Require(File.Exists(file) && File.Exists(Path.Combine(root, "local-data.txt")), "Refused uninstall changed files");
File.Delete(Path.Combine(root, "local-data.txt"));
Run(second[0], 0, "--uninstall");
Require(!Directory.Exists(root), "Uninstall left an application directory");
Run(second[0], 0);
string removal = root + ".relaxpack-removal";
Directory.Move(root, removal);
File.Delete(Path.Combine(removal, "nested", "app.txt"));
Run(second[0], 0, "--uninstall");
Require(!Directory.Exists(root) && !Directory.Exists(removal), "Interrupted uninstall was not completed");

if (OperatingSystem.IsWindows())
{
    Run(second[0], 0);
    using var setupImage = File.OpenRead(second[0]);
    using var archive = Bundle.Open(setupImage);
    FileStream? occupiedFile = null;
    int commitRequests = 0;
    int renameRetries = 0;
    try
    {
        Installer.Apply(root, archive, Bundle.ReadManifest(archive), "uninstall", message =>
        {
            if (!message.StartsWith("Windows deferred the uninstall rename", StringComparison.Ordinal))
                return;
            renameRetries++;
            occupiedFile?.Dispose();
        }, beginCommit: () =>
        {
            commitRequests++;
            // Deny delete sharing after the ordinary file checks have passed.
            occupiedFile = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        });
    }
    finally { occupiedFile?.Dispose(); }
    Require(commitRequests == 1 && renameRetries == 1 && !Directory.Exists(root) && !Directory.Exists(removal),
        "Uninstall did not recover from a temporary rename conflict within the original commit");
}

string corrupt = Path.Combine(work, "corrupt.exe");
File.Copy(first[0], corrupt);
using (var stream = File.OpenWrite(corrupt))
{
    stream.Seek(-75, SeekOrigin.End);
    stream.WriteByte(0xFF);
}
Run(corrupt, 4);
Expect<InvalidDataException>(() => PackageCompiler.Inspect(corrupt));
using (var invalidSetup = File.OpenRead(corrupt))
using (var invalidEngine = new MemoryStream())
{
    Expect<InvalidDataException>(() => Bundle.CopyUnsignedEngine(invalidSetup, invalidEngine));
    Require(invalidEngine.Length == 0, "A corrupt setup wrote engine bytes before validation");
}
string mismatched = Path.Combine(work, "mismatched-hash.exe");
using (var payload = new MemoryStream())
{
    using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
    {
        using (var entry = zip.CreateEntry("files/test.txt").Open())
            entry.Write("a"u8);
        using var receipt = zip.CreateEntry(Bundle.ManifestName).Open();
        JsonSerializer.Serialize(receipt, new Manifest(1, project.Product, [new("test.txt", 1, new string('0', 64))]),
            PackJson.Default.Manifest);
    }
    File.Copy(engine, mismatched);
    using var setup = new FileStream(mismatched, FileMode.Append);
    payload.Position = 0;
    Bundle.Append(setup, payload);
}
Expect<InvalidDataException>(() => PackageCompiler.Inspect(mismatched));
Require(!Directory.Exists(root), "Corrupt package modified the target");
string published = Path.Combine(work, "published");
Directory.CreateDirectory(published);
File.Copy(engine, Path.Combine(published, "Example.Infer.exe"));
string runtimeConfig = Path.Combine(published, "Example.Infer.runtimeconfig.json");
File.WriteAllText(runtimeConfig, """
    {"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}
    """);
Require(DotNetArtifacts.InspectRuntimeRequirements(Path.Combine(published, "Example.Infer.exe")) is
    [{ Framework: "Microsoft.NETCore.App", MinimumVersion: "11.0.0", RollForward: "Minor" }], "Default framework requirement was not inferred");
File.WriteAllText(runtimeConfig, """
    {"runtimeOptions":{"rollForward":"Disable","frameworks":[
      {"name":"Microsoft.NETCore.App","version":"11.0.0"},
      {"name":"Microsoft.WindowsDesktop.App","version":"11.0.0","rollForward":"LatestPatch"}]}}
    """);
Require(DotNetArtifacts.InspectRuntimeRequirements(Path.Combine(published, "Example.Infer.exe")) is
    [{ ExactVersion: true, RollForward: null }, { ExactVersion: false, RollForward: null }],
    "Explicit framework policies were not inherited or overridden correctly");
File.WriteAllText(runtimeConfig, """
    {"runtimeOptions":{"rollForward":"LatestMajor","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}
    """);
Require(DotNetArtifacts.InspectRuntimeRequirements(Path.Combine(published, "Example.Infer.exe")) is [{ RollForward: "LatestMajor" }],
    "Explicit major roll-forward policy was not inferred");
File.WriteAllText(runtimeConfig, """
    {"runtimeOptions":{"rollForward":"Unrecognized","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}
    """);
Require(DotNetArtifacts.InspectRuntimeRequirements(Path.Combine(published, "Example.Infer.exe")) is null,
    "Import inferred a requirement despite a custom roll-forward policy");
var patchRequirement = new RuntimeRequirement("Microsoft.NETCore.App", "11.2.5", "x64");
var minorRequirement = patchRequirement with { RollForward = "Minor" };
var majorRequirement = patchRequirement with { RollForward = "LatestMajor" };
Require(patchRequirement.Accepts(new Version(11, 2, 6)) && !patchRequirement.Accepts(new Version(11, 3, 0))
    && minorRequirement.Accepts(new Version(11, 3, 0)) && !minorRequirement.Accepts(new Version(12, 0, 0))
    && majorRequirement.Accepts(new Version(12, 0, 0)) && !majorRequirement.Accepts(new Version(11, 2, 4)),
    "Runtime acceptance did not respect the minimum version and allowed branch");
Expect<InvalidDataException>(() => RuntimeRequirement.Validate([minorRequirement with { ExactVersion = true }]));
if (OperatingSystem.IsWindows())
    TestRuntimeRoots(work, nativeArchitecture);
var unavailable = new RuntimeRequirement("Microsoft.NETCore.App", "999.0.0", "x64", ExactVersion: true);
var unavailableDesktop = new RuntimeRequirement("Microsoft.WindowsDesktop.App", "999.0.0", "x64");
var requiringRuntime = PackageCompiler.Compile(project with
{
    RuntimeRequirements = [unavailable, unavailableDesktop]
}, projectPath, engine, Path.Combine(work, "runtime-required"));
Require(PackageCompiler.Inspect(requiringRuntime[0]).Manifest.RuntimeRequirements is [var requirement, var desktopRequirement]
    && requirement == unavailable && desktopRequirement == unavailableDesktop, "Runtime requirements did not survive packaging");
string runtimeLog = Path.Combine(work, "runtime-required-ja.log");
Run(requiringRuntime[0], 4, "--language", "ja-JP", "--log", runtimeLog);
string runtimeError = File.ReadAllText(runtimeLog);
Require(runtimeError.Contains("以下の .NET ランタイム", StringComparison.Ordinal)
    && runtimeError.Contains("Microsoft.NETCore.App 999.0.0 (x64) [厳密に一致するバージョン]", StringComparison.Ordinal)
    && runtimeError.Contains("Microsoft.WindowsDesktop.App 999.0.0 (x64)", StringComparison.Ordinal),
    "Missing runtime did not show localized guidance and the exact runtime identity");
Require(!Directory.Exists(root), "A missing runtime modified the installation directory");
Run(first[0], 0);
Run(requiringRuntime[0], 0, "--uninstall");
Require(!Directory.Exists(root), "A missing runtime prevented uninstall");
var optionalRuntimeProject = project with
{
    Components = [new InstallComponent("optional-app", "Optional application")],
    RuntimeRequirements = [unavailable with { Component = "optional-app" }]
};
Expect<InvalidDataException>(() => PackageCompiler.Plan(optionalRuntimeProject with { Components = null }, projectPath));
Require(DeploymentPlan.Create(optionalRuntimeProject, projectPath, []).RuntimeRequirements.Length == 0,
    "An unselected component contributed a runtime requirement to the plan");
Require(DeploymentPlan.Create(optionalRuntimeProject, projectPath, ["OPTIONAL-APP"]).RuntimeRequirements
    .SequenceEqual([unavailable]), "A selected component did not contribute its requirement to the plan");
var optionalSetup = PackageCompiler.Compile(optionalRuntimeProject, projectPath, engine, Path.Combine(work, "runtime-component"))[0];
Run(optionalSetup, 4, "--components", "optional-app");
Require(!Directory.Exists(root), "The selected component's missing runtime did not block installation");
Run(optionalSetup, 0, "--components", "");
Run(optionalSetup, 0, "--repair");
Run(optionalSetup, 0, "--uninstall");
Require(!Directory.Exists(root), "The component-scoped runtime prevented uninstall");
LicenseText[] licenseTexts = [new("en-US", "Test-only terms."), new("ja-JP", "試験用の文面です。")];
InstallerBranding[] branding = [new("en-US", "Example Setup", "English branding"), new("ja-JP", "テストセットアップ", "日本語の説明")];
Expect<InvalidDataException>(() => PackageCompiler.Plan(project with { Licenses = [licenseTexts[1]] }, projectPath));
Expect<InvalidDataException>(() => PackageCompiler.Plan(project with { Branding = [branding[1]] }, projectPath));
var licensed = PackageCompiler.Compile(project with { Licenses = licenseTexts, Branding = branding }, projectPath, engine, Path.Combine(work, "licensed"));
Require(DeploymentPlan.Create(project with { Licenses = licenseTexts }, projectPath).Operations
    .Single(operation => operation.Id == "accept-license").AppliesTo.SequenceEqual(["install", "upgrade", "repair"]),
    "Deployment plan did not describe license consent for the applicable operations");
var licensedManifest = PackageCompiler.Inspect(licensed[0]).Manifest;
Require(licensedManifest.Licenses!.SequenceEqual(licenseTexts), "License content was lost");
Require(licensedManifest.Branding!.SequenceEqual(branding), "Installer branding was lost");
Run(licensed[0], 5);
Require(!Directory.Exists(root), "Setup changed files before explicit license acceptance");
Run(licensed[0], 0, "--preview");
Require(!Directory.Exists(root), "Setup preview changed the target");
Run(licensed[0], 0, "--accept-license");
Run(licensed[0], 5, "--repair");
Run(licensed[0], 0, "--uninstall");
Require(!Directory.Exists(root), "License gate prevented uninstall");
Directory.CreateDirectory(Path.Combine(work, "extras"));
File.WriteAllText(Path.Combine(work, "extras", "manual.txt"), "Manual");
File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), Path.Combine(work, "extras", "mapped.exe"));
var componentProject = project with
{
    InstallDirectory = "{localAppData}/Example Programs/{productId}",
    Components = [new("manual", "Manual")],
    ComponentTranslations = [new("manual", "ja-JP", "マニュアル", "オフラインで読める説明書")],
    Sources = [.. project.Sources, new Source("extras", "extras", Component: "manual")]
};
var componentV1 = PackageCompiler.Compile(componentProject, projectPath, engine, Path.Combine(work, "component-v1"));
var defaultPlan = DeploymentPlan.Create(componentProject, projectPath);
var expandedPlan = DeploymentPlan.Create(componentProject, projectPath, ["MANUAL"]);
var componentFiles = PackageCompiler.Inspect(componentV1[0]).Manifest.Files;
Require(defaultPlan.PayloadBytes == componentFiles.Where(file => file.Component is null).Sum(file => file.Bytes)
    && expandedPlan.PayloadBytes == componentFiles.Sum(file => file.Bytes)
    && expandedPlan.PayloadBytes > defaultPlan.PayloadBytes,
    "Deployment plan byte totals did not match the selected files in Setup");
Require(defaultPlan.InstalledApp is null, "Plan reported registration without project opt-in");
var registrationProject = componentProject with
{
    Sources = [.. project.Sources, new Source("extras", "extras")],
    RegisterInstalledApp = true,
    InstalledAppIcon = "extras/mapped.exe"
};
var registrationPlan = DeploymentPlan.Create(registrationProject, projectPath);
Require(registrationPlan.InstalledApp is
    { RegistryHive: "HKCU", RegistryKey: "Software/Microsoft/Windows/CurrentVersion/Uninstall/RelaxPack.Example.Acceptance",
        IconDestination: "extras/mapped.exe" }
    && registrationPlan.Operations.Any(item => item.Id == "register-installed-app"), "Plan omitted user registration details");
Require(DeploymentPlan.Create(registrationProject with { Scope = "machine", InstallDirectory = null }, projectPath)
    .InstalledApp?.RegistryHive == "HKLM", "Machine registration plan used the wrong hive");
Expect<InvalidDataException>(() => DeploymentPlan.Create(registrationProject with { RegisterInstalledApp = false }, projectPath));
Expect<InvalidDataException>(() => DeploymentPlan.Create(componentProject with
    { RegisterInstalledApp = true, InstalledAppIcon = "extras/mapped.exe" }, projectPath, ["manual"]));
Require(defaultPlan.SelectedComponents.Length == 0 && defaultPlan.Files.All(item => item.Component is null),
    "Default deployment plan selected an optional component");
Require(expandedPlan.SelectedComponents is ["manual"] && expandedPlan.Files.Any(item => item.Destination == "extras/manual.txt")
    && expandedPlan.Operations.Any(item => item.Id == "remove-installation"), "Explicit deployment plan missed a component or operation");
Expect<InvalidDataException>(() => DeploymentPlan.Create(componentProject, projectPath, ["unknown"]));
Expect<InvalidDataException>(() => PackageCompiler.Plan(componentProject with
    { InstallDirectory = "{localAppData}/../escape" }, projectPath));
Expect<InvalidDataException>(() => PackageCompiler.Plan(componentProject with
    { InstallDirectory = "{localAppData}/{unknown}/app" }, projectPath));
var componentPackage = PackageCompiler.Inspect(componentV1[0]).Manifest;
Require(componentPackage.InstallDirectory == componentProject.InstallDirectory
    && InstallDirectory.RelativePath(componentPackage.InstallDirectory, componentPackage.Product.Id)
        == "Example Programs/Example.Acceptance", "Default install directory did not survive packaging");
var embeddedTranslations = PackageCompiler.Inspect(componentV1[0]).Manifest.ComponentTranslations;
Require(embeddedTranslations is [{ Language: "ja-JP", Description: "オフラインで読める説明書" }],
    "Component translation did not survive packaging");
string manual = Path.Combine(root, "extras", "manual.txt");
Run(componentV1[0], 4, "--components", "unknown");
Require(!Directory.Exists(root), "An unknown component changed the target");
Run(componentV1[0], 4, "--preview", "--components", "unknown");
Run(componentV1[0], 0, "--preview", "--components", "manual");
Require(!Directory.Exists(root), "Component preview created an installation directory");
Run(componentV1[0], 0);
Require(!File.Exists(manual), "An optional component installed by default");
Run(componentV1[0], 0, "--components", "manual");
Require(File.Exists(manual), "Requested component was missing");
using (var input = File.OpenRead(componentV1[0]))
using (var archive = Bundle.Open(input))
{
    var componentManifest = Bundle.ReadManifest(archive);
    Expect<OperationCanceledException>(() => Installer.Apply(root, archive, componentManifest, "install", _ => { },
        chooseComponent: (component, selected) =>
        {
            Require(component.Id == "manual" && selected, "Interactive selection lost the recorded default");
            throw new OperationCanceledException();
        }));
}
Require(File.Exists(manual), "Cancelling component selection altered the existing installation");
File.Delete(manual);
Run(componentV1[0], 0, "--repair");
Require(File.Exists(manual), "Repair lost the installed component selection");
var componentV2 = PackageCompiler.Compile(componentProject with
    { Compression = "solidBrotli", Product = componentProject.Product with { Version = "2.0" } },
    projectPath, engine, Path.Combine(work, "component-v2"));
var solidPackage = PackageCompiler.Inspect(componentV2[0]).Manifest;
Require(solidPackage.Format == Bundle.SolidFormat
    && solidPackage.Files.OrderBy(file => file.Path, StringComparer.Ordinal)
        .SequenceEqual(componentFiles.OrderBy(file => file.Path, StringComparer.Ordinal)),
    "Solid package did not preserve the file inventory and hashes");
using (var portable = ZipFile.OpenRead(componentV2[1]))
    Require(portable.Entries.Count == componentFiles.Length
        && componentFiles.All(file => portable.GetEntry(file.Path)?.Length == file.Bytes),
        "Solid package did not generate a standard portable ZIP");
var mappedStart = new ProcessStartInfo(Path.Combine(root, "extras", "mapped.exe"))
{
    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
};
using (var mapped = Process.Start(mappedStart) ?? throw new IOException("Cannot start the mapped-file fixture."))
{
    try
    {
        mapped.StandardInput.WriteLine("fixture");
        mapped.StandardInput.Flush();
        Require(!mapped.HasExited, "Mapped-file fixture exited unexpectedly");
        Run(componentV2[0], 4);
        Run(componentV1[0], 4, "--uninstall");
        string receipt = File.ReadAllText(Path.Combine(root, Paths.ReceiptName));
        Require(JsonSerializer.Deserialize(receipt, PackJson.Default.Manifest)?.Product.Version == "1.0",
            "A mapped process allowed setup to change the receipt");
        Require(!Directory.Exists(root + ".relaxpack-backup") && !Directory.Exists(root + ".relaxpack-removal"),
            "A mapped process allowed setup to begin committing");
    }
    finally
    {
        mapped.StandardInput.Close();
        if (!mapped.WaitForExit(5000))
            mapped.Kill();
    }
}
Run(componentV2[0], 0);
Require(File.Exists(manual), "Upgrade lost the installed component selection");
Run(componentV2[0], 0, "--uninstall");
Require(!Directory.Exists(root), "Component uninstall left files");
TestDeduplicatedPackage(engine, Path.Combine(work, "deduplicated-components"));
string launchSource = Directory.CreateDirectory(Path.Combine(work, "launch-app")).FullName;
string originalLaunchFile = Path.Combine(launchSource, "app.exe");
File.Copy(Path.Combine(Environment.SystemDirectory, "findstr.exe"), originalLaunchFile);
var launchProject = project with { Sources = [new("launch-app")], LaunchAfterInstall = "app.exe" };
var launchSetup = PackageCompiler.Compile(launchProject, projectPath, engine, Path.Combine(work, "launch"))[0];
var launchManifest = PackageCompiler.Inspect(launchSetup).Manifest;
Require(launchManifest.LaunchAfterInstall == "app.exe"
    && DeploymentPlan.Create(launchProject, projectPath).LaunchAfterInstall == "app.exe", "Launch target was omitted from the package or plan");
Require(DeploymentPlan.Create(launchProject, projectPath).Operations
    .Single(operation => operation.Id == "offer-launch").RequiredAccess == "graphical-non-elevated-user-confirmation",
    "Deployment plan did not identify the launch prompt's session requirements");
Expect<InvalidDataException>(() => PackageCompiler.Plan(launchProject with { Scope = "machine" }, projectPath));
Expect<InvalidDataException>(() => PackageCompiler.Plan(launchProject with { LaunchAfterInstall = "missing.exe" }, projectPath));
Run(launchSetup, 0, "--preview");
Run(launchSetup, 0);
if (OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
{
    string deployedLaunchFile = Path.Combine(root, "app.exe");
    var launchFile = launchManifest.Files.Single();
    File.AppendAllText(deployedLaunchFile, "changed");
    Expect<InvalidDataException>(() => Installer.LaunchInstalledApplication(root, launchFile));
    File.Copy(originalLaunchFile, deployedLaunchFile, overwrite: true);
    using var launched = Installer.LaunchInstalledApplication(root, launchFile);
    Require(launched.WaitForExit(10000), "Verified launch did not exit within the test timeout");
}
else if (OperatingSystem.IsWindows())
    Expect<UnauthorizedAccessException>(() => Installer.LaunchInstalledApplication(root, launchManifest.Files.Single()));
Run(launchSetup, 0, "--uninstall");
var folders = new ShortcutFolders(Directory.CreateDirectory(Path.Combine(work, "Desktop")).FullName,
    Directory.CreateDirectory(Path.Combine(work, "Programs")).FullName);
var shortcutPackage = project with
{
    Sources = launchProject.Sources,
    Shortcuts = [new("Example app", "desktop", "app.exe"), new("Example app", "startMenu", "app.exe", "Example tools")]
};
Expect<InvalidDataException>(() => Shortcut.Validate([new("Example app", "startMenu", "app.exe", "..")]));
Expect<InvalidDataException>(() => Shortcut.Validate([new("Example app", "desktop", "app.exe", "Unexpected group")]));
var shortcutsV1 = PackageCompiler.Compile(shortcutPackage, projectPath, engine, Path.Combine(work, "shortcuts-v1"));
Require(DeploymentPlan.Create(shortcutPackage, projectPath).Operations.Any(operation =>
    operation.Id == "reconcile-shortcuts" && operation.RequiredAccess == "write-current-user-shell-folders"),
    "Plan omitted shortcut access");
var shortcutsV2 = PackageCompiler.Compile(shortcutPackage with
{
    Product = shortcutPackage.Product with { Version = "2.0" },
    Shortcuts = [new("Example app", "startMenu", "app.exe", "Example tools")]
}, projectPath, engine, Path.Combine(work, "shortcuts-v2"));
string desktopLink = Path.Combine(folders.Desktop, "Example app.lnk");
string menuGroup = Path.Combine(folders.StartMenu, "Example tools");
string menuLink = Path.Combine(menuGroup, "Example app.lnk");
File.WriteAllText(menuGroup, "unowned blocking file");
Expect<IOException>(() => ApplyShortcutTest(shortcutsV1[0], "install"));
Require(!Directory.Exists(root) && File.ReadAllText(menuGroup) == "unowned blocking file",
    "Setup replaced an unowned file at the shortcut group location");
File.Delete(menuGroup);
File.WriteAllText(desktopLink, "unowned");
Expect<IOException>(() => ApplyShortcutTest(shortcutsV1[0], "install"));
Require(!Directory.Exists(root) && File.ReadAllText(desktopLink) == "unowned" && !File.Exists(menuLink),
    "Shortcut conflict affected existing files");
File.Delete(desktopLink);
ApplyShortcutTest(shortcutsV1[0], "install");
Require(File.Exists(desktopLink) && File.Exists(menuLink), "Install did not create both shortcuts");
byte[] previouslyGeneratedLink = File.ReadAllBytes(desktopLink);
string otherMenuFile = Path.Combine(menuGroup, "notes.txt");
File.WriteAllText(otherMenuFile, "unowned");
File.Delete(menuLink);
ApplyShortcutTest(shortcutsV1[0], "repair");
Require(File.Exists(menuLink), "Repair did not recreate the missing shortcut");
ApplyShortcutTest(shortcutsV2[0], "install");
Require(!File.Exists(desktopLink) && File.Exists(menuLink), "Upgrade did not remove only the obsolete shortcut");
Directory.Move(root, root + ".relaxpack-removal");
ApplyShortcutTest(shortcutsV2[0], "uninstall");
Require(!File.Exists(menuLink) && !Directory.Exists(root + ".relaxpack-removal"), "Resumed uninstall left shortcut state");
Require(File.ReadAllText(otherMenuFile) == "unowned", "Uninstall changed unrelated group content");
File.WriteAllBytes(desktopLink, previouslyGeneratedLink);
Expect<IOException>(() => ApplyShortcutTest(shortcutsV1[0], "install"));
Require(!Directory.Exists(root) && File.ReadAllBytes(desktopLink).SequenceEqual(previouslyGeneratedLink),
    "Setup adopted an existing shortcut without a receipt");
File.Delete(desktopLink);
ApplyShortcutTest(shortcutsV1[0], "install");
Require(File.ReadAllBytes(desktopLink).SequenceEqual(previouslyGeneratedLink),
    "The shortcut collision fixture did not match the generated link");
ApplyShortcutTest(shortcutsV1[0], "uninstall");
var optionalShortcuts = shortcutPackage with
{
    Components = [new("desktop", "Desktop shortcut")],
    Shortcuts = [shortcutPackage.Shortcuts![0] with { Component = "desktop" }, shortcutPackage.Shortcuts[1]]
};
Require(DeploymentPlan.Create(optionalShortcuts, projectPath).Shortcuts is [{ Location: "startMenu" }]
    && DeploymentPlan.Create(optionalShortcuts, projectPath, ["desktop"]).Shortcuts.Length == 2,
    "Shortcut plan ignored component selection");
Expect<InvalidDataException>(() => PackageCompiler.Plan(optionalShortcuts with { Components = null }, projectPath));
var optionalV1 = PackageCompiler.Compile(optionalShortcuts, projectPath, engine, Path.Combine(work, "optional-shortcut-v1"))[0];
var optionalV2 = PackageCompiler.Compile(optionalShortcuts with { Product = project.Product with { Version = "2.0" } },
    projectPath, engine, Path.Combine(work, "optional-shortcut-v2"))[0];
ApplyShortcutTest(optionalV1, "install");
Require(File.Exists(menuLink) && !File.Exists(desktopLink), "Default install created an unselected shortcut");
ApplyShortcutTest(optionalV1, "install", ["desktop"]);
ApplyShortcutTest(optionalV2, "install");
File.Delete(desktopLink);
ApplyShortcutTest(optionalV2, "repair");
Require(File.Exists(desktopLink), "Upgrade or repair lost the selected desktop shortcut");
ApplyShortcutTest(optionalV2, "uninstall");
Require(!File.Exists(desktopLink) && !File.Exists(menuLink), "Optional shortcut uninstall left an owned link");

const string registryKey = "Software/RelaxPack/Acceptance";
var userRegistry = new AcceptanceRegistry();
var registryProject = project with
{
    Registry = [new(registryKey, "", "{installDir}")],
    EnvironmentVariables = [new("EXAMPLE_HOME", "{installDir}")]
};
var registryV1 = PackageCompiler.Compile(registryProject, projectPath, engine, Path.Combine(work, "registry-v1"));
var registryOperations = DeploymentPlan.Create(registryProject, projectPath).Operations;
Require(registryOperations.Any(operation => operation.Id == "reconcile-registry")
    && registryOperations.Any(operation => operation.Id == "reconcile-environment"), "Plan omitted user registry operations");
var registryPreview = DeploymentPlan.Create(registryProject with
{
    Registry = [.. registryProject.Registry!, new(registryKey, "Expandable", "%LOCALAPPDATA%", ExpandString: true),
        new(registryKey, "Dword", "1", Dword: true), new(registryKey, "Qword", "1", Qword: true)]
}, projectPath);
Require(registryPreview.RegistryTargets.SequenceEqual(new PlannedRegistryTarget[]
{
    new("HKCU", registryKey, "", "REG_SZ"),
    new("HKCU", registryKey, "Expandable", "REG_EXPAND_SZ"),
    new("HKCU", registryKey, "Dword", "REG_DWORD"),
    new("HKCU", registryKey, "Qword", "REG_QWORD"),
    new("HKCU", "Environment", "EXAMPLE_HOME", "REG_SZ")
}), "Plan did not report the addresses and types written by user registry operations");
var registryV2 = PackageCompiler.Compile(registryProject with
{
    Product = registryProject.Product with { Version = "2.0" },
    Registry = [new(registryKey, "", "{installDir}/v2"), new(registryKey, "version", "2.0")]
}, projectPath, engine, Path.Combine(work, "registry-v2"));
userRegistry.Write(registryKey, "", root);
Expect<IOException>(() => ApplyRegistryTest(registryV1[0], "install"));
Require(!Directory.Exists(root), "Setup claimed an identical but unowned registry value");
userRegistry.Delete(registryKey, "");
userRegistry.Write(registryKey, "unrelated", "keep");
ApplyRegistryTest(registryV1[0], "install");
Require(Equals(userRegistry.Read(registryKey, ""), root), "Setup did not expand the registry value");
Require(Equals(userRegistry.Read("Environment", "EXAMPLE_HOME"), root) && userRegistry.EnvironmentNotifications == 1,
    "Setup did not publish the user environment");
userRegistry.WritesBeforeFailure = 1;
Expect<IOException>(() => ApplyRegistryTest(registryV2[0], "install"));
var restoredReceipt = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(root, Paths.ReceiptName)), PackJson.Default.Manifest);
Require(restoredReceipt?.Product.Version == "1.0" && !Directory.Exists(root + ".relaxpack-backup"),
    "A failed registry update did not restore the prior installation");
Require(Equals(userRegistry.Read(registryKey, ""), root) && userRegistry.Read(registryKey, "version") is null,
    "A failed registry update did not undo the partial write");
userRegistry.WritesBeforeFailure = 1;
userRegistry.WriteFailuresRemaining = 2;
var interruptedRollback = Expect<IOException>(() => ApplyRegistryTest(registryV2[0], "install"));
Require(interruptedRollback.InnerException is AggregateException { InnerExceptions.Count: 2 },
    "A rollback failure did not report both errors");
string registryBackup = root + ".relaxpack-backup";
var pendingReceipt = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(root, Paths.ReceiptName)), PackJson.Default.Manifest);
var backupReceipt = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(registryBackup, Paths.ReceiptName)), PackJson.Default.Manifest);
Require(pendingReceipt?.Product.Version == "2.0" && backupReceipt?.Product.Version == "1.0",
    "A rollback failure discarded an installation receipt");
ApplyRegistryTest(registryV2[0], "install");
Require(Equals(userRegistry.Read(registryKey, ""), root + "/v2")
    && Equals(userRegistry.Read(registryKey, "version"), "2.0") && !Directory.Exists(registryBackup),
    "Retry did not reconcile the registry and remove the verified backup");
userRegistry.Write("Environment", "EXAMPLE_HOME", "changed-by-user");
Expect<IOException>(() => ApplyRegistryTest(registryV2[0], "uninstall"));
Require(Directory.Exists(root) && Equals(userRegistry.Read("Environment", "EXAMPLE_HOME"), "changed-by-user"),
    "Uninstall changed a user-modified environment variable");
userRegistry.Write("Environment", "EXAMPLE_HOME", root);
ApplyRegistryTest(registryV2[0], "uninstall");
Require(userRegistry.Read(registryKey, "") is null && Equals(userRegistry.Read(registryKey, "unrelated"), "keep"),
    "Uninstall did not limit registry cleanup to the owned value");
Require(userRegistry.Read("Environment", "EXAMPLE_HOME") is null && userRegistry.EnvironmentNotifications > 1,
    "Uninstall did not clean up or notify the user environment");
if (OperatingSystem.IsWindows())
{
    string dwordKey = $"Software/RelaxPack/Acceptance-{Guid.NewGuid():N}";
    const string valueName = "Flags";
    const string maximum = "4294967295";
    var dwordProject = project with { Registry = [new(dwordKey, valueName, maximum, Dword: true)] };
    Expect<InvalidDataException>(() => PackageCompiler.Plan(dwordProject with
        { Registry = [new(dwordKey, valueName, "4294967296", Dword: true)] }, projectPath));
    var dwordSetup = PackageCompiler.Compile(dwordProject, projectPath, engine, Path.Combine(work, "registry-dword"))[0];
    Run(dwordSetup, 0);
    string nativeKey = dwordKey.Replace('/', '\\');
    using (var key = Registry.CurrentUser.OpenSubKey(nativeKey, writable: true))
    {
        Require(key is not null && key.GetValueKind(valueName) == RegistryValueKind.DWord && Equals(key.GetValue(valueName), -1),
            "Setup did not write the full unsigned DWORD range");
        key!.SetValue(valueName, maximum, RegistryValueKind.String);
        string conflictLog = Path.Combine(work, "registry-conflict.log");
        string conflict = RunProcess(dwordSetup, 4,
            ["--silent", "--directory", root, "--uninstall", "--language", "en-US", "--log", conflictLog]);
        Require(conflict.Contains("An existing registry value conflicts with this operation.", StringComparison.Ordinal)
            && conflict.Contains($"HKCU/{dwordKey}", StringComparison.Ordinal)
            && conflict.Contains(valueName, StringComparison.Ordinal)
            && File.ReadAllText(conflictLog).Contains("Registry value is unowned or was modified", StringComparison.Ordinal)
            && File.ReadAllText(conflictLog).Contains("RESULT FAILED exitCode=4 exception=RegistryValueConflictException", StringComparison.Ordinal)
            && File.ReadAllText(conflictLog).Contains("An existing registry value conflicts with this operation.", StringComparison.Ordinal),
            "Registry conflict did not report the registry address and original diagnostic");
        Require(Equals(key.GetValue(valueName), maximum) && Directory.Exists(root), "Uninstall overwrote a changed registry type");
        key.SetValue(valueName, -1, RegistryValueKind.DWord);
        Run(dwordSetup, 0, "--uninstall");
        Require(key.GetValue(valueName) is null, "Uninstall left an owned DWORD");
    }
    Registry.CurrentUser.DeleteSubKey(nativeKey, throwOnMissingSubKey: false);

    const string qwordMaximum = "18446744073709551615";
    var qwordEntry = new RegistryString(dwordKey, valueName, qwordMaximum, Qword: true);
    var qwordProject = project with { Registry = [qwordEntry] };
    Expect<InvalidDataException>(() => PackageCompiler.Plan(qwordProject with
        { Registry = [qwordEntry with { Value = "18446744073709551616" }] }, projectPath));
    Expect<InvalidDataException>(() => PackageCompiler.Plan(qwordProject with
        { Registry = [qwordEntry with { Dword = true }] }, projectPath));
    var qwordSetup = PackageCompiler.Compile(qwordProject, projectPath, engine, Path.Combine(work, "registry-qword"))[0];
    Run(qwordSetup, 0);
    using (var key = Registry.CurrentUser.OpenSubKey(nativeKey))
    {
        Require(key is not null && key.GetValueKind(valueName) == RegistryValueKind.QWord && Equals(key.GetValue(valueName), -1L),
            "Setup did not write the full unsigned QWORD range");
        Run(qwordSetup, 0, "--uninstall");
        Require(key!.GetValue(valueName) is null, "Uninstall left an owned QWORD");
    }
    Registry.CurrentUser.DeleteSubKey(nativeKey, throwOnMissingSubKey: false);

    const string expandableText = @"%LOCALAPPDATA%\Example";
    var expandableEntry = new RegistryString(dwordKey, valueName, expandableText, ExpandString: true);
    var expandableProject = project with { Registry = [expandableEntry] };
    Expect<InvalidDataException>(() => PackageCompiler.Plan(expandableProject with
        { Registry = [expandableEntry with { Qword = true, Value = "1" }] }, projectPath));
    var expandableSetup = PackageCompiler.Compile(expandableProject, projectPath, engine, Path.Combine(work, "registry-expandable"))[0];
    Run(expandableSetup, 0);
    using (var key = Registry.CurrentUser.OpenSubKey(nativeKey, writable: true))
    {
        Require(key is not null && key.GetValueKind(valueName) == RegistryValueKind.ExpandString
            && Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), expandableText)
            && Equals(key.GetValue(valueName), Environment.ExpandEnvironmentVariables(expandableText)),
            "Setup did not preserve the expandable registry text and its type");
        key!.SetValue(valueName, expandableText, RegistryValueKind.String);
        Run(expandableSetup, 4, "--uninstall");
        Require(Equals(key.GetValue(valueName), expandableText) && Directory.Exists(root),
            "Uninstall accepted a registry value with a different type");
        key.SetValue(valueName, expandableText, RegistryValueKind.ExpandString);
        Run(expandableSetup, 0, "--uninstall");
        Require(key.GetValue(valueName) is null, "Uninstall left an owned expandable string");
    }
    Registry.CurrentUser.DeleteSubKey(nativeKey, throwOnMissingSubKey: false);
}
userRegistry.WritesBeforeFailure = 1;
Expect<IOException>(() => ApplyRegistryTest(registryV2[0], "install"));
Require(!Directory.Exists(root) && userRegistry.Read(registryKey, "") is null
    && Equals(userRegistry.Read(registryKey, "unrelated"), "keep"),
    "A failed first install left an owned file or registry value");
string actionSource = Directory.CreateDirectory(Path.Combine(work, "action-app")).FullName;
File.Copy(engine, Path.Combine(actionSource, "app.exe"));
var actionsProject = project with
{
    Sources = [new("action-app")],
    Actions = new[] { "preInstall", "postInstall", "preUninstall", "postUninstall" }
        .Select(phase => new InstallAction(phase, "app.exe", ["--version"])).ToArray()
};
var operationPlan = DeploymentPlan.Create(actionsProject, projectPath);
var actionConsent = operationPlan.Operations.Single(operation => operation.Id == "authorize-external-actions");
Require(actionConsent.AppliesTo.SequenceEqual(["install", "upgrade", "uninstall"])
    && actionConsent.RequiredAccess == "interactive-consent-or-silent-allow-actions-option",
    "The deployment plan did not describe consent for all applicable action phases");
Require(operationPlan.Operations.Any(operation => operation.Id == "acquire-transaction-lock")
    && operationPlan.Operations.Any(operation => operation.Id == "recover-interrupted-transaction"),
    "The deployment plan omitted transaction locking or recovery");
var installActionPlan = DeploymentPlan.Create(actionsProject with { Actions = [new("postInstall", "app.exe")] }, projectPath);
Require(installActionPlan.Operations.Single(operation => operation.Id == "authorize-external-actions")
    .AppliesTo.SequenceEqual(["install", "upgrade"]), "An install-only action was listed for uninstall or repair");
var actionPackage = PackageCompiler.Compile(actionsProject, projectPath, engine, Path.Combine(work, "actions"));
string cancelledLog = Path.Combine(work, "actions-cancelled.log");
Run(actionPackage[0], 5, "--language", "ja-JP", "--log", cancelledLog);
Require(File.ReadAllText(cancelledLog).Contains("RESULT CANCELLED exitCode=5", StringComparison.Ordinal)
    && File.ReadAllText(cancelledLog).Contains("操作をキャンセルしました。", StringComparison.Ordinal),
    "Setup did not log the outcome and localized cancellation text");
Require(!Directory.Exists(root), "Setup ran without action authorization");
string installLog = Path.Combine(work, "actions-install.log");
string uninstallLog = Path.Combine(work, "actions-uninstall.log");
Run(actionPackage[0], 0, "--allow-actions", "--log", installLog);
Require(File.ReadAllText(installLog).Contains("Running preInstall") && File.ReadAllText(installLog).Contains("Running postInstall")
    && File.ReadAllText(installLog).Contains("RESULT SUCCESS exitCode=0", StringComparison.Ordinal),
    "Setup did not run both install actions");
Run(actionPackage[0], 0, "--uninstall", "--allow-actions", "--log", uninstallLog);
Require(!Directory.Exists(root) && File.ReadAllText(uninstallLog).Contains("Running preUninstall")
    && File.ReadAllText(uninstallLog).Contains("Running postUninstall"), "Setup did not run both uninstall actions");
var failurePackage = PackageCompiler.Compile(actionsProject with { Actions = [new("preInstall", "app.exe", ["--bad-option"])] },
    projectPath, engine, Path.Combine(work, "failed-action"));
Run(failurePackage[0], 4, "--allow-actions");
Require(!Directory.Exists(root), "A failed preInstall action committed the application directory");
var machineProject = project with { Scope = "machine" };
Expect<InvalidDataException>(() => PackageCompiler.Plan(machineProject with
    { Shortcuts = [new("Invalid machine shortcut", "desktop", "nested/app.exe")] }, projectPath));
var machinePackage = PackageCompiler.Compile(machineProject, projectPath, engine, Path.Combine(work, "machine"));
Require(PackageCompiler.Inspect(machinePackage[0]).Manifest.Scope == "machine"
    && DeploymentPlan.Create(machineProject, projectPath).DirectoryTemplate == InstallDirectory.MachineDefault,
    "Machine scope did not survive packaging or planning");
Require(DeploymentPlan.Create(machineProject, projectPath).Operations
    .Single(operation => operation.Id == "authorize-machine-installation").AppliesTo.Contains("uninstall"),
    "Deployment plan did not identify elevation requirements for machine uninstall");
Run(machinePackage[0], 4);
Require(!Directory.Exists(root), "Machine setup accepted an arbitrary directory override");
if (OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
{
    RunProcess(machinePackage[0], 0, ["--silent", "--preview"]);
    RunProcess(machinePackage[0], 4, ["--silent"]);
}
var serviceFixture = new InstallService("Example.Acceptance.Worker", "Acceptance Worker", "app.exe");
var withService = project with { Scope = "machine", Sources = actionsProject.Sources, Services = [serviceFixture] };
Require(DeploymentPlan.Create(withService, projectPath).Operations.Any(operation =>
    operation.Id == "reconcile-services" && operation.RequiredAccess == "administer-local-service-control-manager"),
    "Plan omitted service administration access");
Expect<InvalidDataException>(() => PackageCompiler.Plan(withService with { Scope = "user" }, projectPath));
var servicePackage = PackageCompiler.Compile(withService, projectPath, engine, Path.Combine(work, "service"));
Require(PackageCompiler.Inspect(servicePackage[0]).Manifest.Services is [var declared] && declared == serviceFixture,
    "Service declaration did not survive package compilation");
var scm = new AcceptanceServices();
var serviceDeployment = new ServiceDeployment(scm, root, project.Product.Id);
serviceDeployment.Update(null, [serviceFixture], verifyOnly: true);
Require(scm.State is null, "Service preflight changed SCM state");
serviceDeployment.Update(null, [serviceFixture]);
Require(scm.State?.Registration.BinaryCommand == $"\"{Path.Combine(root, "app.exe")}\"",
    "Service command must quote the installed executable path");
Expect<IOException>(() => serviceDeployment.Update(null, [serviceFixture], verifyOnly: true));
scm.State = scm.State! with { Stopped = false };
Expect<IOException>(() => serviceDeployment.Update([serviceFixture], null, verifyOnly: true));
scm.State = scm.State! with { Stopped = true };
var modifiedService = serviceFixture with { DisplayName = "Updated Worker", AutomaticStart = true };
serviceDeployment.Update([serviceFixture], [modifiedService]);
serviceDeployment.Update([serviceFixture], [modifiedService]); // replay after SCM change and before cleanup
Require(scm.State?.Registration is { AutomaticStart: true } updated && updated.DisplayName == modifiedService.DisplayName,
    "Service recovery did not retain the update");
Expect<IOException>(() => serviceDeployment.Update([serviceFixture with { DisplayName = modifiedService.DisplayName }],
    null, verifyOnly: true));
serviceDeployment.Update([modifiedService], null);
Require(scm.State is null, "Service uninstall did not remove the owned registration");

void ApplyRegistryTest(string setup, string action)
{
    using var input = File.OpenRead(setup);
    using var archive = Bundle.Open(input);
    Installer.Apply(root, archive, Bundle.ReadManifest(archive), action, _ => { }, userRegistry: userRegistry);
}

void ApplyShortcutTest(string setup, string action, string[]? components = null)
{
    using var input = File.OpenRead(setup);
    using var archive = Bundle.Open(input);
    Installer.Apply(root, archive, Bundle.ReadManifest(archive), action, _ => { }, requestedComponents: components, shortcutFolders: folders);
}
if (args.Length == 4)
{
    string signedProductId = $"Example.Signed.{Guid.NewGuid():N}";
    var signed = PackageCompiler.Compile(project with
    {
        Product = project.Product with { Id = signedProductId },
        InstallerCatalogs = [new("fr", new() { ["complete"] = "Installation terminée." })]
    }, projectPath, engine, Path.Combine(work, "signed"),
        new AuthenticodeOptions(args[2], args[3]));
    using (var executable = File.OpenRead(signed[0]))
    {
        Require(Bundle.GetPayloadEnd(executable) < executable.Length, "Signed package has no certificate table");
        using var extracted = new MemoryStream();
        Expect<InvalidDataException>(() => Bundle.CopyUnsignedEngine(executable, extracted));
        Require(extracted.Length == 0, "Signed setup wrote untrusted engine bytes");
        using var archive = Bundle.Open(executable, out var uninstaller);
        using (uninstaller)
        {
            Bundle.ReadManifest(archive);
            Require(uninstaller.Length == executable.Length, "Signed uninstaller copy would lose its signature");
        }
        executable.Position = 0;
        string checksum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(executable));
        Require(File.ReadAllLines(signed[^1])[0] == $"{checksum} *{Path.GetFileName(signed[0])}",
            "Checksum does not cover the signed executable");
    }
    Run(signed[0], 0);
    Run(signed[0], 0, "--uninstall");
    Console.WriteLine("PASS: Authenticode signed setup inspection and silent lifecycle.");
    if (OperatingSystem.IsWindows() && !MachineInstall.IsAdministrator())
    {
        Run(signed[0], 0, "--register-app");
        string key = InstalledAppRegistration.Key(signedProductId).Replace('/', '\\');
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(signed[0])));
        string cachedSetup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxPack", "Uninstallers", hash + ".exe");
        var uninstall = new[] { "--uninstall-receipt", "--product-id", signedProductId, "--directory", root, "--silent" };
        using (var registration = Registry.CurrentUser.OpenSubKey(key))
        {
            Require((string?)registration?.GetValue("QuietUninstallString") ==
                $"\"{cachedSetup}\" --uninstall-receipt --product-id {signedProductId} --directory \"{root}\" --silent",
                "Installed Apps did not register the signed cached setup");
            long payloadBytes = PackageCompiler.Inspect(signed[0]).Manifest.Files.Sum(file => file.Bytes);
            Require(registration!.GetValueKind("EstimatedSize") == RegistryValueKind.DWord
                && Equals(registration.GetValue("EstimatedSize"), (int)Math.Ceiling(payloadBytes / 1024.0)),
                "Installed Apps did not report the payload size in KiB");
        }
        Require(File.ReadAllBytes(cachedSetup).AsSpan().SequenceEqual(File.ReadAllBytes(signed[0])),
            "Cached uninstaller did not preserve the signed setup bytes");
        File.AppendAllText(cachedSetup, "modified");
        try
        {
            Run(signed[0], 4, "--repair", "--register-app");
            Require(Directory.Exists(root) && File.ReadAllBytes(cachedSetup).Length > new FileInfo(signed[0]).Length,
                "Repair replaced a modified cached uninstaller or removed the application");
        }
        finally { File.Copy(signed[0], cachedSetup, overwrite: true); }
        Run(signed[0], 0, "--repair", "--register-app");
        RunProcess(cachedSetup, 0, uninstall);
        using var removedRegistration = Registry.CurrentUser.OpenSubKey(key);
        Require(!Directory.Exists(root) && removedRegistration?.GetValue("QuietUninstallString") is null
            && removedRegistration?.GetValue("EstimatedSize") is null,
            "Signed cached uninstall left the app or its uninstall command");
        Console.WriteLine("PASS: signed Installed Apps registration, repair and cached uninstall.");
    }
}
var customCatalogSetup = PackageCompiler.Compile(project with
{
    InstallerCatalogs =
    [
        new("en-US", new() { ["complete"] = "Example package finished." }),
        new("fr", new() { ["complete"] = "Installation terminée." }),
        new("zh", new() { ["complete"] = "安装完成。" }),
        new("zh-Hant", new() { ["complete"] = "安裝完成。" }),
        new("zh-Hant-HK", new() { ["cancel"] = "已取消。" })
    ]
}, projectPath, engine, Path.Combine(work, "custom-catalog"));
string frenchLog = Path.Combine(work, "catalog-fr.log");
Run(customCatalogSetup[0], 0, "--language", "fr-CA", "--log", frenchLog);
Require(File.ReadAllText(frenchLog).Contains("Installation terminée.", StringComparison.Ordinal),
    "Package catalog did not fall back from fr-CA to fr");
string traditionalLog = Path.Combine(work, "catalog-traditional.log");
Run(customCatalogSetup[0], 0, "--language", "zh-Hant-HK", "--repair", "--log", traditionalLog);
Require(File.ReadAllText(traditionalLog).Contains("安裝完成。", StringComparison.Ordinal),
    "Partial regional catalog did not inherit from the nearer script catalog");
string japaneseLog = Path.Combine(work, "catalog-ja.log");
Run(customCatalogSetup[0], 0, "--language", "ja-JP", "--repair", "--log", japaneseLog);
Require(File.ReadAllText(japaneseLog).Contains("操作が完了しました。", StringComparison.Ordinal),
    "English package overrides masked the built-in Japanese text");
string catalogOverride = Path.Combine(work, "override.json");
File.WriteAllText(catalogOverride, "{\"complete\":\"Uninstalled with the external catalog.\"}");
string overrideLog = Path.Combine(work, "catalog-override.log");
Run(customCatalogSetup[0], 0, "--uninstall", "--language", "fr-CA", "--language-file", catalogOverride, "--log", overrideLog);
Require(File.ReadAllText(overrideLog).Contains("Uninstalled with the external catalog.", StringComparison.Ordinal),
    "External catalog did not override the package catalog");
Console.WriteLine($"PASS: packaging, reproducibility, silent lifecycle, recovery, data protection and tampering. Artifacts: {work}");
return 0;

void Run(string setup, int expected, params string[] options)
    => RunProcess(setup, expected, ["--silent", "--directory", root, .. options]);

static string RunProcess(string setup, int expected, string[] options)
{
    var start = new ProcessStartInfo(setup) { UseShellExecute = false, RedirectStandardError = true };
    foreach (var value in options)
        start.ArgumentList.Add(value);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Setup.exe.");
    string error = process.StandardError.ReadToEnd();
    process.WaitForExit();
    Require(process.ExitCode == expected, $"Setup returned {process.ExitCode}; expected {expected}. {error}");
    return error;
}

static T Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T error) { return error; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void TestDeduplicatedPackage(string engine, string work)
{
    string installed = Path.Combine(work, "installed");
    string projectPath = Path.Combine(work, "project.json");
    const string content = "identical bytes in every component";
    foreach (string group in new[] { "base", "alpha", "beta" })
    {
        string source = Directory.CreateDirectory(Path.Combine(work, group)).FullName;
        File.WriteAllText(Path.Combine(source, "first.txt"), content);
        File.WriteAllText(Path.Combine(source, "second.txt"), content);
    }
    var project = new Project(1, new Product("Example.Deduplicated", "Deduplicated", "1.0", "Example"),
        [new("base", "base"), new("alpha", "alpha", Component: "alpha"), new("beta", "beta", Component: "beta")],
        PortableZip: true, Components: [new("alpha", "Alpha"), new("beta", "Beta")], Compression: "solidBrotliDedup");
    var baseline = PackageCompiler.Compile(project with { Compression = "solidBrotli", PortableZip = false },
        projectPath, engine, Path.Combine(work, "baseline"))[0];
    var artifacts = PackageCompiler.Compile(project with { Product = project.Product with { Version = "2.0" } },
        projectPath, engine, Path.Combine(work, "package"));
    var manifest = PackageCompiler.Inspect(artifacts[0]).Manifest;
    Require(manifest.Format == Bundle.DeduplicatedSolidFormat && manifest.Files.Length == 6,
        "Deduplicated manifest must retain every path");
    using (var portable = ZipFile.OpenRead(artifacts[1]))
        foreach (var file in manifest.Files)
        {
            using var entry = new StreamReader(portable.GetEntry(file.Path)!.Open());
            Require(entry.ReadToEnd() == content, "Portable ZIP lost a deduplicated path");
        }

    string damaged = Path.Combine(work, "invalid-alpha.exe");
    using (var input = File.OpenRead(artifacts[0]))
    using (var original = Bundle.Open(input))
    using (var payload = new MemoryStream())
    {
        Require(original.GetEntry(Bundle.SolidEntryName("alpha"))!.Length
            == original.GetEntry(Bundle.SolidEntryName(null))!.Length,
            "An identical optional group must carry its own copy");
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in original.Entries)
            {
                using var output = zip.CreateEntry(entry.FullName, CompressionLevel.NoCompression).Open();
                if (entry.FullName == Bundle.SolidEntryName("alpha"))
                    output.WriteByte(255);
                else
                {
                    using var data = entry.Open();
                    data.CopyTo(output);
                }
            }
        File.Copy(engine, damaged);
        using var setup = new FileStream(damaged, FileMode.Append);
        payload.Position = 0;
        Bundle.Append(setup, payload);
    }

    RunProcess(baseline, 0, ["--silent", "--directory", installed, "--components", "beta"]);
    RunProcess(damaged, 0, ["--silent", "--directory", installed]);
    Require(!Directory.Exists(Path.Combine(installed, "alpha")), "Unselected component was installed");
    foreach (string group in new[] { "base", "beta" })
        foreach (string name in new[] { "first.txt", "second.txt" })
            Require(File.ReadAllText(Path.Combine(installed, group, name)) == content, "A colocated or reused file was lost");
    string alias = Path.Combine(installed, "beta", "second.txt");
    Require(RunProcess(damaged, 4, ["--silent", "--directory", installed, "--components", "alpha"])
        .Contains("Invalid Brotli payload.", StringComparison.Ordinal), "Selected component did not reach the Brotli decoder");
    Require(File.ReadAllText(alias) == content && !Directory.Exists(Path.Combine(installed, "alpha")),
        "Selecting an invalid component changed the existing installation");
    File.WriteAllText(alias, "edited");
    Require(File.ReadAllText(Path.Combine(installed, "beta", "first.txt")) == content, "Installed copies share a hard link");
    File.Delete(alias);
    RunProcess(damaged, 0, ["--silent", "--directory", installed, "--repair"]);
    Require(File.ReadAllText(alias) == content, "Repair did not restore the reused file");
    RunProcess(damaged, 0, ["--silent", "--directory", installed, "--uninstall"]);
    Require(!Directory.Exists(installed), "Deduplicated package left installed files");
    Console.WriteLine("PASS: deduplicated portable ZIP, independent files, repair and corrupt unselected Brotli group.");
}

static void TestRuntimeRoots(string work, string nativeArchitecture)
{
    var liveRuntime = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
    var installedRuntime = new RuntimeRequirement("Microsoft.NETCore.App", liveRuntime.Name, nativeArchitecture, ExactVersion: true);
    string dotnetRoot = liveRuntime.Parent!.Parent!.Parent!.FullName;
    string emptyRuntime = Directory.CreateDirectory(Path.Combine(work, "empty-runtime")).FullName;
    string specific = $"DOTNET_ROOT_{nativeArchitecture.ToUpperInvariant()}";
    string? originalSpecific = Environment.GetEnvironmentVariable(specific);
    string? originalGeneric = Environment.GetEnvironmentVariable("DOTNET_ROOT");
    try
    {
        Environment.SetEnvironmentVariable(specific, dotnetRoot);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", emptyRuntime);
        Require(!DotNetRuntime.FindMissing([installedRuntime], useEnvironment: true).Any(),
            "The architecture-specific runtime root did not take precedence");
        Environment.SetEnvironmentVariable(specific, emptyRuntime);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);
        Require(DotNetRuntime.FindMissing([installedRuntime], useEnvironment: true).Single() == installedRuntime,
            "The runtime check silently ignored an existing but incomplete architecture-specific root");
        Environment.SetEnvironmentVariable(specific, Path.Combine(emptyRuntime, "missing"));
        Require(!DotNetRuntime.FindMissing([installedRuntime], useEnvironment: true).Any(),
            "The runtime check did not fall back to DOTNET_ROOT when the architecture-specific directory was absent");
        Require(!DotNetRuntime.FindMissing([installedRuntime], false, _ => dotnetRoot, _ => emptyRuntime).Any(),
            "The registered runtime was not preferred over the standard directory");
        Require(DotNetRuntime.FindMissing([installedRuntime], false, _ => emptyRuntime, _ => dotnetRoot).Single() == installedRuntime,
            "An incompatible registered runtime must not silently fall back to the standard directory");
        Require(!DotNetRuntime.FindMissing([installedRuntime], true, _ => emptyRuntime, _ => emptyRuntime).Any(),
            "The environment override must take precedence over the registered runtime");
        Require(!DotNetRuntime.FindMissing([installedRuntime], false, _ => null, _ => dotnetRoot).Any(),
            "The standard directory must be used when registration is absent");

        string probeRoot = Path.Combine(work, "framework-file-probe");
        string host = Directory.EnumerateFiles(Path.Combine(dotnetRoot, "host", "fxr"), "hostfxr.dll", SearchOption.AllDirectories).First();
        string fxr = Directory.CreateDirectory(Path.Combine(probeRoot, "host", "fxr", liveRuntime.Name)).FullName;
        File.Copy(host, Path.Combine(fxr, "hostfxr.dll"));
        string framework = Path.Combine(probeRoot, "shared", installedRuntime.Framework);
        string current = Directory.CreateDirectory(Path.Combine(framework, liveRuntime.Name)).FullName;
        string depsName = installedRuntime.Framework + ".deps.json";
        File.Copy(Path.Combine(liveRuntime.FullName, depsName), Path.Combine(current, depsName));
        RuntimeRequirement[] Missing(RuntimeRequirement requirement) =>
            DotNetRuntime.FindMissing([requirement], false, _ => probeRoot, _ => dotnetRoot).ToArray();
        Require(Missing(installedRuntime).Length == 1, "A deps file alone was accepted as a runtime.");
        foreach (string file in new[] { "System.Private.CoreLib.dll", "coreclr.dll", "hostpolicy.dll" })
            File.Copy(Path.Combine(liveRuntime.FullName, file), Path.Combine(current, file));
        Require(Missing(installedRuntime).Length == 0, "The complete selected framework files were not recognized.");
        var actualVersion = Version.Parse(liveRuntime.Name);
        string later = Directory.CreateDirectory(Path.Combine(framework, $"{actualVersion.Major}.{actualVersion.Minor + 1}.0")).FullName;
        File.Copy(Path.Combine(current, depsName), Path.Combine(later, depsName));
        Require(Missing(installedRuntime with { ExactVersion = false, RollForward = "Minor" }).Length == 0,
            "Minor roll-forward selected a farther compatible minor despite a complete nearer match.");
        Require(Missing(installedRuntime with { ExactVersion = false, RollForward = "LatestMinor" }).Length == 1,
            "LatestMinor passed using a lower version than the incomplete selected runtime.");
    }
    finally
    {
        Environment.SetEnvironmentVariable(specific, originalSpecific);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", originalGeneric);
    }
}

static void Require(bool result, string reason)
{
    if (!result)
        throw new InvalidOperationException(reason);
}

sealed class FailingDeploymentWriter : StringWriter
{
    public int Attempts { get; private set; }

    public override void WriteLine(string? value)
    {
        Attempts++;
        throw new IOException("Test log write failure.");
    }

    protected override void Dispose(bool disposing) => throw new IOException("Test log close failure.");
}

sealed class AcceptanceRegistry : IUserRegistry
{
    private readonly Dictionary<(string, string), object> values = [];
    public int? WritesBeforeFailure { get; set; }
    public int WriteFailuresRemaining { get; set; } = 1;
    public int EnvironmentNotifications { get; private set; }
    public void NotifyEnvironmentChanged() => EnvironmentNotifications++;
    public object? Read(string key, string name) => values.GetValueOrDefault((key, name));
    public void CheckWriteAccess(string key) { }
    public void Write(string key, string name, object value)
    {
        if (WritesBeforeFailure == 0)
        {
            if (--WriteFailuresRemaining == 0)
            {
                WritesBeforeFailure = null;
                WriteFailuresRemaining = 1;
            }
            throw new IOException("Test write failure.");
        }
        WritesBeforeFailure--;
        values[(key, name)] = value;
    }
    public void Delete(string key, string name) => values.Remove((key, name));
}

sealed class AcceptanceServices : IServiceRegistry
{
    public ServiceSnapshot? State { get; set; }
    public ServiceSnapshot? Read(string name) => State;
    public void CheckAccess(string name, bool exists, bool remove) { }
    public void Save(string name, ServiceRegistration registration, bool exists) => State = new(registration, true, true);
    public void Delete(string name) => State = null;
}
