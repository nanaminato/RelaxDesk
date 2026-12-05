namespace RelaxPack.Core;

public static class ComponentSelection
{
    public static HashSet<string> Resolve(InstallComponent[]? available, string[]? requested, string[]? previous = null)
    {
        available ??= [];
        var supported = available.Select(component => component.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested?.Any(id => !supported.Contains(id)) == true)
            throw new InvalidDataException("Unknown requested component. Inspect the package or project for supported IDs.");
        var selected = (requested ?? previous ?? available.Where(component => component.Default)
            .Select(component => component.Id).ToArray()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        selected.IntersectWith(supported);
        return selected;
    }
}
