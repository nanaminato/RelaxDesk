using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media.Input;

public enum RemoteModifier
{
    LeftCtrl = 0,
    RightCtrl = 1,
    LeftAlt = 2,
    RightAlt = 3,
    LeftShift = 4,
    RightShift = 5,
    LeftWin = 6,
    RightWin = 7
}

public enum ModifierLatchState
{
    Inactive = 0,
    OneShot = 1,
    Locked = 2
}

/// <summary>
/// Unified modifier state manager coordinating extended-keyboard UI states
/// (Inactive / OneShot / Locked) with physical keyboard held state via
/// <see cref="InputOwnershipTracker"/> so remote KeyDown/KeyUp packets are
/// never duplicated and never left stuck.
/// </summary>
public sealed class ModifierStateManager
{
    public const long DoubleTapWindowMilliseconds = 500;

    private static readonly RemoteModifier[] AllModifiers =
    [
        RemoteModifier.LeftCtrl,
        RemoteModifier.RightCtrl,
        RemoteModifier.LeftAlt,
        RemoteModifier.RightAlt,
        RemoteModifier.LeftShift,
        RemoteModifier.RightShift,
        RemoteModifier.LeftWin,
        RemoteModifier.RightWin
    ];

    private readonly InputOwnershipTracker _ownership;
    private readonly ModifierLatchState[] _uiStates = new ModifierLatchState[8];
    private readonly long[] _lastTapTimestampMs = new long[8];
    private readonly List<RemoteModifier> _uiActivationOrder = [];

    public ModifierStateManager(InputOwnershipTracker ownership)
    {
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
    }

    public static KeyMapping GetMapping(RemoteModifier modifier) => modifier switch
    {
        RemoteModifier.LeftCtrl => new(0xA2, 0x1D, false),
        RemoteModifier.RightCtrl => new(0xA3, 0x1D, true),
        RemoteModifier.LeftAlt => new(0xA4, 0x38, false),
        RemoteModifier.RightAlt => new(0xA5, 0x38, true),
        RemoteModifier.LeftShift => new(0xA0, 0x2A, false),
        RemoteModifier.RightShift => new(0xA1, 0x36, false),
        RemoteModifier.LeftWin => new(0x5B, 0x5B, true),
        RemoteModifier.RightWin => new(0x5C, 0x5C, true),
        _ => throw new ArgumentOutOfRangeException(nameof(modifier))
    };

    public static RemoteInput CreateKeyInput(RemoteModifier modifier, bool up = false)
    {
        var map = GetMapping(modifier);
        return new RemoteInput("key", VirtualKey: map.VirtualKey, ScanCode: map.ScanCode, Extended: map.Extended, Up: up);
    }

    public static bool TryFromVirtualKey(int virtualKey, out RemoteModifier modifier)
    {
        switch (virtualKey)
        {
            case 0xA2: modifier = RemoteModifier.LeftCtrl; return true;
            case 0xA3: modifier = RemoteModifier.RightCtrl; return true;
            case 0xA4: modifier = RemoteModifier.LeftAlt; return true;
            case 0xA5: modifier = RemoteModifier.RightAlt; return true;
            case 0xA0: modifier = RemoteModifier.LeftShift; return true;
            case 0xA1: modifier = RemoteModifier.RightShift; return true;
            case 0x5B: modifier = RemoteModifier.LeftWin; return true;
            case 0x5C: modifier = RemoteModifier.RightWin; return true;
            default:
                modifier = default;
                return false;
        }
    }

    public static bool IsModifierVirtualKey(int virtualKey) => TryFromVirtualKey(virtualKey, out _);

    public ModifierLatchState GetUiState(RemoteModifier modifier) => _uiStates[(int)modifier];

    public bool IsActive(RemoteModifier modifier)
    {
        if (_uiStates[(int)modifier] != ModifierLatchState.Inactive)
            return true;
        return _ownership.IsKeyHeldByVirtualKey(GetMapping(modifier).VirtualKey);
    }

    public bool IsCtrlActive => IsActive(RemoteModifier.LeftCtrl) || IsActive(RemoteModifier.RightCtrl);
    public bool IsLeftAltActive => IsActive(RemoteModifier.LeftAlt);
    public bool IsAltGrActive => IsActive(RemoteModifier.RightAlt);
    public bool IsAltActive => IsLeftAltActive || IsAltGrActive;
    public bool IsShiftActive => IsActive(RemoteModifier.LeftShift) || IsActive(RemoteModifier.RightShift);
    public bool IsWinActive => IsActive(RemoteModifier.LeftWin) || IsActive(RemoteModifier.RightWin);

    /// <summary>
    /// True when Ctrl, Left Alt, or Win is active (either via UI latch/lock or physical key).
    /// Shift alone and AltGr alone are not classified as shortcut chords.
    /// </summary>
    public bool HasShortcutModifierActive => IsCtrlActive || IsLeftAltActive || IsWinActive;

    public bool HasAnyUiModifierActive
    {
        get
        {
            for (int i = 0; i < _uiStates.Length; i++)
            {
                if (_uiStates[i] != ModifierLatchState.Inactive)
                    return true;
            }
            return false;
        }
    }

