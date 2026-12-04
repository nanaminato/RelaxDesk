using RelaxPack.Windows;
using RelaxPack.Core;
using System.IO.Compression;
using System.Text.Json;

internal static class DriverDeviceTests
{
    public static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            CheckRootModels(directory);
            CheckReadOnlyInspection(directory);
        }
        CheckTargetSelection();
        string journal = Path.Combine(directory, "device.json");
        var oldBinding = new DriverDeviceBinding("oem15.inf", "1.0.0.0");
        var newBinding = new DriverDeviceBinding("oem28.inf", "2.0.0.0");
        var physical = new DriverDeviceTarget(@"PCI\VEN_1234&DEV_0042\INSTANCE", @"PCI\VEN_1234&DEV_0042", newBinding, false);
        var original = new DriverDeviceSnapshot(physical.InstanceId, physical.HardwareId, oldBinding, null);
        var root = new DriverDeviceTarget(@"ROOT\EXAMPLE\0001", @"ROOT\EXAMPLE", newBinding, true);
        var fake = new DeviceModel { Current = original };
        DriverDeviceDeployment Open() => new(fake, journal);

        Check(Open().Apply(physical) == DriverDeploymentResult.Success && fake.Current?.Binding == newBinding,
            "Physical device did not bind.");
        Check(Open().Apply(physical) == DriverDeploymentResult.AlreadyInstalled && fake.Operations == 1,
            "Resumption rebound an already applied device.");
        fake.Current = fake.Current! with { Binding = new("oem99.inf", "3.0.0.0") };
        Check(Open().Remove() == DriverDeploymentResult.RecoveryRequired && File.Exists(journal) && fake.Operations == 1,
            "Removal overwrote a binding changed by another installer.");
        fake.Current = fake.Current with { Binding = newBinding };
        fake.Next = DriverDeploymentResult.RebootRequired;
        Check(Open().Remove() == DriverDeploymentResult.RebootRequired && fake.Current == original,
            "Rollback did not request a reboot.");
        Check(Open().Remove() == DriverDeploymentResult.RebootRequired && File.Exists(journal),
            "Matching output cleared a pending reboot on the same boot.");
        fake.BootId = Guid.NewGuid();
        Check(Open().Remove() == DriverDeploymentResult.Success && !File.Exists(journal) && fake.Current == original,
            "Post-reboot verification did not preserve the physical device.");

        fake.Next = DriverDeploymentResult.Success;
        fake.Operational = false;
        Check(Open().Apply(physical) == DriverDeploymentResult.RecoveryRequired && File.Exists(journal),
            "The expected binding was credited while the device was not operational.");
        int appliedCalls = fake.Operations;
        fake.Operational = true;
        Check(Open().Apply(physical) == DriverDeploymentResult.AlreadyInstalled && fake.Operations == appliedCalls,
            "A health-only retry performed a second binding.");
        Check(Open().Remove() == DriverDeploymentResult.Success && fake.Current == original,
            "The recovered device did not restore the original binding.");

        fake.Current = new(root.InstanceId, root.HardwareId, newBinding, null);
        int calls = fake.Operations;
        Check(Open().Apply(root) == DriverDeploymentResult.RecoveryRequired && fake.Operations == calls,
            "An existing ROOT instance was adopted.");
        fake.Current = null;
        fake.FailAfterChange = true;
        Check(Open().Apply(root) == DriverDeploymentResult.RecoveryRequired && fake.Current?.Owner is not null,
            "Interrupted ROOT creation did not preserve its intent.");
        fake.FailAfterChange = false;
        Check(Open().Apply(root) == DriverDeploymentResult.RecoveryRequired && fake.Operations == calls + 1,
            "An interrupted ROOT creation was confirmed without checking after reboot.");
        fake.BootId = Guid.NewGuid();
        Check(Open().Apply(root) == DriverDeploymentResult.AlreadyInstalled && fake.Operations == calls + 1,
            "Post-reboot verification recreated a ROOT instance with this transaction's marker.");
        Check(Open().Remove() == DriverDeploymentResult.Success && fake.Current is null,
            "The exactly owned ROOT instance could not be removed.");

        fake.CreateUnbound = true;
        Check(Open().Apply(root) == DriverDeploymentResult.RecoveryRequired && fake.Current?.Owner is not null,
            "An unbound ROOT device lost its pending journal.");
        Check(Open().Apply(root) == DriverDeploymentResult.Success && fake.Current?.Binding == newBinding,
            "An owned incomplete ROOT device could not resume binding.");
        Check(Open().Remove() == DriverDeploymentResult.Success && fake.Current is null, "Resumed ROOT device could not be removed.");
        Check(Open().Apply(root) == DriverDeploymentResult.RecoveryRequired && Open().Remove() == DriverDeploymentResult.Success,
            "Uninstall could not remove the marked but unbound ROOT device.");
        fake.Current = original;
        fake.FailAfterChange = true;
        Check(Open().Apply(physical) == DriverDeploymentResult.RecoveryRequired,
            "An interrupted physical bind was reported as complete.");
        Check(Open().Apply(physical) == DriverDeploymentResult.RecoveryRequired
            && Open().Remove() == DriverDeploymentResult.RecoveryRequired && File.Exists(journal),
            "An ambiguous physical bind was adopted or reverted on retry.");
        CheckVersionReplacement(directory, physical, original, root);
        Console.WriteLine("PASS device binding, ownership, interruption and reboot recovery.");
    }

    private static void CheckReadOnlyInspection(string directory)
    {
        string hardware = @"ROOT\RELAXPACK_READONLY_" + Guid.NewGuid().ToString("N");
        var root = new InstallDriver("probe", "Drivers/sample.inf", "Drivers/sample.cat",
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            "root", ["sample.sys"], hardware);
        var instance = DriverStoreProductDeployment.SelectUnrecordedTarget("Example.ReadOnly", root, [], _ => null)!;
        var receipt = new Manifest(1, new("Example.ReadOnly", "Example", "1.0", "Example"), [],
            Scope: "machine", Drivers: [root], DriverStoreDeployment: true, DriverDeviceDeployment: true,
            DriverDeviceInstances: [new(root.Id, instance)]);
        string journal = Path.Combine(directory, $"device-driver-{root.Id}.json");
        var fake = new DeviceModel();
        Check(new DriverDeviceDeployment(fake, journal).Apply(new(instance, hardware, new("oem42.inf", "1.0.0.0"), true))
            == DriverDeploymentResult.Success, "Could not prepare the read-only observation fixture.");
        var before = File.ReadAllBytes(journal);
        var observations = new DriverStoreProductDeployment(directory, _ => { }).Inspect(directory, receipt);
        Check(observations is [{ DevicePhase: "Applied", Device: null, StoreDiagnostic: "DRIVER_STORE_INSPECTION_FAILED" }]
            && observations[0].InstanceId == instance && File.ReadAllBytes(journal).SequenceEqual(before),
            "Read-only inspection lost the recorded state or changed the device journal.");
    }

    private static void CheckTargetSelection()
    {
        const string hardware = @"PCI\VEN_1234&DEV_0042";
        const string root = @"ROOT\RELAXPACK_EXAMPLE";
        var driver = new InstallDriver("example", "Driver/example.inf", "Driver/example.cat", "x64", "pnp", ["example.sys"], hardware);
        var present = new DriverDeviceInspection(hardware + @"\FIRST", [hardware], new(null, null), null, true, 0);
        var phantom = present with { InstanceId = hardware + @"\SECOND", Started = null, Problem = null };
        string? Select(DriverDeviceInspection[] matches) =>
            DriverStoreProductDeployment.SelectUnrecordedTarget("Example.Product", driver, matches, _ => null);
        Check(Select([present]) == present.InstanceId, "A uniquely identified PnP instance did not pass selection.");
        Check(Select([]) is null && Select([phantom]) is null && Select([present, phantom]) is null,
            "A missing, non-present or ambiguous PnP instance passed selection.");

        driver = driver with { Mode = "root", HardwareId = root };
        string? target = Select([]);
        Check(target is not null && target.StartsWith(root + "\\", StringComparison.Ordinal) && target == Select([]),
            "An available ROOT instance ID was not deterministic.");
        var occupant = present with { HardwareIds = [root], InstanceId = target! };
        Check(Select([occupant]) is null && DriverStoreProductDeployment.SelectUnrecordedTarget(
            "Example.Product", driver, [], _ => occupant) is null,
            "An existing ROOT hardware ID or exact instance passed selection.");

        driver = driver with { Mode = "pnp", HardwareId = hardware };
        var package = new Manifest(1, new("Example.Product", "Example", "1.0", "Example"),
            [new("payload.txt", 0, new string('0', 64))], Scope: "machine", Drivers: [driver],
            DriverStoreDeployment: true, DriverDeviceDeployment: true);
        DriverStoreProductDeployment.ValidateDeviceInstances(package);
        var installed = package with { DriverDeviceInstances = [new(driver.Id, present.InstanceId)] };
        var recovered = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(installed, PackJson.Default.Manifest),
            PackJson.Default.Manifest)!;
        DriverStoreProductDeployment.ValidateDeviceInstances(recovered);
        DriverStoreProductDeployment.VerifyPinnedTarget(recovered, driver.Id.ToUpperInvariant(), present.InstanceId.ToLowerInvariant());
        try
        {
            DriverStoreProductDeployment.VerifyPinnedTarget(recovered, driver.Id, phantom.InstanceId);
            throw new InvalidOperationException("Recovery accepted a different PnP instance than the receipt selected.");
        }
        catch (DriverStoreDeploymentException error) when (error.Result == DriverDeploymentResult.RecoveryRequired) { }

        using var buffer = new MemoryStream();
        using (var output = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = output.CreateEntry(Bundle.ManifestName).Open())
                JsonSerializer.Serialize(manifest, installed, PackJson.Default.Manifest);
            output.CreateEntry("files/payload.txt");
        }
        buffer.Position = 0;
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        try
        {
            Bundle.ReadManifest(archive);
            throw new InvalidOperationException("A package supplied its own installed device selection.");
        }
        catch (InvalidDataException error) when (error.Message == "Packages cannot specify installed ownership state.") { }
    }

    private static void CheckRootModels(string directory)
    {
        string platform = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64 ? "NTarm64" : "NTamd64";
        string foreign = platform == "NTarm64" ? "NTamd64" : "NTarm64";
        string inf = Path.Combine(directory, "root-models.inf");
        // Read-only fixture exercises Windows' section and string resolution without staging a driver.
        File.WriteAllText(inf, $$"""
            [Version]
            Signature="$Windows NT$"
            [Manufacturer]
            Contoso=Devices,{{foreign}},{{platform}},{{platform}}.10.0
            [Devices.{{platform}}.10.0]
            Primary=Install,%HardwareId%,ROOT\COMPATIBLE_ONLY
            [Devices.{{platform}}]
            Generic=Install,ROOT\GENERIC_ONLY
            [Devices.{{foreign}}]
            Foreign=Install,ROOT\FOREIGN_ONLY
            [Strings]
            HardwareId="ROOT\RELAXPACK_MODEL"
            """);
        Check(WindowsDriverStore.HasRootHardwareId(inf, @"root\relaxpack_model"),
            "The effective model's primary ROOT ID was not recognized.");
        foreach (string id in new[] { @"ROOT\COMPATIBLE_ONLY", @"ROOT\GENERIC_ONLY", @"ROOT\FOREIGN_ONLY", @"ROOT\RELAXPACK_MODE" })
            Check(!WindowsDriverStore.HasRootHardwareId(inf, id), $"Unsupported ROOT ID was accepted: {id}");
    }

    private static void CheckVersionReplacement(string directory, DriverDeviceTarget first, DriverDeviceSnapshot original,
        DriverDeviceTarget root)
    {
        string journal = Path.Combine(directory, "upgrade.json");
        var fake = new DeviceModel { Current = original };
        DriverDeviceDeployment Open() => new(fake, journal);
        var next = first with { Binding = new("oem52.inf", "3.0.0.0") };
        Check(Open().Apply(first) == DriverDeploymentResult.Success, "First driver binding failed.");
        Check(Open().Upgrade(first with { Binding = new("oem11.inf", "1.0.0.0") }) == DriverDeploymentResult.Failed,
            "Upgrade accepted a downgrade.");
        fake.Next = DriverDeploymentResult.Failed;
        Check(Open().Upgrade(next) == DriverDeploymentResult.Failed && fake.Current!.Binding == first.Binding,
            "A failed upgrade did not retain the previously confirmed binding.");
        fake.Next = DriverDeploymentResult.RebootRequired;
        Check(Open().Upgrade(next) == DriverDeploymentResult.RebootRequired
            && Open().Apply(next) == DriverDeploymentResult.RebootRequired
            && Open().Remove() == DriverDeploymentResult.RebootRequired,
            "The replacement was considered complete before its required reboot.");
        fake.BootId = Guid.NewGuid();
        fake.Operational = false;
        Check(Open().Upgrade(next) == DriverDeploymentResult.RecoveryRequired && fake.Current!.Binding == next.Binding,
            "Post-reboot replacement was confirmed before the device became operational.");
        int replacementCalls = fake.Operations;
        fake.Operational = true;
        Check(Open().Upgrade(next) == DriverDeploymentResult.AlreadyInstalled && fake.Operations == replacementCalls,
            "The post-reboot health retry rebound the driver.");
        fake.Next = DriverDeploymentResult.Success;
        Check(Open().Remove() == DriverDeploymentResult.Success && fake.Current == original,
            "Uninstall after upgrade did not restore the original pre-product binding.");

        fake.Current = null;
        Check(Open().Apply(root) == DriverDeploymentResult.Success, "Original ROOT creation failed.");
        Guid? marker = fake.Current?.Owner;
        var rootNext = root with { Binding = next.Binding };
        Check(Open().Upgrade(rootNext) == DriverDeploymentResult.Success && fake.Current?.Owner == marker
            && fake.Current?.Binding == rootNext.Binding, "ROOT replacement did not preserve its device identity.");
        Check(Open().Remove() == DriverDeploymentResult.Success && fake.Current is null,
            "ROOT removal failed after driver replacement.");

        fake.Current = original;
        Check(Open().Apply(first) == DriverDeploymentResult.Success, "Repeat first binding failed.");
        fake.FailAfterChange = true;
        Check(Open().Upgrade(next) == DriverDeploymentResult.RecoveryRequired
            && Open().Apply(next) == DriverDeploymentResult.RecoveryRequired
            && Open().Remove() == DriverDeploymentResult.RecoveryRequired && File.Exists(journal),
            "An ambiguous replacement discarded its recovery record.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class DeviceModel : IDriverDevices
    {
        public Guid BootId { get; set; } = Guid.NewGuid();
        public DriverDeviceSnapshot? Current { get; set; }
        public DriverDeploymentResult Next { get; set; } = DriverDeploymentResult.Success;
        public bool FailAfterChange { get; set; }
        public bool CreateUnbound { get; set; }
        public bool Operational { get; set; } = true;
        public int Operations { get; private set; }

        public DriverDeviceSnapshot? Read(string instanceId) => Current?.InstanceId == instanceId ? Current : null;
        public bool IsOperational(DriverDeviceSnapshot expected) => Operational && Current == expected;

        public DriverDeploymentResult Bind(DriverDeviceSnapshot expected, DriverDeviceBinding desired) =>
            Current == expected ? Change(expected with { Binding = desired }) : DriverDeploymentResult.RecoveryRequired;

        public DriverDeploymentResult CreateRoot(DriverDeviceTarget target, Guid owner)
        {
            if (Current is not null)
                return DriverDeploymentResult.RecoveryRequired;
            var result = Change(new(target.InstanceId, target.HardwareId,
                CreateUnbound ? new(null, null) : target.Binding, owner));
            return CreateUnbound ? DriverDeploymentResult.Failed : result;
        }

        public DriverDeploymentResult RemoveRoot(DriverDeviceSnapshot expected) =>
            Current == expected && expected.Owner is not null ? Change(null) : DriverDeploymentResult.RecoveryRequired;

        private DriverDeploymentResult Change(DriverDeviceSnapshot? value)
        {
            Operations++;
            if (Next == DriverDeploymentResult.Failed)
                return Next;
            Current = value;
            if (FailAfterChange)
                throw new UnauthorizedAccessException();
            return Next;
        }
    }
}
