using RelaxDesk.Core.Input;

namespace RelaxDesk.Windows.Input;

public enum TextInjectionRoute
{
    Unicode = 0,
    Scancode = 1,
    Unavailable = 2
}

public readonly record struct TextInjectionOptions(
    bool AutoClassificationEnabled = true,
    bool AllowNestedRdpAuto = true,
    int MaxBatchEvents = 128)
{
    public static TextInjectionOptions Default => new(
        AutoClassificationEnabled: Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_AUTO_TEXT_SCANCODE") != "1",
        AllowNestedRdpAuto: Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_AUTO_NESTED_RDP_SCANCODE") != "1",
        MaxBatchEvents: 128);
}

internal readonly record struct TextInjectionPlanResult(
    TextInjectionRoute Route,
    NativeInput[] Events,
    string ReasonCode,
    TextTargetCategory TargetCategory,
    int[] BatchBoundaries);

public readonly record struct TextInjectionOutcome(
    TextInjectionRoute Route,
    string ReasonCode,
    TextTargetCategory TargetCategory,
    bool PartialOrAborted = false)
{
    public static string? Status(TextInjectionOutcome? result, string mode, bool detailed)
    {
        // A completed admin pipe write only confirms forwarding. Neither
        // elevated nor service workers report the result of SendInput.
        if (result is not { } value) return detailed ? TextInjectionProtocol.StatusUnknown : null;
        return value.Route switch
        {
            TextInjectionRoute.Unavailable when !detailed => TextInjectionProtocol.StatusUnavailable,
            TextInjectionRoute.Unavailable => value.PartialOrAborted
                ? TextInjectionProtocol.StatusPartial : TextInjectionProtocol.StatusRejected,
            TextInjectionRoute.Scancode => TextInjectionProtocol.StatusScancode,
            TextInjectionRoute.Unicode when mode == TextInjectionProtocol.ModeScancodePreferred ||
                value.TargetCategory == TextTargetCategory.VerifiedVmConsole => TextInjectionProtocol.StatusUnicodeFallback,
            _ => detailed ? TextInjectionProtocol.StatusUnicode : null
        };
    }
}

internal static class TextInjectionPlanner
{
    private const uint MapVkToVscEx = 4;
    private const uint ToUnicodeNoStateChangeFlag = 4;
    private const ushort LeftShiftScanCode = 0x2A;
    private const uint KeyEventScancode = 0x0008;
    private const uint KeyEventExtended = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const int VkShift = 0x10;
    private const int VkLeftShift = 0xA0;
    private const int VkCapital = 0x14;
    private const int MaxEventsPerUtf16Unit = 6;

