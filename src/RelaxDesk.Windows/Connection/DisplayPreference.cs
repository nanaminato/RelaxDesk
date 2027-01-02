using RelaxDesk.Core.Display;

namespace RelaxDesk.Windows.Connection;

public static class DisplayPreference
{
    public static string? Identity(DisplaySessionInfo state, string id) =>
        id == "all" ? id : state.Displays.FirstOrDefault(item => item.Id == id)?.Identity?.ToUpperInvariant();

    public static string? Resolve(DisplaySessionInfo state, string? preferred)
    {
        if (preferred is null || state.Unavailable) return null;
        var matches = state.Allowed.Where(id => Identity(state, id) == preferred).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
