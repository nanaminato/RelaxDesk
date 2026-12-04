using RelaxPack.Windows;

internal static class DriverDeviceTests
{
    public static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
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
        Console.WriteLine("PASS device binding, ownership, interruption and reboot recovery.");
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
        public int Operations { get; private set; }

        public DriverDeviceSnapshot? Read(string instanceId) => Current?.InstanceId == instanceId ? Current : null;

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
            Current = value;
            if (FailAfterChange)
                throw new UnauthorizedAccessException();
            return Next;
        }
    }
}
