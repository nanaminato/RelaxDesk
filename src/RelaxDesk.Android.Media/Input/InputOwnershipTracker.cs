using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media.Input;

public enum InputOwnerKind
{
    Device = 0,
    Touch = 1,
    StickyUi = 2
}

public readonly record struct InputOwner(InputOwnerKind Kind, int DeviceId = 0)
{
    public static InputOwner FromDevice(int deviceId) => new(InputOwnerKind.Device, deviceId);
    public static readonly InputOwner Touch = new(InputOwnerKind.Touch, 0);
    public static readonly InputOwner StickyUi = new(InputOwnerKind.StickyUi, 0);
}

/// <summary>
/// Tracks pressed remote keys and mouse buttons by (Identity x Owner).
/// A remote press is emitted when the first owner acquires an input; a remote release
/// is emitted only when the last owner releases it. Orphan releases are suppressed.
/// </summary>
public sealed class InputOwnershipTracker
{
    private readonly record struct InputId(bool IsButton, int Button, int ScanCode, int VirtualKey, bool Extended);

    private sealed class Entry(RemoteInput template)
    {
        public RemoteInput Template { get; } = template with { Up = false, Repeat = false, RepeatCount = 1 };
        public HashSet<InputOwner> Owners { get; } = [];
    }

    private readonly Dictionary<InputId, Entry> _active = new();
    private readonly List<InputId> _order = [];

    public int ActiveInputCount => _active.Count;
    public int OrphanReleaseCount { get; private set; }

    private static InputId Identify(RemoteInput input)
    {
        if (input.Kind == "button")
            return new InputId(true, input.Button, 0, 0, false);

        return input.ScanCode != 0
            ? new InputId(false, 0, input.ScanCode, 0, input.Extended)
            : new InputId(false, 0, 0, input.VirtualKey, input.Extended);
    }

    public bool IsHeld(RemoteInput input) => _active.ContainsKey(Identify(input));

    public bool IsKeyHeldByVirtualKey(int virtualKey)
    {
        foreach (var entry in _active.Values)
        {
            if (entry.Template.Kind == "key" && entry.Template.VirtualKey == virtualKey)
                return true;
        }
        return false;
    }

    public bool IsOwnedBy(InputOwner owner, RemoteInput input) =>
        _active.TryGetValue(Identify(input), out var entry) && entry.Owners.Contains(owner);

    public bool HasAnyMouseButtonHeldByDevice()
    {
        foreach (var (id, entry) in _active)
        {
            if (!id.IsButton) continue;
            foreach (var owner in entry.Owners)
            {
                if (owner.Kind == InputOwnerKind.Device)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Registers a press for <paramref name="owner"/>. Returns the RemoteInput to send if
    /// this is the first owner; otherwise returns null (already held by another owner).
    /// </summary>
    public RemoteInput? Press(InputOwner owner, RemoteInput input)
    {
        if (input.Kind is not ("key" or "button")) return null;
        var normalized = input with { Up = false, Repeat = false, RepeatCount = 1 };
        var id = Identify(normalized);
        if (_active.TryGetValue(id, out var entry))
        {
            entry.Owners.Add(owner);
            return null;
        }

        entry = new Entry(normalized);
        entry.Owners.Add(owner);
        _active[id] = entry;
        _order.Add(id);
        return normalized;
    }

    /// <summary>
    /// Forwards a key repeat only if <paramref name="owner"/> currently owns the key.
    /// </summary>
    public RemoteInput? Repeat(InputOwner owner, RemoteInput input)
    {
        if (input.Kind != "key") return null;
        var id = Identify(input);
        if (!_active.TryGetValue(id, out var entry) || !entry.Owners.Contains(owner))
            return null;
        return entry.Template with { Up = false, Repeat = true, RepeatCount = Math.Clamp(input.RepeatCount, 1, InputProtocol.MaximumRepeat) };
    }

    /// <summary>
    /// Releases <paramref name="owner"/> from the input. Returns a release RemoteInput only
    /// when no owners remain; drops orphan releases.
    /// </summary>
    public RemoteInput? Release(InputOwner owner, RemoteInput input)
    {
        if (input.Kind is not ("key" or "button")) return null;
        var id = Identify(input);
        if (!_active.TryGetValue(id, out var entry) || !entry.Owners.Remove(owner))
        {
            OrphanReleaseCount++;
            return null;
        }

        if (entry.Owners.Count > 0)
            return null;

        _active.Remove(id);
        _order.Remove(id);
        return entry.Template with { Up = true, Repeat = false, RepeatCount = 1 };
    }

    /// <summary>
    /// Releases all inputs owned by <paramref name="owner"/> in reverse press order.
    /// Only inputs with no remaining owners produce remote release packets.
    /// </summary>
    public RemoteInput[] ReleaseOwner(InputOwner owner)
    {
        if (_order.Count == 0) return [];
        List<RemoteInput> released = [];
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            var id = _order[i];
            if (!_active.TryGetValue(id, out var entry)) continue;
            if (!entry.Owners.Remove(owner)) continue;
            if (entry.Owners.Count == 0)
            {
                _active.Remove(id);
                _order.RemoveAt(i);
                released.Add(entry.Template with { Up = true, Repeat = false, RepeatCount = 1 });
            }
        }
        return released.ToArray();
    }

    /// <summary>
    /// Releases all active inputs across all owners in reverse press order.
    /// </summary>
    public RemoteInput[] ReleaseAll()
    {
        if (_order.Count == 0) return [];
        var released = new RemoteInput[_order.Count];
        int outIdx = 0;
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            var id = _order[i];
            released[outIdx++] = _active[id].Template with { Up = true, Repeat = false, RepeatCount = 1 };
        }
        _active.Clear();
        _order.Clear();
        return released;
    }

    /// <summary>
    /// Clears local ownership without emitting release packets (used when the session layer
    /// already released remote inputs).
    /// </summary>
    public void Reset()
    {
        _active.Clear();
        _order.Clear();
    }
}
