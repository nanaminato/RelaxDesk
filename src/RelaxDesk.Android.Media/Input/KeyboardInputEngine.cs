using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media.Input;

public readonly record struct KeyboardDispatchResult(
    RemoteInput[] Outputs,
    bool Consumed,
    bool ClearImeComposing = false,
    bool UnmappableShortcutFeedback = false,
    bool ModifiersChanged = false,
    string RouteKind = "none");

/// <summary>
/// Platform-independent Android keyboard input engine coordinating:
/// - Input mode policy (Auto, ScancodePreferred, TextInput)
/// - Unified modifier state (Inactive, OneShot, Locked, physical held)
/// - Soft-keyboard IME events (CommitText, SetComposingText, FinishComposingText,
///   DeleteSurroundingText, SendKeyEvent)
/// - KeyEvent / CommitText deduplication
/// - Extended keyboard taps and safe shortcut-chord synthesis
/// </summary>
public sealed class KeyboardInputEngine
{
    private const long DeduplicationWindowMilliseconds = 80;
    private const int MaximumDeleteBatch = 64;
    private const int MaximumUnicodeChunkLength = 512;

    private readonly InputOwnershipTracker _ownership;
    private readonly ModifierStateManager _modifiers;

    private string _composingText = "";
    private long _lastDedupTimestampMs = long.MinValue;
    private int _lastDedupKeycode;
    private char _lastDedupChar;

    public KeyboardInputMode Mode { get; set; } = KeyboardInputMode.Auto;
    public bool SupportsHostTextInjectionPolicy { get; set; }
    public InputOwnershipTracker Ownership => _ownership;
    public ModifierStateManager Modifiers => _modifiers;
    public bool IsImeComposing => _composingText.Length > 0;

    public string? CurrentTextMode() => !SupportsHostTextInjectionPolicy ? null : Mode switch
    {
        KeyboardInputMode.ScancodePreferred => TextInjectionProtocol.ModeScancodePreferred,
        KeyboardInputMode.TextInput => TextInjectionProtocol.ModeUnicode,
        _ => TextInjectionProtocol.ModeAuto
    };

    public KeyboardInputEngine(InputOwnershipTracker? ownership = null)
    {
        _ownership = ownership ?? new InputOwnershipTracker();
        _modifiers = new ModifierStateManager(_ownership);
    }

    public KeyboardDispatchResult HandleExtendedModifierTap(RemoteModifier modifier, long timestampMs, bool canSend)
    {
        var previous = _modifiers.GetUiState(modifier);
        var outputs = _modifiers.TapUiModifier(modifier, timestampMs, canSend);
        bool changed = _modifiers.GetUiState(modifier) != previous;
        return new KeyboardDispatchResult(outputs, Consumed: true, ModifiersChanged: changed, RouteKind: "ui_modifier");
    }

    public KeyboardDispatchResult HandleExtendedModifierLongPress(RemoteModifier modifier, bool canSend)
    {
        var previous = _modifiers.GetUiState(modifier);
        var outputs = _modifiers.LongPressUiModifier(modifier, canSend);
        bool changed = _modifiers.GetUiState(modifier) != previous;
        return new KeyboardDispatchResult(outputs, Consumed: true, ModifiersChanged: changed, RouteKind: "ui_modifier_lock");
    }

