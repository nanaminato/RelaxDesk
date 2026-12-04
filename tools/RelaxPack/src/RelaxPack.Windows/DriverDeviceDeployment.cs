using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record DriverDeviceBinding(string? PublishedInf, string? Version);
public sealed record DriverDeviceSnapshot(string InstanceId, string HardwareId, DriverDeviceBinding Binding, Guid? Owner);
public sealed record DriverDeviceTarget(string InstanceId, string HardwareId, DriverDeviceBinding Binding, bool CreateRoot);

public interface IDriverDevices
{
    Guid BootId { get; }
    DriverDeviceSnapshot? Read(string instanceId);
    bool IsOperational(DriverDeviceSnapshot expected);
    // Implementations must operate on this exact instance and reject a changed snapshot.
    DriverDeploymentResult Bind(DriverDeviceSnapshot expected, DriverDeviceBinding desired);
    DriverDeploymentResult CreateRoot(DriverDeviceTarget target, Guid owner);
    DriverDeploymentResult RemoveRoot(DriverDeviceSnapshot expected);
}

public enum DriverDevicePhase { Apply, Applied, ApplyReboot, Remove, RemoveReboot, Upgrade, UpgradeReboot }

public sealed record DriverDeviceReceipt(DriverDeviceTarget Target, DriverDeviceSnapshot? Before, Guid? Owner,
    DriverDevicePhase Phase, Guid Boot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DriverDeviceBinding? PreviousBinding = null);

// The caller holds the machine product transaction lock. The journal must be
// outside the application directory and inherit the protected container ACL.
public sealed class DriverDeviceDeployment(IDriverDevices devices, string journal)
{
    internal DriverDeviceTarget? RecordedTarget() => Read()?.Target;

    internal bool IsConfirmed(DriverDeviceTarget target) => Read() is { Phase: DriverDevicePhase.Applied } record
        && record.Target == target && devices.Read(target.InstanceId) is { } current
        && IsApplied(record, current) && devices.IsOperational(current);

    public DriverDeploymentResult Apply(DriverDeviceTarget target)
    {
        Validate(target);
        var record = Read();
        if (record is not null)
        {
            if (record.Phase is DriverDevicePhase.Upgrade or DriverDevicePhase.UpgradeReboot)
                return record.Target == target ? ContinueUpgrade(record) : DriverDeploymentResult.RecoveryRequired;
            if (record.Target != target || record.Phase is DriverDevicePhase.Remove or DriverDevicePhase.RemoveReboot)
                return DriverDeploymentResult.RecoveryRequired;
            if (record.Phase is DriverDevicePhase.Applied or DriverDevicePhase.ApplyReboot)
                return Confirm(record, installing: true);
        }
        var current = devices.Read(target.InstanceId);
        if (record is null)
        {
            if (target.CreateRoot && current is not null || !target.CreateRoot && !MatchesDevice(target, current))
                return DriverDeploymentResult.RecoveryRequired;
            if (current?.Binding == target.Binding)
                return devices.IsOperational(current) ? DriverDeploymentResult.AlreadyInstalled : DriverDeploymentResult.RecoveryRequired;
            record = new(target, current, target.CreateRoot ? Guid.NewGuid() : null, DriverDevicePhase.Apply, Boot());
            Write(record);
        }
        else if (IsApplied(record, current))
        {
            // A ROOT marker identifies our creation. A physical PnP binding
            // could also have been changed by another installer during a crash.
            if (!target.CreateRoot || record.Boot == Boot())
                return DriverDeploymentResult.RecoveryRequired;
            return Confirm(record, installing: true);
        }
        else if (IsUnboundOwnedRoot(record, current))
        {
            record = record with { Boot = Boot() };
            Write(record);
            return RecordOutcome(record, Invoke(() => devices.Bind(current!, target.Binding)), installing: true);
        }
        else if (current != record.Before)
            return DriverDeploymentResult.RecoveryRequired;

        var outcome = Invoke(() => target.CreateRoot
            ? devices.CreateRoot(target, record.Owner!.Value)
            : devices.Bind(record.Before!, target.Binding));
        return RecordOutcome(record, outcome, installing: true);
    }

