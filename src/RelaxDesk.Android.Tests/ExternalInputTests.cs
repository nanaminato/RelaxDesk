using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile.Media;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Android.Tests;

internal static class ExternalInputTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string msg)
        {
            if (!pass) throw new InvalidOperationException(msg);
            checks++;
        }

        // 1. InputSourceClassifier — motion routes
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceMouse, AndroidInputConstants.ToolTypeMouse, 0) == InputRoute.Mouse,
            "Standard physical mouse routes to Mouse");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceTouchscreen, AndroidInputConstants.ToolTypeMouse, 0) == InputRoute.Mouse,
            "Mouse toolType overrides touchscreen source");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceMouseRelative, AndroidInputConstants.ToolTypeMouse, 0) == InputRoute.MouseRelative,
            "Captured relative mouse routes to MouseRelative");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceTouchscreen, AndroidInputConstants.ToolTypeFinger, 0) == InputRoute.Finger,
            "Finger on touchscreen routes to Finger");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceTouchscreen, AndroidInputConstants.ToolTypeStylus, 0) == InputRoute.Stylus,
            "Stylus routes to Stylus");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceStylus, AndroidInputConstants.ToolTypeEraser, 0) == InputRoute.Stylus,
            "Eraser routes to Stylus");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceMouse, AndroidInputConstants.ToolTypeFinger, AndroidInputConstants.ClassificationTwoFingerSwipe) == InputRoute.TouchpadGesture,
            "Android 14+ two-finger touchpad swipe routes to TouchpadGesture");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceMouse, AndroidInputConstants.ToolTypeFinger, AndroidInputConstants.ClassificationPinch) == InputRoute.TouchpadGesture,
            "Android 14+ touchpad pinch routes to TouchpadGesture");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceMouse, AndroidInputConstants.ToolTypeFinger, AndroidInputConstants.ClassificationMultiFingerSwipe) == InputRoute.SystemNavigation,
            "Multi-finger touchpad swipe stays SystemNavigation");
        Check(InputSourceClassifier.ClassifyMotion(AndroidInputConstants.SourceTouchpad, AndroidInputConstants.ToolTypeFinger, 0) == InputRoute.TouchpadRaw,
            "Raw legacy touchpad routes to TouchpadRaw");
        Check(InputSourceClassifier.ClassifyMotion(0, AndroidInputConstants.ToolTypeUnknown, 0) == InputRoute.Ignore,
            "Unknown motion source is ignored");

        // 2. InputSourceClassifier — key routes & Local IME bypass
        Check(InputSourceClassifier.ClassifyKey(AndroidInputConstants.KeycodeHome, AndroidInputConstants.SourceKeyboard, AndroidInputConstants.KeyboardTypeAlphabetic, false) == InputRoute.SystemNavigation,
            "Home key stays SystemNavigation");
        Check(InputSourceClassifier.ClassifyKey(AndroidInputConstants.KeycodeVolumeUp, AndroidInputConstants.SourceKeyboard, AndroidInputConstants.KeyboardTypeAlphabetic, false) == InputRoute.SystemNavigation,
            "VolumeUp stays SystemNavigation");
        Check(InputSourceClassifier.ClassifyKey(AndroidInputConstants.KeycodeBack, 0, AndroidInputConstants.KeyboardTypeNone, true) == InputRoute.SystemNavigation,
            "Navigation bar Back stays SystemNavigation");
        Check(InputSourceClassifier.ClassifyKey(AndroidInputConstants.KeycodeBack, AndroidInputConstants.SourceMouse, AndroidInputConstants.KeyboardTypeNone, false) == InputRoute.Ignore,
            "Mouse-synthesized Back key is ignored (consumed)");
        Check(InputSourceClassifier.ClassifyKey(AndroidInputConstants.KeycodeForward, AndroidInputConstants.SourceMouse, AndroidInputConstants.KeyboardTypeNone, false) == InputRoute.Ignore,
            "Mouse-synthesized Forward key is ignored (consumed)");
        Check(InputSourceClassifier.ClassifyKey(29, AndroidInputConstants.SourceKeyboard, AndroidInputConstants.KeyboardTypeAlphabetic, false) == InputRoute.Keyboard,
            "Physical alphabetic keyboard routes to Keyboard");
        Check(InputSourceClassifier.ClassifyKey(29, AndroidInputConstants.SourceKeyboard | AndroidInputConstants.SourceMouse, AndroidInputConstants.KeyboardTypeAlphabetic, false) == InputRoute.Keyboard,
            "Combo keyboard+mouse KeyEvent routes to Keyboard");
        Check(InputSourceClassifier.ClassifyKey(29, AndroidInputConstants.SourceKeyboard, AndroidInputConstants.KeyboardTypeNonAlphabetic, true) == InputRoute.Ignore,
            "Virtual non-alphabetic key is ignored");

        Check(InputSourceClassifier.IsLocalImeBypassKey(29, AndroidInputConstants.MetaCtrlOn, imeComposing: true),
            "Ctrl+A bypasses Local IME even while composing");
        Check(InputSourceClassifier.IsLocalImeBypassKey(29, AndroidInputConstants.MetaAltLeftOn | AndroidInputConstants.MetaAltOn, imeComposing: false),
            "Left Alt chord bypasses Local IME");
        Check(!InputSourceClassifier.IsLocalImeBypassKey(29, AndroidInputConstants.MetaAltRightOn | AndroidInputConstants.MetaAltOn, imeComposing: false),
            "AltGr (Right Alt) does not bypass Local IME for character composition");
        Check(InputSourceClassifier.IsLocalImeBypassKey(AndroidInputConstants.KeycodeF1, 0, imeComposing: true),
            "F1 bypasses Local IME");
        Check(InputSourceClassifier.IsLocalImeBypassKey(AndroidInputConstants.KeycodeDpadLeft, 0, imeComposing: true),
            "Arrow keys bypass Local IME");
        Check(!InputSourceClassifier.IsLocalImeBypassKey(AndroidInputConstants.KeycodeEnter, 0, imeComposing: true),
            "Enter stays with IME while composing");
        Check(InputSourceClassifier.IsLocalImeBypassKey(AndroidInputConstants.KeycodeEnter, 0, imeComposing: false),
            "Enter bypasses IME when not composing");

        // Local control chords
        Check(InputSourceClassifier.CheckLocalControlChord(AndroidInputConstants.KeycodeMoveHome, ctrlHeld: true, altHeld: true) == LocalControlAction.ReleaseCaptureAndShowToolbar,
            "Ctrl+Alt+Home triggers ReleaseCaptureAndShowToolbar");
        Check(InputSourceClassifier.CheckLocalControlChord(AndroidInputConstants.KeycodeMoveEnd, ctrlHeld: true, altHeld: true) == LocalControlAction.SendSecureAttention,
            "Ctrl+Alt+End triggers SendSecureAttention");
        Check(InputSourceClassifier.CheckLocalControlChord(AndroidInputConstants.KeycodeMoveHome, ctrlHeld: true, altHeld: false) == LocalControlAction.None,
            "Ctrl+Home without Alt is not a local control chord");

        // 3. MouseButtonReconciler — dedup, ordering, outside bounds, multi-device
        var reconciler = new MouseButtonReconciler();
        var t1 = reconciler.Reconcile(7, AndroidInputConstants.ButtonPrimary, allowNewPresses: true);
        Check(t1.Length == 1 && t1[0] is { Kind: "button", Button: 1, Up: false }, "Primary press emits button 1 down");
        var t1Dup = reconciler.Reconcile(7, AndroidInputConstants.ButtonPrimary, allowNewPresses: true);
        Check(t1Dup.Length == 0 && reconciler.DuplicateSuppressedCount == 1, "Duplicate touch/generic motion press is suppressed");
        var t2 = reconciler.Reconcile(7, AndroidInputConstants.ButtonPrimary | AndroidInputConstants.ButtonSecondary, allowNewPresses: true);
        Check(t2.Length == 1 && t2[0] is { Kind: "button", Button: 2, Up: false }, "Secondary added while primary held");
        var t3 = reconciler.Reconcile(7, AndroidInputConstants.ButtonTertiary, allowNewPresses: true);
        Check(t3.Length == 3 &&
              t3[0] is { Button: 1, Up: true } &&
              t3[1] is { Button: 2, Up: true } &&
              t3[2] is { Button: 3, Up: false }, "Releases emit before presses in Primary..Forward order");
        // Outside video bounds: new press blocked, release of held button 3 allowed
        var t4 = reconciler.Reconcile(7, AndroidInputConstants.ButtonBack, allowNewPresses: false);
        Check(t4.Length == 1 && t4[0] is { Button: 3, Up: true } && reconciler.GetHeldMask(7) == 0,
            "Outside bounds suppresses new press while releasing held button");
        // Back and Forward buttons
        var tBack = reconciler.Reconcile(7, AndroidInputConstants.ButtonBack | AndroidInputConstants.ButtonForward, allowNewPresses: true);
        Check(tBack.Length == 2 && tBack[0].Button == 4 && tBack[1].Button == 5, "Back=4 and Forward=5 mapped");
        var tCancel = reconciler.CancelDevice(7);
        Check(tCancel.Length == 2 && tCancel[0] is { Button: 4, Up: true } && tCancel[1] is { Button: 5, Up: true },
            "CancelDevice releases all held buttons for device");
        // Multi-device isolation
        reconciler.Reconcile(7, AndroidInputConstants.ButtonPrimary, allowNewPresses: true);
        reconciler.Reconcile(8, AndroidInputConstants.ButtonSecondary, allowNewPresses: true);
        reconciler.RemoveDevice(7);
        Check(reconciler.GetHeldMask(7) == 0 && reconciler.GetHeldMask(8) == AndroidInputConstants.ButtonSecondary,
            "Removing device 7 does not disturb device 8");

        // 4. InputOwnershipTracker — multi-owner aggregation, sticky + physical Ctrl, orphan up, LIFO release
        var tracker = new InputOwnershipTracker();
        var ctrlKey = new RemoteInput("key", VirtualKey: 0xA2, ScanCode: 0x1D, Extended: false);
        var aKey = new RemoteInput("key", VirtualKey: 0x41, ScanCode: 0x1E, Extended: false);
        var dev1 = InputOwner.FromDevice(10);
        var dev2 = InputOwner.FromDevice(11);

        Check(tracker.Press(InputOwner.StickyUi, ctrlKey) is { Kind: "key", VirtualKey: 0xA2, Up: false },
            "First owner (StickyUi) emits Ctrl down");
        Check(tracker.Press(dev1, ctrlKey) is null, "Second owner (physical keyboard) does not emit duplicate Ctrl down");
        Check(tracker.Release(InputOwner.StickyUi, ctrlKey) is null && tracker.IsKeyHeldByVirtualKey(0xA2),
            "Releasing StickyUi keeps Ctrl held while physical keyboard holds it");
        Check(tracker.Release(dev1, ctrlKey) is { Kind: "key", VirtualKey: 0xA2, Up: true } && !tracker.IsKeyHeldByVirtualKey(0xA2),
            "Releasing last owner emits Ctrl up");
        Check(tracker.Release(dev1, ctrlKey) is null && tracker.OrphanReleaseCount == 1,
            "Orphan key up is suppressed and counted");

        // Repeat requires ownership
        Check(tracker.Repeat(dev1, aKey) is null, "Repeat ignored when device does not own key");
        Check(tracker.Press(dev1, aKey) is { Kind: "key", Up: false, Repeat: false }, "Key A press emitted");
        Check(tracker.Repeat(dev1, aKey) is { Kind: "key", Up: false, Repeat: true }, "Repeat forwarded while owned");
        Check(tracker.ActiveInputCount == 1, "Repeat does not duplicate active entry");

        // ReleaseOwner only releases keys solely owned by that owner, in LIFO order
        tracker.Press(dev1, ctrlKey);
        tracker.Press(dev2, ctrlKey);
        var bKey = new RemoteInput("key", VirtualKey: 0x42, ScanCode: 0x30, Extended: false);
        tracker.Press(dev1, bKey);
        var relDev1 = tracker.ReleaseOwner(dev1);
        Check(relDev1.Length == 2 && relDev1[0].VirtualKey == 0x42 && relDev1[1].VirtualKey == 0x41,
            "ReleaseOwner releases B then A (LIFO) and keeps shared Ctrl held for dev2");
        Check(tracker.IsKeyHeldByVirtualKey(0xA2), "Shared Ctrl remains held by dev2");
        var relAll = tracker.ReleaseAll();
        Check(relAll.Length == 1 && relAll[0] is { VirtualKey: 0xA2, Up: true } && tracker.ActiveInputCount == 0,
            "ReleaseAll drains remaining inputs");

        // Reset clears without emitting
        tracker.Press(dev1, aKey);
        tracker.Reset();
        Check(tracker.ActiveInputCount == 0, "Reset clears tracker locally");

        // 5. AndroidKeyTable — evdev priority, fallback, special cases, InputProtocol.Valid for every entry
        foreach (var (evdev, map) in AndroidKeyTable.EvdevMappings)
        {
            var down = new RemoteInput("key", VirtualKey: map.VirtualKey, ScanCode: map.ScanCode, Extended: map.Extended, Up: false);
            var up = down with { Up = true };
            Check(InputProtocol.Valid(down) && InputProtocol.Valid(up), $"Evdev {evdev} mapping produces valid input-v2");
        }
        foreach (var (kc, map) in AndroidKeyTable.KeycodeMappings)
        {
            var down = new RemoteInput("key", VirtualKey: map.VirtualKey, ScanCode: map.ScanCode, Extended: map.Extended, Up: false);
            var up = down with { Up = true };
            Check(InputProtocol.Valid(down) && InputProtocol.Valid(up), $"Keycode {kc} mapping produces valid input-v2");
        }
        Check(AndroidKeyTable.TryMap(30, 0, out var mapA) && mapA is { VirtualKey: 0x41, ScanCode: 0x1E, Extended: false },
            "Evdev 30 maps to A with non-zero Set 1 scan code 0x1E");
        Check(AndroidKeyTable.TryMap(54, 60, out var mapRShift) && mapRShift is { VirtualKey: 0xA1, ScanCode: 0x36, Extended: false },
            "Right Shift is non-extended");
        Check(AndroidKeyTable.TryMap(97, 114, out var mapRCtrl) && mapRCtrl is { VirtualKey: 0xA3, ScanCode: 0x1D, Extended: true },
            "Right Ctrl is extended");
        Check(AndroidKeyTable.TryMap(119, 121, out var mapPause) && mapPause is { VirtualKey: 0x13, ScanCode: 0, Extended: false },
            "Pause uses ScanCode=0 per Host contract");
        Check(AndroidKeyTable.TryMap(0, 144, out var mapNum0) && mapNum0 is { VirtualKey: 0x60, ScanCode: 0x52, Extended: false },
            "Keycode fallback maps Numpad 0 with scan code");
        Check(AndroidKeyTable.TryMap(0, 327, out var mapF13) && mapF13 is { VirtualKey: 0x7C, ScanCode: 0x64, Extended: false },
            "Keycode fallback maps F13");
        Check(!AndroidKeyTable.TryMap(0, 9999, out _), "Unknown key does not map");
        Check(AndroidKeyTable.IsPrintableKeycode(29) && !AndroidKeyTable.IsPrintableKeycode(AndroidInputConstants.KeycodeEscape),
            "Printable key redaction distinguishes A from Escape");

        // 6. ScrollAccumulator — fractional accumulation, sign, modes, clamp, per-device isolation
        var scroll = new ScrollAccumulator { Mode = ScrollEmissionMode.StandardNotch };
        Check(scroll.AccumulateAxis(1, 0f, 0.4f) == (0, 0), "Sub-notch 0.4 accumulates without emitting");
        Check(scroll.AccumulateAxis(1, 0f, 0.4f) == (0, 0), "0.8 still below 1.0 notch");
        Check(scroll.AccumulateAxis(1, 0f, 0.4f) == (0, 120), "1.2 emits +120 and retains +0.2 remainder");
        Check(scroll.AccumulateAxis(1, 0f, -1.2f) == (0, -120), "Negative delta cancels remainder and emits -120");
        Check(scroll.AccumulateAxis(2, -1.0f, 0f) == (-120, 0), "Horizontal scroll on device 2 independent of device 1");
        Check(scroll.AccumulateAxis(1, 0f, 50f) == (0, ScrollAccumulator.MaximumStep), "Scroll step clamps to MaximumStep");
        scroll.ResetDevice(1);
        Check(scroll.AccumulateAxis(1, 0f, 0.5f) == (0, 0), "ResetDevice clears remainder");

        scroll.Mode = ScrollEmissionMode.Precision;
        Check(scroll.AccumulateAxis(3, 0f, 0.25f) == (0, 30), "Precision mode emits fractional wheel units (30)");
        Check(scroll.AccumulatePixels(4, 28f, -56f, 28f) == (120, -240), "Touchpad pixel distance converts by pixelsPerNotch");

        // 7. PointerCaptureStateMachine — P1 lifecycle
        var capture = new PointerCaptureStateMachine();
        Check(!capture.Request(100, supported: false, hasWindowFocus: true, canSendInput: true) && capture.State == PointerCaptureState.Absolute,
            "Unsupported device stays Absolute");
        Check(capture.Request(100, supported: true, hasWindowFocus: true, canSendInput: true) && capture.State == PointerCaptureState.Requested,
            "Valid request transitions to Requested");
        Check(!capture.CheckTimeout(900) && capture.State == PointerCaptureState.Requested, "Before 1s timeout stays Requested");
        Check(capture.CheckTimeout(1100) && capture.State == PointerCaptureState.Absolute, "After 1s timeout returns to Absolute");
        capture.Request(2000, true, true, true);
        capture.OnPlatformCaptureChanged(true);
        Check(capture.IsCaptured, "Platform capture callback enters Captured");
        Check(capture.Release() && !capture.IsCaptured, "Release transitions back to Absolute and signals platform release");
        Check(!capture.Release(), "Second release is a no-op");

        CheckTouchpadPress(Check);
        return checks;
    }

    static void CheckTouchpadPress(Action<bool, string> check)
    {
        var viewport = new ViewportMapper();
        var held = new InputOwnershipTracker();
        var queue = new OutgoingControlQueue();
        long seq = 0;
        bool Send(RemoteInput input) => queue.TryWrite(InputProtocol.Encode(input, ++seq, 1));
        var left = new RemoteInput("button", Button: 1);
        check(!TouchpadInput.TryPress(viewport, held, left, Send) && queue.Depth == 0,
            "Unconfigured view cannot click a stale host position");
        viewport.SetViewSize(2304, 1440);
        viewport.SetVideoSize(2560, 1440);
        viewport.ApplyScaleAndPan(1.5f, 1100, 640, 20, -30);
        check(viewport.TryApplyRelativeDelta(230, -130, 1.2f, out int x, out int y), "Predict touchpad movement");
        var expected = new RemoteInput("move", X: x, Y: y);
        foreach (var down in new[] { left, left, left with { Button = 2 } })
        {
            check(TouchpadInput.TryPress(viewport, held, down, Send), "Touchpad press queued");
            var up = held.Release(InputOwner.Touch, down);
            check(up != null && Send(up), "Touchpad release queued");
            check(queue.TryRead(out var move) && move?.Input == expected &&
                queue.TryRead(out var press) && press?.Input == down &&
                queue.TryRead(out var release) && release?.Input == (down with { Up = true }) && queue.Depth == 0,
                "Each click restores predicted coordinates before down, followed by up only");
        }
        check(viewport.CursorNormalizedX == x && viewport.CursorNormalizedY == y, "Press preserves local prediction");
        check(!TouchpadInput.TryPress(viewport, held, left, _ => false) && !held.IsHeld(left),
            "Rejected synchronization leaves no held button");
        check(!TouchpadInput.TryPress(viewport, held, left, input => input.Kind == "move") && !held.IsHeld(left),
            "Rejected press releases touch ownership");
        Send(new("move", X: 0, Y: 0));
        check(TouchpadInput.TryPress(viewport, held, left, Send) && queue.TryRead(out var first) &&
            first?.Input == expected && queue.TryRead(out var second) && second?.Input == left && queue.Depth == 0,
            "Drag start replaces a stale queued move with the displayed position");
        check(viewport.TryApplyRelativeDelta(10, 0, 1, out int dx, out int dy) && dx > x && dy == y,
            "Drag continues from predicted position without waiting for Host");
        check(held.Release(InputOwner.Touch, left) == (left with { Up = true }), "Drag released");
        held.Press(InputOwner.FromDevice(1), left);
        check(!TouchpadInput.TryPress(viewport, held, left, Send) && queue.Depth == 0 &&
            held.Release(InputOwner.Touch, left) == null && held.IsHeld(left),
            "Touch does not reposition or release a physical mouse drag");
    }
}
