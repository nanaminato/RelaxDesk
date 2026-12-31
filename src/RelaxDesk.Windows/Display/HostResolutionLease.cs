using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Windows.Display;

// One instance per authenticated control session. Device names can be reused
// after hot-plug, so restoration is bound to the original monitor identity.
public sealed class HostResolutionLease
{
    private sealed record Change(DesktopSize Original, DesktopSize Applied, int Rotation);
    private readonly Dictionary<string, Change> _changes = new(StringComparer.Ordinal);
    private readonly IResolutionModes _system;
    private readonly object _sync = new();
    private bool _closed;
    private long _lastRequest;
    private (long Generation, HostResolutionMenu Menu)? _advertised;

    public HostResolutionLease() : this(new WindowsResolutionModes()) { }
    internal HostResolutionLease(IResolutionModes system) => _system = system;

    private static DesktopSize Size(DisplayInfo d) => new(d.Bounds.Width, d.Bounds.Height);

    private static bool Fits(DisplaySessionInfo state, DisplayInfo target, DesktopSize size)
    {
        if (!size.Fits()) return false;
        if (state.Selected != "all") return true;
        var next = state.Displays.Select(d => d == target
            ? d with { Bounds = d.Bounds with { Width = size.Width, Height = size.Height } } : d).ToArray();
        return DisplayTopology.FitsFrame(DisplayTopology.Union(next));
    }

    public DisplaySessionInfo Advertise(DisplaySessionInfo state)
    {
        lock (_sync)
        {
            _advertised = null;
            if (_closed || HostResolutionMenu.Target(state) is not { } target || !Size(target).Fits()) return state;
            try
            {
                var prior = _changes.GetValueOrDefault(target.Identity!);
                if (prior != null && (prior.Applied != Size(target) || prior.Rotation != target.Rotation))
                    return state;
                var current = Size(target);
                var choices = _system.Available(target).Where(mode => mode != current && Fits(state, target, mode))
                    .Distinct().OrderByDescending(mode => mode == prior?.Original)
                    .Take(HostResolutionMenu.MaximumModes).ToArray();
                if (choices.Length == 0) return state;
                var menu = new HostResolutionMenu(target.Id, choices,
                    prior != null && choices.Contains(prior.Original) ? prior.Original : null);
                _advertised = (state.Generation, menu);
                return state with { Resolution = menu };
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
            { return state; }
        }
    }

    internal bool TryChange(DisplaySessionInfo state, Packet request, Func<bool> authorized, Action suspend)
    {
        lock (_sync)
        {
            var size = new DesktopSize(request.Width, request.Height);
            if (_closed || !HostResolutionMenu.ValidRequest(request) || !authorized() ||
                _advertised is not { } offer || offer.Generation != request.DisplayGeneration ||
                state.Generation != offer.Generation || offer.Menu.DisplayId != request.DisplayId ||
                !offer.Menu.Modes.Contains(size) || HostResolutionMenu.Target(state) is not { } target ||
                target.Id != request.DisplayId) return false;
            long now = Environment.TickCount64;
            if (_lastRequest != 0 && now - _lastRequest < 1000) return false;
            _lastRequest = now;
            try
            {
                if (!DisplayTopologyAuthorization.Same(state.Displays, _system.ReadTopology()) ||
                    !_system.Available(target).Contains(size)) return false;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
            { return false; }
            var previous = _changes.GetValueOrDefault(target.Identity!);
            var original = previous?.Original ?? Size(target);
            if (!authorized()) return false;
            _advertised = null;
            // A failed input release must end the session, not resume it as a rejected mode.
            suspend();
            try
            {
                if (!authorized() || !_system.Apply(target, size, restoring: false)) return false;
                if (size == original) _changes.Remove(target.Identity!);
                else _changes[target.Identity!] = new(original, size, target.Rotation);
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
            { return false; }
        }
    }

    public bool Restore()
    {
        lock (_sync)
        {
            _closed = true;
            _advertised = null;
            foreach (var (identity, change) in _changes.Reverse().ToArray())
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(100);
                    try
                    {
                        var matches = _system.ReadTopology().Where(d => d.Identity == identity).Take(2).ToArray();
                        if (matches.Length != 1) continue;
                        var display = matches[0];
                        if (Size(display) == change.Original) { _changes.Remove(identity); break; }
                        // Do not undo a later local display settings change.
                        if (display.Rotation != change.Rotation || Size(display) != change.Applied) break;
                        if (_system.Apply(display, change.Original, restoring: true) &&
                            _system.ReadTopology().Any(d => d.Identity == identity && Size(d) == change.Original))
                        { _changes.Remove(identity); break; }
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception) { }
                }
            }
            return _changes.Count == 0;
        }
    }
}