    public bool HasAnyOneShotUiModifier
    {
        get
        {
            for (int i = 0; i < _uiStates.Length; i++)
            {
                if (_uiStates[i] == ModifierLatchState.OneShot)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Compact privacy-safe bitmask for diagnostic logging (bits 0..7 correspond to RemoteModifier).
    /// </summary>
    public int ActiveModifierMask
    {
        get
        {
            int mask = 0;
            for (int i = 0; i < AllModifiers.Length; i++)
            {
                if (IsActive(AllModifiers[i]))
                    mask |= 1 << i;
            }
            return mask;
        }
    }

    /// <summary>
    /// Handles a tap on an extended-keyboard modifier key:
    /// Inactive -> OneShot; OneShot within double-tap window -> Locked;
    /// OneShot after double-tap window or Locked -> Inactive.
    /// </summary>
    public RemoteInput[] TapUiModifier(RemoteModifier modifier, long timestampMs, bool canSend)
    {
        int idx = (int)modifier;
        var current = _uiStates[idx];
        var input = CreateKeyInput(modifier, up: false);

        if (current == ModifierLatchState.Inactive)
        {
            if (!canSend) return [];
            _uiStates[idx] = ModifierLatchState.OneShot;
            _lastTapTimestampMs[idx] = timestampMs;
            _uiActivationOrder.Remove(modifier);
            _uiActivationOrder.Add(modifier);
            var toSend = _ownership.Press(InputOwner.StickyUi, input);
            return toSend is not null ? [toSend] : [];
        }

        if (current == ModifierLatchState.OneShot)
        {
            long elapsed = timestampMs - _lastTapTimestampMs[idx];
            if (elapsed >= 0 && elapsed <= DoubleTapWindowMilliseconds)
            {
                // Promote OneShot -> Locked without re-sending KeyDown.
                _uiStates[idx] = ModifierLatchState.Locked;
                _lastTapTimestampMs[idx] = timestampMs;
                return [];
            }

            _uiStates[idx] = ModifierLatchState.Inactive;
            _uiActivationOrder.Remove(modifier);
            var release = _ownership.Release(InputOwner.StickyUi, input);
            return release is not null ? [release] : [];
        }

        // Locked -> Inactive
        _uiStates[idx] = ModifierLatchState.Inactive;
        _uiActivationOrder.Remove(modifier);
        var unlockRelease = _ownership.Release(InputOwner.StickyUi, input);
        return unlockRelease is not null ? [unlockRelease] : [];
    }

    /// <summary>
    /// Handles a long-press on an extended-keyboard modifier key:
    /// Inactive or OneShot -> Locked; Locked -> Inactive.
    /// </summary>
    public RemoteInput[] LongPressUiModifier(RemoteModifier modifier, bool canSend)
    {
        int idx = (int)modifier;
        var current = _uiStates[idx];
        var input = CreateKeyInput(modifier, up: false);

        if (current == ModifierLatchState.Locked)
        {
            _uiStates[idx] = ModifierLatchState.Inactive;
            _uiActivationOrder.Remove(modifier);
            var release = _ownership.Release(InputOwner.StickyUi, input);
            return release is not null ? [release] : [];
        }

        if (current == ModifierLatchState.OneShot)
        {
            _uiStates[idx] = ModifierLatchState.Locked;
            return [];
        }

        if (!canSend) return [];
        _uiStates[idx] = ModifierLatchState.Locked;
        _uiActivationOrder.Remove(modifier);
        _uiActivationOrder.Add(modifier);
        var press = _ownership.Press(InputOwner.StickyUi, input);
        return press is not null ? [press] : [];
    }

    /// <summary>
    /// Releases all OneShot UI modifiers in reverse activation order, leaving Locked
    /// UI modifiers and physically held modifiers untouched.
    /// </summary>
    public RemoteInput[] ReleaseOneShotUiModifiers()
    {
        if (_uiActivationOrder.Count == 0) return [];
        List<RemoteInput>? released = null;
        for (int i = _uiActivationOrder.Count - 1; i >= 0; i--)
        {
            var mod = _uiActivationOrder[i];
            int idx = (int)mod;
            if (_uiStates[idx] != ModifierLatchState.OneShot)
                continue;

            _uiStates[idx] = ModifierLatchState.Inactive;
            _uiActivationOrder.RemoveAt(i);
            var packet = _ownership.Release(InputOwner.StickyUi, CreateKeyInput(mod, up: false));
            if (packet is not null)
            {
                released ??= [];
                released.Add(packet);
            }
        }
        return released is null ? [] : released.ToArray();
    }

    /// <summary>
    /// Releases all UI modifiers (both OneShot and Locked) in reverse activation order.
    /// Physically held modifiers on external keyboards remain owned by their devices.
    /// </summary>
    public RemoteInput[] ReleaseAllUiModifiers()
    {
        if (_uiActivationOrder.Count == 0) return [];
        List<RemoteInput>? released = null;
        for (int i = _uiActivationOrder.Count - 1; i >= 0; i--)
        {
            var mod = _uiActivationOrder[i];
            _uiStates[(int)mod] = ModifierLatchState.Inactive;
            var packet = _ownership.Release(InputOwner.StickyUi, CreateKeyInput(mod, up: false));
            if (packet is not null)
            {
                released ??= [];
                released.Add(packet);
            }
        }
        _uiActivationOrder.Clear();
        return released is null ? [] : released.ToArray();
    }

    /// <summary>
    /// Clears local UI modifier states without emitting packets (called when
    /// <see cref="InputOwnershipTracker.ReleaseAll"/> or <see cref="InputOwnershipTracker.Reset"/>
    /// has already cleared remote state).
    /// </summary>
    public void SyncClearUiState()
    {
        Array.Clear(_uiStates);
        Array.Clear(_lastTapTimestampMs);
        _uiActivationOrder.Clear();
    }
}