    public DriverDeploymentResult Upgrade(DriverDeviceTarget target)
    {
        Validate(target);
        var record = Read();
        if (record is null)
            return DriverDeploymentResult.RecoveryRequired;
        if (record.Phase is DriverDevicePhase.Upgrade or DriverDevicePhase.UpgradeReboot)
            return record.Target == target ? ContinueUpgrade(record) : DriverDeploymentResult.RecoveryRequired;
        if (record.Phase != DriverDevicePhase.Applied
            || !string.Equals(record.Target.InstanceId, target.InstanceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(record.Target.HardwareId, target.HardwareId, StringComparison.OrdinalIgnoreCase)
            || record.Target.CreateRoot != target.CreateRoot)
            return DriverDeploymentResult.RecoveryRequired;
        if (record.Target.Binding == target.Binding)
            return Confirm(record, installing: true);
        if (Version.Parse(target.Binding.Version!) <= Version.Parse(record.Target.Binding.Version!))
            return DriverDeploymentResult.Failed;
        if (!IsApplied(record, devices.Read(record.Target.InstanceId)))
            return DriverDeploymentResult.RecoveryRequired;
        record = record with
        {
            Target = target,
            PreviousBinding = record.Target.Binding,
            Phase = DriverDevicePhase.Upgrade,
            Boot = Boot()
        };
        Write(record);
        return ContinueUpgrade(record);
    }

    private DriverDeploymentResult ContinueUpgrade(DriverDeviceReceipt record)
    {
        Guid boot = Boot();
        if (record.Phase == DriverDevicePhase.UpgradeReboot && record.Boot == boot)
            return DriverDeploymentResult.RebootRequired;
        var current = devices.Read(record.Target.InstanceId);
        if (record.Phase == DriverDevicePhase.UpgradeReboot)
            return IsApplied(record, current) ? FinishUpgrade(record, current!) : DriverDeploymentResult.RecoveryRequired;
        // A crash after binding and before committing the journal is ambiguous.
        // Observing the desired INF alone cannot establish the result of the call.
        var previous = record with { Target = record.Target with { Binding = record.PreviousBinding! } };
        if (!IsApplied(previous, current))
            return DriverDeploymentResult.RecoveryRequired;
        if (record.Boot != boot)
        {
            record = record with { Boot = boot };
            Write(record);
        }
        var outcome = Invoke(() => devices.Bind(current!, record.Target.Binding));
        if (outcome == DriverDeploymentResult.RebootRequired)
        {
            Write(record with { Phase = DriverDevicePhase.UpgradeReboot });
            return outcome;
        }
        var after = devices.Read(record.Target.InstanceId);
        if (outcome == DriverDeploymentResult.Success && IsApplied(record, after))
            return FinishUpgrade(record, after!);
        if (outcome == DriverDeploymentResult.Failed && IsApplied(previous, after))
        {
            Write(previous with { Phase = DriverDevicePhase.Applied, PreviousBinding = null });
            return outcome;
        }
        return DriverDeploymentResult.RecoveryRequired;
    }

    private DriverDeploymentResult FinishUpgrade(DriverDeviceReceipt record, DriverDeviceSnapshot current)
    {
        Write(record with { Phase = DriverDevicePhase.Applied, PreviousBinding = null });
        return devices.IsOperational(current) ? DriverDeploymentResult.Success : DriverDeploymentResult.RecoveryRequired;
    }

    public DriverDeploymentResult Remove()
    {
        var record = Read();
        if (record is null)
            return DriverDeploymentResult.Success;
        if (record.Phase is DriverDevicePhase.Upgrade or DriverDevicePhase.UpgradeReboot)
            return record.Phase == DriverDevicePhase.UpgradeReboot && record.Boot == Boot()
                ? DriverDeploymentResult.RebootRequired : DriverDeploymentResult.RecoveryRequired;
        if (record.Phase == DriverDevicePhase.RemoveReboot)
            return Confirm(record, installing: false);
        if (record.Phase == DriverDevicePhase.ApplyReboot && record.Boot == Boot())
            return DriverDeploymentResult.RebootRequired;
        var current = devices.Read(record.Target.InstanceId);
        if (current == record.Before)
        {
            Delete();
            return DriverDeploymentResult.Success;
        }
        if ((!IsApplied(record, current) && !IsUnboundOwnedRoot(record, current))
            || (record.Phase == DriverDevicePhase.Apply && (!record.Target.CreateRoot
                || (IsApplied(record, current) && record.Boot == Boot()))))
            return DriverDeploymentResult.RecoveryRequired;
        record = record with { Phase = DriverDevicePhase.Remove, Boot = Boot() };
        Write(record);
        var outcome = Invoke(() => record.Target.CreateRoot
            ? devices.RemoveRoot(current!)
            : devices.Bind(current!, record.Before!.Binding));
        return RecordOutcome(record, outcome, installing: false);
    }

    private DriverDeploymentResult RecordOutcome(DriverDeviceReceipt record, DriverDeploymentResult outcome, bool installing)
    {
        if (outcome == DriverDeploymentResult.RebootRequired)
        {
            Write(record with { Phase = installing ? DriverDevicePhase.ApplyReboot : DriverDevicePhase.RemoveReboot });
            return outcome;
        }
        if (outcome == DriverDeploymentResult.Success)
            return Confirm(record, installing, repeat: false);
        bool unchanged = devices.Read(record.Target.InstanceId) == record.Before;
        if (installing && outcome == DriverDeploymentResult.Failed && unchanged)
        {
            Delete();
            return outcome;
        }
        return outcome == DriverDeploymentResult.Failed && !installing ? outcome : DriverDeploymentResult.RecoveryRequired;
    }

    private DriverDeploymentResult Confirm(DriverDeviceReceipt record, bool installing, bool repeat = true)
    {
        if (record.Phase is (DriverDevicePhase.ApplyReboot or DriverDevicePhase.RemoveReboot) && record.Boot == Boot())
            return DriverDeploymentResult.RebootRequired;
        var current = devices.Read(record.Target.InstanceId);
        if (installing ? !IsApplied(record, current) : current != record.Before)
            return DriverDeploymentResult.RecoveryRequired;
        if (installing)
        {
            // Record ownership of the confirmed binding so retries can check health without rebinding.
            Write(record with { Phase = DriverDevicePhase.Applied });
            if (!devices.IsOperational(current!))
                return DriverDeploymentResult.RecoveryRequired;
        }
        else
            Delete();
        return installing && repeat ? DriverDeploymentResult.AlreadyInstalled : DriverDeploymentResult.Success;
    }

    private static bool IsApplied(DriverDeviceReceipt record, DriverDeviceSnapshot? current) =>
        MatchesDevice(record.Target, current) && current!.Binding == record.Target.Binding
        && (record.Target.CreateRoot ? current.Owner == record.Owner : current.Owner == record.Before!.Owner);

    private static bool IsUnboundOwnedRoot(DriverDeviceReceipt record, DriverDeviceSnapshot? current) =>
        record.Target.CreateRoot && MatchesDevice(record.Target, current)
        && current!.Owner == record.Owner && current.Binding is { PublishedInf: null, Version: null };

    private static bool MatchesDevice(DriverDeviceTarget target, DriverDeviceSnapshot? current) =>
        current is not null && string.Equals(current.InstanceId, target.InstanceId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(current.HardwareId, target.HardwareId, StringComparison.OrdinalIgnoreCase);

    private static DriverDeploymentResult Invoke(Func<DriverDeploymentResult> operation)
    {
        try { return operation(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return DriverDeploymentResult.RecoveryRequired;
        }
    }

    private Guid Boot()
    {
        Guid boot = devices.BootId;
        return boot != Guid.Empty ? boot : throw new IOException("The Windows boot session could not be identified.");
    }

    internal DriverDeviceReceipt? Read()
    {
        Paths.NoLinks(journal);
        FileStream file;
        try { file = File.OpenRead(journal); }
        catch (FileNotFoundException) { return null; }
        using (file)
        {
            if (file.Length > 8192)
                throw new InvalidDataException("The driver device journal is too large.");
            var receipt = JsonSerializer.Deserialize(file, DriverDeviceJson.Default.DriverDeviceReceipt)
                ?? throw new InvalidDataException("The driver device journal is empty.");
            Validate(receipt.Target);
            if (!Enum.IsDefined(receipt.Phase) || receipt.Boot == Guid.Empty
                || ((receipt.Phase is DriverDevicePhase.Upgrade or DriverDevicePhase.UpgradeReboot)
                    != (receipt.PreviousBinding is not null))
                || (receipt.PreviousBinding is { } prior && (!ValidBinding(prior) || prior.PublishedInf is null
                    || Version.Parse(prior.Version!) >= Version.Parse(receipt.Target.Binding.Version!)))
                || (receipt.Target.CreateRoot ? receipt.Before is not null || receipt.Owner is null || receipt.Owner == Guid.Empty
                    : receipt.Owner is not null || !MatchesDevice(receipt.Target, receipt.Before) || !ValidBinding(receipt.Before!.Binding)))
                throw new InvalidDataException("The driver device journal is inconsistent.");
            return receipt;
        }
    }

    private void Write(DriverDeviceReceipt receipt)
    {
        Paths.NoLinks(journal);
        string temporary = journal + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(stream, receipt, DriverDeviceJson.Default.DriverDeviceReceipt);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, journal, overwrite: true);
        }
        finally { if (created) File.Delete(temporary); }
    }

    private void Delete()
    {
        Paths.NoLinks(journal);
        File.Delete(journal);
    }

    private static void Validate(DriverDeviceTarget? target)
    {
        if (target is null || !ValidName(target.InstanceId) || !ValidName(target.HardwareId)
            || !ValidBinding(target.Binding) || target.Binding.PublishedInf is null
            || (target.CreateRoot && (!target.InstanceId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase)
                || !target.HardwareId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Invalid driver device target.");
    }

    private static bool ValidName(string? value) =>
        value is { Length: > 0 and <= 200 } && value.Contains('\\') && value.All(character => !char.IsControl(character));

    private static bool ValidBinding(DriverDeviceBinding? value)
    {
        if (value is null)
            return false;
        if (value.PublishedInf is null)
            return value.Version is null;
        string inf = value.PublishedInf;
        if (inf.Length > 100 || !inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
            || !inf.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            || !Version.TryParse(value.Version, out var version) || version.Revision < 0)
            return false;
        try
        {
            Paths.ValidatePayloadPath(inf);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DriverDeviceReceipt))]
internal partial class DriverDeviceJson : JsonSerializerContext;
