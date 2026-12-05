using RelaxPack.Core;

namespace RelaxPack.Windows;

public sealed record ServiceRegistration(string BinaryCommand, string DisplayName, bool AutomaticStart = false);
public sealed record ServiceSnapshot(ServiceRegistration Registration, bool StandardSettings, bool Stopped);

public interface IServiceRegistry
{
    ServiceSnapshot? Read(string name);
    void CheckAccess(string name, bool exists, bool remove);
    void Save(string name, ServiceRegistration registration, bool exists);
    void Delete(string name);
}

public sealed class ServiceDeployment(IServiceRegistry registry, string root, string productId)
{
    public void Update(InstallService[]? before, InstallService[]? after, bool verifyOnly = false)
    {
        InstallService.Validate(before, productId, "machine");
        InstallService.Validate(after, productId, "machine");
        var previous = (before ?? []).ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var desired = (after ?? []).ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var changes = new List<(string Name, ServiceRegistration? Next, bool Exists)>();
        foreach (string name in previous.Keys.Union(desired.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var old = previous.TryGetValue(name, out var prior) ? Register(prior) : null;
            var next = desired.TryGetValue(name, out var replacement) ? Register(replacement) : null;
            var current = registry.Read(name);
            if (current is not null)
            {
                if (!current.Stopped)
                    throw new IOException($"Stop the Windows service before retrying setup: {name}.");
                if (!verifyOnly && Matches(current, next))
                    continue;
                if (!Matches(current, old))
                    throw new IOException($"The Windows service is unowned or was modified: {name}.");
                if (Matches(current, next))
                    continue;
            }
            if (current is not null || next is not null)
            {
                if (verifyOnly)
                    registry.CheckAccess(name, current is not null, next is null);
                changes.Add((name, next, current is not null));
            }
        }
        if (verifyOnly)
            return;
        foreach (var change in changes)
        {
            if (change.Next is null)
                registry.Delete(change.Name);
            else
                registry.Save(change.Name, change.Next, change.Exists);
        }
    }

    private ServiceRegistration Register(InstallService service) =>
        new($"\"{Paths.Under(root, service.Executable)}\"", service.DisplayName, service.AutomaticStart);

    private static bool Matches(ServiceSnapshot current, ServiceRegistration? expected) =>
        expected is not null && current.StandardSettings
        && current.Registration.BinaryCommand.Equals(expected.BinaryCommand, StringComparison.OrdinalIgnoreCase)
        && current.Registration.DisplayName == expected.DisplayName
        && current.Registration.AutomaticStart == expected.AutomaticStart;
}
