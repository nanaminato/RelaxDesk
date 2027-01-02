using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// One instance per connection attempt. Only a presented selection can be saved.
internal sealed class DisplaySelection(string? restore)
{
    private string? _pending;

    internal void Requested(DisplaySessionInfo state, string id)
    {
        restore = null;
        _pending = DisplayPreference.Identity(state, id);
    }

    internal string? Presented(DisplaySessionInfo state, Action<string> remember)
    {
        if (state.Unavailable) return null;
        var preferred = _pending;
        _pending = null;
        if (preferred is not null && DisplayPreference.Resolve(state, preferred) == state.Selected)
            remember(preferred);
        var target = DisplayPreference.Resolve(state, restore);
        restore = null;
        return target == state.Selected ? null : target;
    }
}