    public static TextInjectionPlanResult Plan(
        string text,
        string? textMode,
        ForegroundWindowSnapshot context,
        bool hasConflictingRemoteHeldKeys,
        IKeyboardLayoutMapper mapper,
        TextTargetClassifier classifier,
        TextInjectionOptions options)
    {
        if (!InputProtocol.TextValid(text))
            throw new InvalidDataException("Invalid text input");

        if (context.IsSecureDesktop || !string.Equals(context.InputDesktop, "Default", StringComparison.OrdinalIgnoreCase))
            return BuildUnicodeResult(text, "secure_desktop", TextTargetCategory.SecureDesktop);

        if (textMode is null)
            return BuildUnicodeResult(text, "legacy_unicode", TextTargetCategory.Ordinary);

        if (textMode == TextInjectionProtocol.ModeUnicode)
            return BuildUnicodeResult(text, "forced_unicode", TextTargetCategory.Ordinary);

        var match = classifier.Classify(context, options.AllowNestedRdpAuto);

        if (textMode == TextInjectionProtocol.ModeAuto)
        {
            if (!options.AutoClassificationEnabled)
                return BuildUnicodeResult(text, "auto_disabled", match.Category);
            if (match.Category != TextTargetCategory.VerifiedVmConsole)
                return BuildUnicodeResult(text, match.ReasonCode, match.Category);
        }
        else if (textMode != TextInjectionProtocol.ModeScancodePreferred)
        {
            return BuildUnicodeResult(text, "unknown_mode", match.Category);
        }

        if (hasConflictingRemoteHeldKeys || context.HasLocalActiveModifier)
            return BuildUnicodeResult(text, "active_modifier_conflict", match.Category);

        if (context.KeyboardLayout == 0)
            return BuildUnicodeResult(text, "layout_unavailable", match.Category);

        int maxBatch = Math.Clamp(options.MaxBatchEvents, 4, 256);
        int maxTotalEvents = text.Length * MaxEventsPerUtf16Unit;
        var events = new List<NativeInput>(Math.Min(text.Length * 4, maxTotalEvents));
        var boundaries = new List<int>();
        int currentBatchStart = 0;

        byte[] keyState = new byte[256];
        Span<char> verifyBuffer = stackalloc char[8];

        foreach (var rune in text.EnumerateRunes())
        {
            int scalar = rune.Value;
            // First stage: reject control chars (including CR/LF/Tab) and non-BMP scalars (Emoji, etc.).
            if (scalar < 0x20 || scalar == 0x7F)
                return BuildUnicodeResult(text, "control_char", match.Category);
            if (scalar > 0xFFFF)
                return BuildUnicodeResult(text, "non_bmp_char", match.Category);

            char ch = (char)scalar;
            if (!TryMapSingleCharacter(ch, context, mapper, keyState, verifyBuffer, out ushort scanCode, out bool extended, out bool needsShift, out string failureReason))
                return BuildUnicodeResult(text, failureReason, match.Category);

            int needed = needsShift ? 4 : 2;
            if (events.Count + needed > maxTotalEvents)
                return BuildUnicodeResult(text, "event_bound_exceeded", match.Category);

            // Split batch only at complete character + closed modifier boundaries.
            if (events.Count - currentBatchStart + needed > maxBatch && events.Count > currentBatchStart)
            {
                boundaries.Add(events.Count);
                currentBatchStart = events.Count;
            }

            if (needsShift)
                events.Add(MakeScancodeKey(LeftShiftScanCode, extended: false, up: false));

            events.Add(MakeScancodeKey(scanCode, extended, up: false));
            events.Add(MakeScancodeKey(scanCode, extended, up: true));

            if (needsShift)
                events.Add(MakeScancodeKey(LeftShiftScanCode, extended: false, up: true));
        }

        if (events.Count == 0)
            return BuildUnicodeResult(text, "empty_plan", match.Category);

        boundaries.Add(events.Count);
        return new TextInjectionPlanResult(
            TextInjectionRoute.Scancode,
            events.ToArray(),
            "scancode_planned",
            match.Category,
            boundaries.ToArray());
    }