    public KeyboardDispatchResult HandleExtendedKeyTap(int virtualKey, int scanCode, bool extended, bool canSend)
    {
        if (!canSend) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");

        List<RemoteInput> outputs =
        [
            new RemoteInput("key", VirtualKey: virtualKey, ScanCode: scanCode, Extended: extended, Up: false),
            new RemoteInput("key", VirtualKey: virtualKey, ScanCode: scanCode, Extended: extended, Up: true)
        ];

        bool modsChanged = AppendOneShotReleases(outputs);
        return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ModifiersChanged: modsChanged, RouteKind: "ui_key");
    }

    public KeyboardDispatchResult HandleExtendedShiftedKeyTap(int virtualKey, int scanCode, bool canSend)
    {
        if (!canSend) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");

        List<RemoteInput> outputs = [];
        bool temporaryShift = !_modifiers.IsShiftActive;
        if (temporaryShift)
            outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: false));
        outputs.Add(new RemoteInput("key", VirtualKey: virtualKey, ScanCode: scanCode, Extended: false, Up: false));
        outputs.Add(new RemoteInput("key", VirtualKey: virtualKey, ScanCode: scanCode, Extended: false, Up: true));
        if (temporaryShift)
            outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: true));

        bool modsChanged = AppendOneShotReleases(outputs);
        return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ModifiersChanged: modsChanged, RouteKind: "ui_shifted_key");
    }

    public KeyboardDispatchResult HandleImeCommitText(string? text, long timestampMs, bool canSend)
    {
        _composingText = "";
        string value = text ?? "";
        if (value.Length == 0)
            return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_empty");
        if (!canSend)
            return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");

        if (value.Length == 1 && IsDuplicateText(value[0], timestampMs))
            return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_dedup");

        if (_modifiers.HasShortcutModifierActive)
            return HandleShortcutText(value, clearComposing: false);

        if (_modifiers.HasAnyUiModifierActive)
            return HandleUiModifiedText(value, clearComposing: false);

        if (SupportsHostTextInjectionPolicy)
        {
            string route = Mode switch
            {
                KeyboardInputMode.ScancodePreferred => "ime_host_scancode",
                KeyboardInputMode.TextInput => "ime_host_unicode",
                _ => "ime_host_auto"
            };
            return new KeyboardDispatchResult(BuildUnicodeChunks(value, CurrentTextMode()), Consumed: true, RouteKind: route);
        }

        if (Mode == KeyboardInputMode.ScancodePreferred &&
            value.Length == 1 &&
            CharacterKeyMapper.TryMapForPlainText(value[0], out var plainMap))
        {
            List<RemoteInput> outputs = [];
            AppendCharacterTap(outputs, plainMap, synthesizeShift: plainMap.RequiresShift && !_modifiers.IsShiftActive);
            return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, RouteKind: "ime_scancode");
        }

        return new KeyboardDispatchResult(BuildUnicodeChunks(value), Consumed: true, RouteKind: "ime_unicode");
    }

    public KeyboardDispatchResult HandleImeSetComposingText(string? text, long timestampMs, bool canSend)
    {
        string next = text ?? "";
        string prev = _composingText;

        if (!canSend)
        {
            _composingText = next;
            return new KeyboardDispatchResult([], Consumed: false, RouteKind: "gated");
        }

        if (_modifiers.HasShortcutModifierActive || _modifiers.HasAnyUiModifierActive)
        {
            if (next.Length == 0)
            {
                _composingText = "";
                return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_composing_clear");
            }

            // Detect newly typed character appended to composing text (e.g. Gboard English
            // calls SetComposingText("v", 1) instead of CommitText("v", 1) when tapping V).
            string delta = next.Length > prev.Length && next.StartsWith(prev, StringComparison.Ordinal)
                ? next[prev.Length..]
                : next;

            if (delta.Length == 1 && IsDuplicateText(delta[0], timestampMs))
            {
                _composingText = "";
                return new KeyboardDispatchResult([], Consumed: true, ClearImeComposing: true, RouteKind: "ime_composing_dedup");
            }

            if (_modifiers.HasShortcutModifierActive)
            {
                _composingText = "";
                return HandleShortcutText(delta, clearComposing: true);
            }

            // Shift or AltGr active from extended bar: intercept single mappable char immediately.
            if (delta.Length == 1 && CharacterKeyMapper.TryMapForShortcut(delta[0], out var modMap))
            {
                _composingText = "";
                List<RemoteInput> outputs = [];
                AppendCharacterTap(outputs, modMap, synthesizeShift: false);
                bool modsChanged = AppendOneShotReleases(outputs);
                return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ClearImeComposing: true,
                    ModifiersChanged: modsChanged, RouteKind: "ime_composing_modified");
            }
        }

        // Normal IME composition (English suggestions, Chinese Pinyin, Japanese Romaji/Kana):
        // never emit intermediate composing text to remote Windows.
        _composingText = next;
        return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_composing");
    }

    public KeyboardDispatchResult HandleImeFinishComposingText(long timestampMs, bool canSend)
    {
        string pending = _composingText;
        _composingText = "";
        if (pending.Length == 0)
            return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_finish_empty");

        return HandleImeCommitText(pending, timestampMs, canSend);
    }

    public void DiscardImeComposingState()
    {
        _composingText = "";
    }

    public KeyboardDispatchResult HandleImeDeleteSurroundingText(int beforeLength, int afterLength, bool canSend)
    {
        if (!canSend)
            return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");

        int backspaces = Math.Clamp(beforeLength, 0, MaximumDeleteBatch);
        int forwardDeletes = Math.Clamp(afterLength, 0, MaximumDeleteBatch);
        if (backspaces == 0 && forwardDeletes == 0)
            return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_delete_empty");

        List<RemoteInput> outputs = new((backspaces + forwardDeletes) * 2 + 4);
        for (int i = 0; i < backspaces; i++)
        {
            outputs.Add(new RemoteInput("key", VirtualKey: 0x08, ScanCode: 0x0E, Extended: false, Up: false));
            outputs.Add(new RemoteInput("key", VirtualKey: 0x08, ScanCode: 0x0E, Extended: false, Up: true));
        }
        for (int i = 0; i < forwardDeletes; i++)
        {
            outputs.Add(new RemoteInput("key", VirtualKey: 0x2E, ScanCode: 0x53, Extended: true, Up: false));
            outputs.Add(new RemoteInput("key", VirtualKey: 0x2E, ScanCode: 0x53, Extended: true, Up: true));
        }

        bool modsChanged = AppendOneShotReleases(outputs);
        return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ModifiersChanged: modsChanged, RouteKind: "ime_delete");
    }

    /// <summary>
    /// Handles KeyEvents delivered via InputConnection.SendKeyEvent from soft keyboards.
    /// </summary>
    public KeyboardDispatchResult HandleImeKeyEvent(
        int keycode,
        int scanCode,
        int unicodeChar,
        int metaState,
        bool isDown,
        long timestampMs,
        bool canSend)
    {
        // Soft keyboard synthetic KeyEvents often arrive as a DOWN+UP pair, and some IMEs
        // omit UP. Emit a complete tap on DOWN and consume UP to prevent stuck keys.
        if (keycode is AndroidInputConstants.KeycodeEnter or AndroidInputConstants.KeycodeNumpadEnter)
        {
            if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
            RecordDedup(keycode, '\n', timestampMs);
            return HandleExtendedKeyTap(0x0D, 0x1C, keycode == AndroidInputConstants.KeycodeNumpadEnter, canSend);
        }

        if (keycode == AndroidInputConstants.KeycodeDel)
        {
            if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
            RecordDedup(keycode, '\0', timestampMs);
            return HandleExtendedKeyTap(0x08, 0x0E, false, canSend);
        }

        if (keycode == AndroidInputConstants.KeycodeForwardDel)
        {
            if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
            RecordDedup(keycode, '\0', timestampMs);
            return HandleExtendedKeyTap(0x2E, 0x53, true, canSend);
        }

        bool isPrintable = AndroidKeyTable.IsPrintableKeycode(keycode);
        bool shortcutActive = _modifiers.HasShortcutModifierActive ||
                              (metaState & (AndroidInputConstants.MetaCtrlOn | AndroidInputConstants.MetaMetaOn)) != 0 ||
                              ((metaState & AndroidInputConstants.MetaAltLeftOn) != 0 && (metaState & AndroidInputConstants.MetaAltRightOn) == 0);

        if (SupportsHostTextInjectionPolicy &&
            Mode == KeyboardInputMode.ScancodePreferred &&
            isPrintable &&
            !shortcutActive &&
            !_modifiers.HasAnyUiModifierActive &&
            unicodeChar is > 0 and <= 0xFFFF)
        {
            char ch = (char)unicodeChar;
            if (!char.IsControl(ch))
            {
                if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
                if (!canSend) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");
                RecordDedup(keycode, ch, timestampMs);
                return new KeyboardDispatchResult(BuildUnicodeChunks(ch.ToString(), CurrentTextMode()), Consumed: true, RouteKind: "ime_key_host_text");
            }
        }

        if (!isPrintable || shortcutActive || _modifiers.HasAnyUiModifierActive || Mode == KeyboardInputMode.ScancodePreferred)
        {
            if (AndroidKeyTable.TryMap(scanCode, keycode, out var mapping))
            {
                if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
                if (!canSend) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");

                if (ModifierStateManager.IsModifierVirtualKey(mapping.VirtualKey))
                    return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_modifier_ignored");

                char dedupChar = unicodeChar is > 0 and <= 0xFFFF ? (char)unicodeChar : '\0';
                RecordDedup(keycode, dedupChar, timestampMs);

                List<RemoteInput> outputs = [];
                bool synthesizeShift = isPrintable && !shortcutActive && !_modifiers.HasAnyUiModifierActive &&
                                       dedupChar != '\0' && char.IsUpper(dedupChar) && !_modifiers.IsShiftActive;
                if (synthesizeShift)
                    outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: false));
                outputs.Add(new RemoteInput("key", VirtualKey: mapping.VirtualKey, ScanCode: mapping.ScanCode, Extended: mapping.Extended, Up: false));
                outputs.Add(new RemoteInput("key", VirtualKey: mapping.VirtualKey, ScanCode: mapping.ScanCode, Extended: mapping.Extended, Up: true));
                if (synthesizeShift)
                    outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: true));

                bool modsChanged = AppendOneShotReleases(outputs);
                return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ClearImeComposing: shortcutActive,
                    ModifiersChanged: modsChanged, RouteKind: shortcutActive ? "ime_key_shortcut" : "ime_key_scancode");
            }
        }

        if (unicodeChar is > 0 and <= 0xFFFF)
        {
            char ch = (char)unicodeChar;
            if (!char.IsControl(ch))
            {
                if (!isDown) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "ime_key_up");
                if (!canSend) return new KeyboardDispatchResult([], Consumed: true, RouteKind: "gated");
                RecordDedup(keycode, ch, timestampMs);
                return new KeyboardDispatchResult(BuildUnicodeChunks(ch.ToString(), CurrentTextMode()), Consumed: true, RouteKind: "ime_key_unicode");
            }
        }

        return new KeyboardDispatchResult([], Consumed: false, RouteKind: "ime_key_unhandled");
    }

    /// <summary>
    /// Determines whether an external physical keyboard KeyEvent should be routed to
    /// local IME composition rather than forwarded directly as a scancode.
    /// </summary>
    public bool ShouldPhysicalKeyRouteToLocalIme(int keycode, int metaState, bool editorHasFocus, bool imeComposing)
    {
        if (Mode == KeyboardInputMode.ScancodePreferred)
            return false;

        if (_modifiers.HasShortcutModifierActive || _modifiers.HasAnyUiModifierActive)
            return false;

        if (InputSourceClassifier.IsLocalImeBypassKey(keycode, metaState, imeComposing))
            return false;

        if (Mode == KeyboardInputMode.TextInput)
            return editorHasFocus && AndroidKeyTable.IsPrintableKeycode(keycode);

        // Auto mode: external keyboard uses direct scancode unless the user explicitly
        // opened the on-screen IME editor for local composition.
        return editorHasFocus;
    }

    /// <summary>
    /// In TextInput mode when the on-screen IME editor is NOT open, printable external
    /// keyboard characters without shortcut modifiers can be emitted directly as Unicode text.
    /// </summary>
    public bool ShouldPhysicalKeyEmitDirectUnicode(int keycode, int unicodeChar, int metaState)
    {
        if (Mode != KeyboardInputMode.TextInput)
            return false;
        if (_modifiers.HasShortcutModifierActive || _modifiers.HasAnyUiModifierActive)
            return false;
        if (InputSourceClassifier.IsLocalImeBypassKey(keycode, metaState, imeComposing: false))
            return false;
        if (!AndroidKeyTable.IsPrintableKeycode(keycode))
            return false;
        return unicodeChar is >= 32 and <= 0xFFFF;
    }

    /// <summary>
    /// Releases all active keyboard/mouse ownership and UI modifier states, and appends a
    /// protocol "release" reset packet so the remote Host clears any residual held keys.
    /// </summary>
    public RemoteInput[] ResetAll(bool includeProtocolRelease = true)
    {
        _composingText = "";
        ClearDedup();
        var released = _ownership.ReleaseAll();
        _modifiers.SyncClearUiState();

        if (!includeProtocolRelease)
            return released;

        var result = new RemoteInput[released.Length + 1];
        Array.Copy(released, result, released.Length);
        result[released.Length] = new RemoteInput("release");
        return result;
    }

    public void OnSessionInputsReleased()
    {
        _composingText = "";
        ClearDedup();
        _ownership.Reset();
        _modifiers.SyncClearUiState();
    }

    private KeyboardDispatchResult HandleShortcutText(string text, bool clearComposing)
    {
        // Only a single mappable character can safely complete a shortcut chord.
        // Multi-character commits, CJK, or emoji must never synthesize bogus shortcuts.
        if (text.Length == 1 && CharacterKeyMapper.TryMapForShortcut(text[0], out var mapping))
        {
            List<RemoteInput> outputs = [];
            // Never inject synthetic Shift for auto-capitalized letters during Ctrl/Alt/Win chords:
            // if the user wants Ctrl+Shift+V, they activate Shift explicitly.
            bool synthesizeShift = mapping.RequiresShift &&
                                   !_modifiers.IsShiftActive &&
                                   text[0] is not (>= 'A' and <= 'Z');
            AppendCharacterTap(outputs, mapping, synthesizeShift);
            bool modsChanged = AppendOneShotReleases(outputs);
            return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ClearImeComposing: clearComposing,
                ModifiersChanged: modsChanged, RouteKind: "ime_shortcut");
        }

        // Unmappable text while shortcut modifier is active: do not emit wrong keys or text,
        // release OneShot modifiers so they don't stay stuck, and signal UI feedback.
        List<RemoteInput> releases = [];
        bool released = AppendOneShotReleases(releases);
        return new KeyboardDispatchResult(releases.ToArray(), Consumed: true, ClearImeComposing: clearComposing,
            UnmappableShortcutFeedback: true, ModifiersChanged: released, RouteKind: "ime_shortcut_unmappable");
    }

    private KeyboardDispatchResult HandleUiModifiedText(string text, bool clearComposing)
    {
        // Shift or AltGr active via extended bar (without Ctrl/Alt/Win).
        if (text.Length == 1 && CharacterKeyMapper.TryMapForShortcut(text[0], out var mapping))
        {
            List<RemoteInput> outputs = [];
            AppendCharacterTap(outputs, mapping, synthesizeShift: false);
            bool modsChanged = AppendOneShotReleases(outputs);
            return new KeyboardDispatchResult(outputs.ToArray(), Consumed: true, ClearImeComposing: clearComposing,
                ModifiersChanged: modsChanged, RouteKind: "ime_ui_modified");
        }

        // Multi-char or non-ASCII text: release OneShot UI modifiers first, then emit Unicode text.
        List<RemoteInput> outputsFallback = [];
        bool changed = AppendOneShotReleases(outputsFallback);
        outputsFallback.AddRange(BuildUnicodeChunks(text, CurrentTextMode()));
        return new KeyboardDispatchResult(outputsFallback.ToArray(), Consumed: true, ClearImeComposing: clearComposing,
            ModifiersChanged: changed, RouteKind: "ime_unicode_after_mod");
    }

    private static void AppendCharacterTap(List<RemoteInput> outputs, CharacterKeyMapping mapping, bool synthesizeShift)
    {
        if (synthesizeShift)
            outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: false));
        outputs.Add(new RemoteInput("key", VirtualKey: mapping.VirtualKey, ScanCode: mapping.ScanCode, Extended: mapping.Extended, Up: false));
        outputs.Add(new RemoteInput("key", VirtualKey: mapping.VirtualKey, ScanCode: mapping.ScanCode, Extended: mapping.Extended, Up: true));
        if (synthesizeShift)
            outputs.Add(ModifierStateManager.CreateKeyInput(RemoteModifier.LeftShift, up: true));
    }

    private bool AppendOneShotReleases(List<RemoteInput> outputs)
    {
        bool hadOneShot = _modifiers.HasAnyOneShotUiModifier;
        if (!hadOneShot) return false;
        var releases = _modifiers.ReleaseOneShotUiModifiers();
        outputs.AddRange(releases);
        return true;
    }

    public static RemoteInput[] BuildUnicodeChunks(string text, string? textMode = null)
    {
        if (string.IsNullOrEmpty(text)) return [];
        List<RemoteInput> chunks = [];
        int offset = 0;
        while (offset < text.Length)
        {
            int length = Math.Min(MaximumUnicodeChunkLength, text.Length - offset);
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1]))
                length--;
            if (length <= 0) break;
            string chunk = text.Substring(offset, length);
            if (InputProtocol.TextValid(chunk))
                chunks.Add(new RemoteInput("text", Text: chunk, TextMode: textMode));
            offset += length;
        }
        return chunks.ToArray();
    }

    private void RecordDedup(int keycode, char ch, long timestampMs)
    {
        _lastDedupKeycode = keycode;
        _lastDedupChar = ch;
        _lastDedupTimestampMs = timestampMs;
    }

    private bool IsDuplicateText(char ch, long timestampMs)
    {
        if (_lastDedupTimestampMs == long.MinValue) return false;
        long delta = timestampMs - _lastDedupTimestampMs;
        if (delta < 0 || delta > DeduplicationWindowMilliseconds) return false;
        if (_lastDedupChar != '\0' && char.ToUpperInvariant(_lastDedupChar) == char.ToUpperInvariant(ch))
        {
            ClearDedup();
            return true;
        }
        if (ch is '\r' or '\n' && _lastDedupKeycode is AndroidInputConstants.KeycodeEnter or AndroidInputConstants.KeycodeNumpadEnter)
        {
            ClearDedup();
            return true;
        }
        return false;
    }

    private void ClearDedup()
    {
        _lastDedupTimestampMs = long.MinValue;
        _lastDedupKeycode = 0;
        _lastDedupChar = '\0';
    }
}