    private static bool TryMapSingleCharacter(
        char ch,
        ForegroundWindowSnapshot context,
        IKeyboardLayoutMapper mapper,
        byte[] keyState,
        Span<char> verifyBuffer,
        out ushort scanCode,
        out bool extended,
        out bool needsShift,
        out string failureReason)
    {
        scanCode = 0;
        extended = false;
        needsShift = false;
        failureReason = "";

        short vkScan = mapper.VkKeyScanEx(ch, context.KeyboardLayout);
        if (vkScan == -1)
        {
            failureReason = "unmappable_char";
            return false;
        }

        int vk = vkScan & 0xFF;
        int shiftState = (vkScan >> 8) & 0xFF;
        if (vk is < 1 or > 254)
        {
            failureReason = "unmappable_char";
            return false;
        }

        // First stage: reject Ctrl, Alt, AltGr (Ctrl+Alt), and Hankaku/extra shift states.
        if ((shiftState & 0x06) == 0x06)
        {
            failureReason = "altgr_unsupported";
            return false;
        }
        if ((shiftState & ~0x01) != 0)
        {
            failureReason = "unsupported_modifier";
            return false;
        }

        bool baseShift = (shiftState & 0x01) != 0;
        uint vsc = mapper.MapVirtualKeyEx((uint)vk, MapVkToVscEx, context.KeyboardLayout);
        if (vsc == 0)
        {
            failureReason = "unmapped_scancode";
            return false;
        }

        uint prefix = (vsc >> 8) & 0xFF;
        uint lowScan = vsc & 0xFF;
        if (lowScan == 0 || prefix == 0xE1 || prefix is not (0 or 0xE0))
        {
            failureReason = "unsupported_scancode_prefix";
            return false;
        }

        scanCode = (ushort)lowScan;
        extended = prefix == 0xE0;

        if (!context.CapsLockReliable)
        {
            // When CapsLock state is unreliable, only accept characters whose output is
            // invariant with respect to CapsLock (e.g. digits/punctuation on en-US).
            int withoutCaps = VerifyWithState(mapper, (uint)vk, lowScan, baseShift, capsLockOn: false, context.KeyboardLayout, keyState, verifyBuffer, out char c0);
            int withCaps = VerifyWithState(mapper, (uint)vk, lowScan, baseShift, capsLockOn: true, context.KeyboardLayout, keyState, verifyBuffer, out char c1);
            if (withoutCaps < 0 || withCaps < 0)
            {
                failureReason = "dead_key";
                return false;
            }
            if (withoutCaps != 1 || withCaps != 1 || c0 != ch || c1 != ch)
            {
                failureReason = "capslock_unreliable";
                return false;
            }
            needsShift = baseShift;
            return true;
        }

        int verified = VerifyWithState(mapper, (uint)vk, lowScan, baseShift, context.CapsLockOn, context.KeyboardLayout, keyState, verifyBuffer, out char produced);
        if (verified < 0)
        {
            failureReason = "dead_key";
            return false;
        }
        if (verified == 1 && produced == ch)
        {
            needsShift = baseShift;
            return true;
        }

        // VkKeyScanEx ignores CapsLock; when CapsLock is active on the target, toggling Shift
        // may produce the exact target character (e.g. lowercase 'a' requires Shift when CapsLock is ON).
        if (context.CapsLockOn)
        {
            bool flippedShift = !baseShift;
            int flipped = VerifyWithState(mapper, (uint)vk, lowScan, flippedShift, capsLockOn: true, context.KeyboardLayout, keyState, verifyBuffer, out char flippedChar);
            if (flipped < 0)
            {
                failureReason = "dead_key";
                return false;
            }
            if (flipped == 1 && flippedChar == ch)
            {
                needsShift = flippedShift;
                return true;
            }
        }

        failureReason = "reverse_verify_failed";
        return false;
    }

    private static int VerifyWithState(
        IKeyboardLayoutMapper mapper,
        uint vk,
        uint scanCode,
        bool shiftDown,
        bool capsLockOn,
        nint hkl,
        byte[] keyState,
        Span<char> buffer,
        out char produced)
    {
        Array.Clear(keyState);
        if (shiftDown)
        {
            keyState[VkShift] = 0x80;
            keyState[VkLeftShift] = 0x80;
        }
        if (capsLockOn)
            keyState[VkCapital] = 0x01;

        buffer.Clear();
        int count = mapper.ToUnicodeEx(vk, scanCode, keyState, buffer, ToUnicodeNoStateChangeFlag, hkl);
        produced = count == 1 ? buffer[0] : '\0';
        return count;
    }

    private static NativeInput MakeScancodeKey(ushort scanCode, bool extended, bool up) => new()
    {
        Type = 1,
        Value = new()
        {
            Keyboard = new()
            {
                Key = 0,
                Scan = scanCode,
                Flags = KeyEventScancode | (extended ? KeyEventExtended : 0) | (up ? KeyEventKeyUp : 0)
            }
        }
    };

    private static TextInjectionPlanResult BuildUnicodeResult(string text, string reasonCode, TextTargetCategory category)
    {
        var events = WindowsInputPlan.BuildUnicodeText(text);
        return new TextInjectionPlanResult(
            TextInjectionRoute.Unicode,
            events,
            reasonCode,
            category,
            events.Length > 0 ? [events.Length] : []);
    }
}
