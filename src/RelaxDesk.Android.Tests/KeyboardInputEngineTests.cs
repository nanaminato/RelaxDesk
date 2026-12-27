using RelaxDesk.Core.Input;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Android.Tests;

internal static class KeyboardInputEngineTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string msg)
        {
            if (!pass) throw new InvalidOperationException(msg);
            checks++;
        }

        void AssertAllValid(IEnumerable<RemoteInput> inputs, string context)
        {
            foreach (var item in inputs)
                Check(InputProtocol.Valid(item), $"Invalid protocol packet in {context}: {item.Kind}");
        }

        // 1. Gboard ordinary English typing in Auto mode (composing not leaked, commit is Unicode)
        {
            var engine = new KeyboardInputEngine();
            var c1 = engine.HandleImeSetComposingText("h", 100, canSend: true);
            var c2 = engine.HandleImeSetComposingText("he", 120, canSend: true);
            var c3 = engine.HandleImeSetComposingText("hello", 150, canSend: true);
            Check(c1.Outputs.Length == 0 && c2.Outputs.Length == 0 && c3.Outputs.Length == 0,
                "Composing text must not be sent prematurely");
            Check(engine.IsImeComposing, "Engine tracks active composing state");

            var commit = engine.HandleImeCommitText("hello ", 200, canSend: true);
            AssertAllValid(commit.Outputs, "gboard_en_commit");
            Check(commit.Outputs.Length == 1 && commit.Outputs[0] is { Kind: "text", Text: "hello " },
                "Auto mode sends ordinary English commit as Unicode text");
            Check(!engine.IsImeComposing, "Commit clears composing state");
        }

        // 2. Gboard + extended Ctrl -> Ctrl+V via SetComposingText("v") (Gboard default behavior)
        {
            var engine = new KeyboardInputEngine();
            var mod = engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 1000, canSend: true);
            AssertAllValid(mod.Outputs, "ctrl_tap");
            Check(mod.Outputs.Length == 1 && mod.Outputs[0] is { Kind: "key", VirtualKey: 0xA2, ScanCode: 0x1D, Up: false },
                "Tapping Ctrl emits LeftCtrl Down once");
            Check(engine.Modifiers.GetUiState(RemoteModifier.LeftCtrl) == ModifierLatchState.OneShot,
                "Single tap enters OneShot state");

            var comp = engine.HandleImeSetComposingText("v", 1200, canSend: true);
            AssertAllValid(comp.Outputs, "ctrl_v_composing");
            Check(comp.Consumed && comp.ClearImeComposing && comp.ModifiersChanged,
                "Ctrl+V via SetComposingText is intercepted, requests composing clear, and updates modifiers");
            Check(comp.Outputs.Length == 3 &&
                  comp.Outputs[0] is { Kind: "key", VirtualKey: 0x56, ScanCode: 0x2F, Up: false } &&
                  comp.Outputs[1] is { Kind: "key", VirtualKey: 0x56, ScanCode: 0x2F, Up: true } &&
                  comp.Outputs[2] is { Kind: "key", VirtualKey: 0xA2, ScanCode: 0x1D, Up: true },
                "Ctrl+V emits V Down, V Up, Ctrl Up without duplicating Ctrl Down");
            Check(engine.Modifiers.GetUiState(RemoteModifier.LeftCtrl) == ModifierLatchState.Inactive,
                "OneShot Ctrl auto-releases after chord");
        }

        // 3. Auto-capitalized Gboard 'V' with Ctrl must NOT synthesize Shift (must be Ctrl+V, not Ctrl+Shift+V)
        {
            var engine = new KeyboardInputEngine();
            engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 1000, canSend: true);
            var commit = engine.HandleImeCommitText("V", 1100, canSend: true);
            AssertAllValid(commit.Outputs, "ctrl_V_autocap");
            Check(commit.Outputs.Length == 3 &&
                  commit.Outputs[0] is { Kind: "key", VirtualKey: 0x56, ScanCode: 0x2F, Up: false } &&
                  commit.Outputs[1] is { Kind: "key", VirtualKey: 0x56, ScanCode: 0x2F, Up: true } &&
                  commit.Outputs[2] is { Kind: "key", VirtualKey: 0xA2, ScanCode: 0x1D, Up: true },
                "Auto-capitalized V with Ctrl does not synthesize extra Shift");
        }

        // 4. Common shortcuts: Ctrl+A/C/X/Z/Y/S/F and Win+E/R/D/L
        {
            var engine = new KeyboardInputEngine();
            (RemoteModifier Mod, char Ch, int Vk, int Scan)[] chords =
            [
                (RemoteModifier.LeftCtrl, 'a', 0x41, 0x1E),
                (RemoteModifier.LeftCtrl, 'c', 0x43, 0x2E),
                (RemoteModifier.LeftCtrl, 'x', 0x58, 0x2D),
                (RemoteModifier.LeftCtrl, 'z', 0x5A, 0x2C),
                (RemoteModifier.LeftCtrl, 'y', 0x59, 0x15),
                (RemoteModifier.LeftCtrl, 's', 0x53, 0x1F),
                (RemoteModifier.LeftCtrl, 'f', 0x46, 0x21),
                (RemoteModifier.LeftWin, 'e', 0x45, 0x12),
                (RemoteModifier.LeftWin, 'r', 0x52, 0x13),
                (RemoteModifier.LeftWin, 'd', 0x44, 0x20),
                (RemoteModifier.LeftWin, 'l', 0x4C, 0x26),
            ];
            long t = 1000;
            foreach (var (mod, ch, vk, scan) in chords)
            {
                var m = engine.HandleExtendedModifierTap(mod, t, canSend: true);
                t += 600;
                var r = engine.HandleImeCommitText(ch.ToString(), t, canSend: true);
                t += 600;
                AssertAllValid(m.Outputs.Concat(r.Outputs), $"chord_{mod}_{ch}");
                Check(r.Outputs.Length == 3 &&
                      r.Outputs[0] is { Kind: "key", Up: false } && r.Outputs[0].VirtualKey == vk && r.Outputs[0].ScanCode == scan &&
                      r.Outputs[1] is { Kind: "key", Up: true } && r.Outputs[1].VirtualKey == vk &&
                      r.Outputs[2] is { Kind: "key", Up: true },
                    $"Shortcut {mod}+{ch} emits expected scancode chord and releases modifier");
            }
        }

        // 5. Multi-modifier combination: Ctrl+Shift+S
        {
            var engine = new KeyboardInputEngine();
            var m1 = engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 1000, canSend: true);
            var m2 = engine.HandleExtendedModifierTap(RemoteModifier.LeftShift, 1100, canSend: true);
            var s = engine.HandleImeCommitText("s", 1200, canSend: true);
            AssertAllValid(m1.Outputs.Concat(m2.Outputs).Concat(s.Outputs), "ctrl_shift_s");
            Check(s.Outputs.Length == 4 &&
                  s.Outputs[0] is { VirtualKey: 0x53, ScanCode: 0x1F, Up: false } &&
                  s.Outputs[1] is { VirtualKey: 0x53, ScanCode: 0x1F, Up: true } &&
                  s.Outputs[2] is { VirtualKey: 0xA0, ScanCode: 0x2A, Up: true } &&
                  s.Outputs[3] is { VirtualKey: 0xA2, ScanCode: 0x1D, Up: true },
                "Ctrl+Shift+S releases Shift then Ctrl in reverse activation order");
        }

        // 6. One-Shot vs Locked (double-tap within 500ms -> Locked; Alt+Tab+Tab; tap to unlock)
        {
            var engine = new KeyboardInputEngine();
            var tap1 = engine.HandleExtendedModifierTap(RemoteModifier.LeftAlt, 2000, canSend: true);
            Check(tap1.Outputs.Length == 1 && tap1.Outputs[0] is { VirtualKey: 0xA4, Up: false },
                "First Alt tap sends Alt Down");
            var tap2 = engine.HandleExtendedModifierTap(RemoteModifier.LeftAlt, 2250, canSend: true);
            Check(tap2.Outputs.Length == 0 && engine.Modifiers.GetUiState(RemoteModifier.LeftAlt) == ModifierLatchState.Locked,
                "Double-tap promotes Alt to Locked without duplicate KeyDown");

            var tab1 = engine.HandleExtendedKeyTap(0x09, 0x0F, false, canSend: true);
            var tab2 = engine.HandleExtendedKeyTap(0x09, 0x0F, false, canSend: true);
            Check(tab1.Outputs.Length == 2 && tab2.Outputs.Length == 2,
                "Locked Alt remains held across multiple Tab presses");
            Check(engine.Modifiers.GetUiState(RemoteModifier.LeftAlt) == ModifierLatchState.Locked,
                "Alt stays Locked after Tab taps");

            var unlock = engine.HandleExtendedModifierTap(RemoteModifier.LeftAlt, 3000, canSend: true);
            Check(unlock.Outputs.Length == 1 && unlock.Outputs[0] is { VirtualKey: 0xA4, Up: true } &&
                  engine.Modifiers.GetUiState(RemoteModifier.LeftAlt) == ModifierLatchState.Inactive,
                "Tapping Locked Alt releases Alt Up and returns to Inactive");

            // Slow second tap (>500ms) cancels OneShot instead of locking
            engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 4000, canSend: true);
            var slowCancel = engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 4700, canSend: true);
            Check(slowCancel.Outputs.Length == 1 && slowCancel.Outputs[0] is { VirtualKey: 0xA2, Up: true } &&
                  engine.Modifiers.GetUiState(RemoteModifier.LeftCtrl) == ModifierLatchState.Inactive,
                "Slow second tap cancels OneShot");

            // Long press locks and unlocks directly
            var lpLock = engine.HandleExtendedModifierLongPress(RemoteModifier.LeftCtrl, canSend: true);
            Check(lpLock.Outputs.Length == 1 && engine.Modifiers.GetUiState(RemoteModifier.LeftCtrl) == ModifierLatchState.Locked,
                "Long press locks Ctrl directly");
            var lpUnlock = engine.HandleExtendedModifierLongPress(RemoteModifier.LeftCtrl, canSend: true);
            Check(lpUnlock.Outputs.Length == 1 && lpUnlock.Outputs[0].Up &&
                  engine.Modifiers.GetUiState(RemoteModifier.LeftCtrl) == ModifierLatchState.Inactive,
                "Second long press unlocks Ctrl");
        }

        // 7. Chinese Pinyin, Japanese Hiragana/Kanji, and Emoji across all 3 modes
        foreach (var mode in new[] { KeyboardInputMode.Auto, KeyboardInputMode.ScancodePreferred, KeyboardInputMode.TextInput })
        {
            var engine = new KeyboardInputEngine { Mode = mode };

            // Chinese Pinyin
            Check(engine.HandleImeSetComposingText("nihao", 100, canSend: true).Outputs.Length == 0,
                $"[{mode}] Pinyin composing must not emit");
            var zh = engine.HandleImeCommitText("你好世界", 200, canSend: true);
            AssertAllValid(zh.Outputs, $"zh_{mode}");
            Check(zh.Outputs.Length == 1 && zh.Outputs[0] is { Kind: "text", Text: "你好世界" },
                $"[{mode}] Chinese candidate commits as Unicode");

            // Japanese
            Check(engine.HandleImeSetComposingText("こんにちは", 300, canSend: true).Outputs.Length == 0,
                $"[{mode}] Japanese composing must not emit");
            var ja = engine.HandleImeCommitText("今日は晴れです", 400, canSend: true);
            AssertAllValid(ja.Outputs, $"ja_{mode}");
            Check(ja.Outputs.Length == 1 && ja.Outputs[0] is { Kind: "text", Text: "今日は晴れです" },
                $"[{mode}] Japanese candidate commits as Unicode");

            // Emoji & surrogate pairs
            var emoji = engine.HandleImeCommitText("😀👍🎉", 500, canSend: true);
            AssertAllValid(emoji.Outputs, $"emoji_{mode}");
            Check(emoji.Outputs.Length == 1 && emoji.Outputs[0] is { Kind: "text", Text: "😀👍🎉" },
                $"[{mode}] Emoji commits as Unicode");
        }

        // 8. ScancodePreferred mode behavior & layout safety
        {
            var engine = new KeyboardInputEngine { Mode = KeyboardInputMode.ScancodePreferred };
            var singleLower = engine.HandleImeCommitText("a", 100, canSend: true);
            AssertAllValid(singleLower.Outputs, "scancode_a");
            Check(singleLower.Outputs.Length == 2 &&
                  singleLower.Outputs[0] is { Kind: "key", VirtualKey: 0x41, ScanCode: 0x1E, Up: false } &&
                  singleLower.Outputs[1] is { Kind: "key", VirtualKey: 0x41, ScanCode: 0x1E, Up: true },
                "ScancodePreferred sends single lowercase letter as scancode");

            var singleUpper = engine.HandleImeCommitText("A", 200, canSend: true);
            AssertAllValid(singleUpper.Outputs, "scancode_A");
            Check(singleUpper.Outputs.Length == 4 &&
                  singleUpper.Outputs[0] is { VirtualKey: 0xA0, Up: false } &&
                  singleUpper.Outputs[1] is { VirtualKey: 0x41, ScanCode: 0x1E, Up: false } &&
                  singleUpper.Outputs[2] is { VirtualKey: 0x41, ScanCode: 0x1E, Up: true } &&
                  singleUpper.Outputs[3] is { VirtualKey: 0xA0, Up: true },
                "ScancodePreferred wraps uppercase letter with Shift");

            var multiWord = engine.HandleImeCommitText("hello ", 300, canSend: true);
            Check(multiWord.Outputs.Length == 1 && multiWord.Outputs[0] is { Kind: "text", Text: "hello " },
                "ScancodePreferred does not blindly split multi-char commits into physical keys");

            var layoutSensitive = engine.HandleImeCommitText("/", 400, canSend: true);
            Check(layoutSensitive.Outputs.Length == 1 && layoutSensitive.Outputs[0] is { Kind: "text", Text: "/" },
                "ScancodePreferred falls back to Unicode for layout-sensitive punctuation when no shortcut modifier is active");

            // With Ctrl active, Ctrl+/ maps to scancode
            engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 500, canSend: true);
            var ctrlSlash = engine.HandleImeCommitText("/", 600, canSend: true);
            Check(ctrlSlash.Outputs.Length == 3 &&
                  ctrlSlash.Outputs[0] is { VirtualKey: 0xBF, ScanCode: 0x35, Up: false },
                "Ctrl+/ maps to scancode when shortcut modifier is active");
        }

        // 9. Unmappable text under shortcut modifier (Ctrl + Chinese/Emoji)
        {
            var engine = new KeyboardInputEngine();
            engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 100, canSend: true);
            var bad = engine.HandleImeCommitText("你好", 200, canSend: true);
            AssertAllValid(bad.Outputs, "unmappable_shortcut");
            Check(bad.UnmappableShortcutFeedback && bad.ModifiersChanged,
                "Unmappable text with Ctrl triggers feedback and releases OneShot Ctrl");
            Check(bad.Outputs.Length == 1 && bad.Outputs[0] is { Kind: "key", VirtualKey: 0xA2, Up: true },
                "Unmappable shortcut emits ONLY Ctrl release, never bogus keys or text");
        }

        // 10. Deduplication between SendKeyEvent and CommitText
        {
            var engine = new KeyboardInputEngine();
            engine.HandleExtendedModifierTap(RemoteModifier.LeftCtrl, 1000, canSend: true);
            var keyDown = engine.HandleImeKeyEvent(50 /* KEYCODE_V */, 0, 'v', 0, isDown: true, 1050, canSend: true);
            var keyUp = engine.HandleImeKeyEvent(50, 0, 'v', 0, isDown: false, 1060, canSend: true);
            var dupCommit = engine.HandleImeCommitText("v", 1070, canSend: true);
            Check(keyDown.Outputs.Length == 3 && keyUp.Outputs.Length == 0 && dupCommit.Outputs.Length == 0,
                "Duplicate CommitText following SendKeyEvent within dedup window is suppressed");
        }

        // 11. DeleteSurroundingText maps beforeLength -> Backspace and afterLength -> Forward Delete
        {
            var engine = new KeyboardInputEngine();
            var del = engine.HandleImeDeleteSurroundingText(beforeLength: 2, afterLength: 1, canSend: true);
            AssertAllValid(del.Outputs, "delete_surrounding");
            Check(del.Outputs.Length == 6 &&
                  del.Outputs[0] is { VirtualKey: 0x08, ScanCode: 0x0E, Extended: false, Up: false } &&
                  del.Outputs[4] is { VirtualKey: 0x2E, ScanCode: 0x53, Extended: true, Up: false },
                "DeleteSurroundingText sends Backspace for beforeLength and Forward Delete for afterLength");
        }

        // 12. External keyboard routing policy across all 3 modes
        {
            var auto = new KeyboardInputEngine { Mode = KeyboardInputMode.Auto };
            Check(!auto.ShouldPhysicalKeyRouteToLocalIme(29 /* A */, 0, editorHasFocus: false, imeComposing: false),
                "Auto mode sends physical keys directly when IME editor is closed");
            Check(auto.ShouldPhysicalKeyRouteToLocalIme(29, 0, editorHasFocus: true, imeComposing: false),
                "Auto mode allows local IME when on-screen editor is explicitly open");

            var scan = new KeyboardInputEngine { Mode = KeyboardInputMode.ScancodePreferred };
            Check(!scan.ShouldPhysicalKeyRouteToLocalIme(29, 0, editorHasFocus: true, imeComposing: true),
                "ScancodePreferred always bypasses local IME for physical keys");

            var text = new KeyboardInputEngine { Mode = KeyboardInputMode.TextInput };
            Check(text.ShouldPhysicalKeyEmitDirectUnicode(29, 'a', 0),
                "TextInput mode emits printable external keys directly as Unicode when editor is closed");
            Check(!text.ShouldPhysicalKeyEmitDirectUnicode(29, 'a', AndroidInputConstants.MetaCtrlOn),
                "TextInput mode still sends Ctrl+A as physical scancode");
            Check(!text.ShouldPhysicalKeyEmitDirectUnicode(AndroidInputConstants.KeycodeF1, 0, 0),
                "TextInput mode still sends F-keys as physical scancode");
        }

        // 13. Multi-owner coordination (physical Ctrl + UI Locked Ctrl) and ResetAll
        {
            var engine = new KeyboardInputEngine();
            var dev = InputOwner.FromDevice(7);
            var ctrlInput = ModifierStateManager.CreateKeyInput(RemoteModifier.LeftCtrl, up: false);

            var uiLock = engine.HandleExtendedModifierLongPress(RemoteModifier.LeftCtrl, canSend: true);
            Check(uiLock.Outputs.Length == 1, "UI lock sends Ctrl Down");
            Check(engine.Ownership.Press(dev, ctrlInput) is null,
                "Physical Ctrl press while UI Ctrl locked does not duplicate Ctrl Down");
            Check(engine.Ownership.Release(dev, ctrlInput) is null,
                "Physical Ctrl release while UI Ctrl locked keeps Ctrl held");

            var reset = engine.ResetAll(includeProtocolRelease: true);
            AssertAllValid(reset, "reset_all");
            Check(reset.Length == 2 &&
                  reset[0] is { Kind: "key", VirtualKey: 0xA2, Up: true } &&
                  reset[1] is { Kind: "release" },
                "ResetAll releases held keys and emits protocol release packet");
            Check(engine.Modifiers.ActiveModifierMask == 0 && engine.Ownership.ActiveInputCount == 0,
                "ResetAll leaves zero active modifiers and zero owned inputs");
        }

        // 14. Surrogate-safe chunking for long emoji strings (>512 chars)
        {
            string longEmoji = string.Concat(Enumerable.Repeat("😀", 300)); // 600 UTF-16 code units
            var chunks = KeyboardInputEngine.BuildUnicodeChunks(longEmoji);
            AssertAllValid(chunks, "surrogate_chunks");
            Check(chunks.Length == 2 && chunks[0].Text!.Length == 512 && chunks[1].Text!.Length == 88,
                "Surrogate pairs are never split across Unicode chunks");
        }

        // 15. Negotiated Host text-injection-policy-v1 vs legacy Host compatibility matrix
        {
            var modern = new KeyboardInputEngine { SupportsHostTextInjectionPolicy = true };

            modern.Mode = KeyboardInputMode.Auto;
            var autoRes = modern.HandleImeCommitText("Hello123", timestampMs: 1000, canSend: true);
            AssertAllValid(autoRes.Outputs, "modern_auto");
            Check(autoRes.Outputs is [{ Kind: "text", Text: "Hello123", TextMode: TextInjectionProtocol.ModeAuto }],
                "Modern Host Auto mode emits text with TextMode=auto");

            modern.Mode = KeyboardInputMode.ScancodePreferred;
            var scanSingle = modern.HandleImeCommitText("a", timestampMs: 1100, canSend: true);
            AssertAllValid(scanSingle.Outputs, "modern_scancode_single");
            Check(scanSingle.Outputs is [{ Kind: "text", Text: "a", TextMode: TextInjectionProtocol.ModeScancodePreferred }],
                "Modern Host ScancodePreferred emits text with TextMode=scancode-preferred instead of fixed US key");

            var scanMulti = modern.HandleImeCommitText("hello VM", timestampMs: 1200, canSend: true);
            AssertAllValid(scanMulti.Outputs, "modern_scancode_multi");
            Check(scanMulti.Outputs is [{ Kind: "text", Text: "hello VM", TextMode: TextInjectionProtocol.ModeScancodePreferred }],
                "Modern Host ScancodePreferred supports multi-char commits");

            // IME SendKeyEvent for printable char in ScancodePreferred routes through unified policy + dedup
            var imeKey = modern.HandleImeKeyEvent(29 /* A */, 0, 'a', 0, isDown: true, timestampMs: 1300, canSend: true);
            AssertAllValid(imeKey.Outputs, "modern_ime_key");
            Check(imeKey.Outputs is [{ Kind: "text", Text: "a", TextMode: TextInjectionProtocol.ModeScancodePreferred }],
                "Modern Host ScancodePreferred routes IME SendKeyEvent printable char via TextMode");
            var dupCommit = modern.HandleImeCommitText("a", timestampMs: 1320, canSend: true);
            Check(dupCommit.Outputs.Length == 0 && dupCommit.RouteKind == "ime_dedup",
                "Duplicate CommitText after modern IME SendKeyEvent is suppressed");

            // Special keys and shortcuts still emit key events on modern Host
            var enterKey = modern.HandleImeKeyEvent(AndroidInputConstants.KeycodeEnter, 0, '\n', 0, isDown: true, timestampMs: 1500, canSend: true);
            Check(enterKey.Outputs.Length == 2 && enterKey.Outputs.All(o => o.Kind == "key"),
                "Enter remains a physical key event on modern Host");

            modern.Mode = KeyboardInputMode.TextInput;
            var unicodeRes = modern.HandleImeCommitText("中文", timestampMs: 1600, canSend: true);
            AssertAllValid(unicodeRes.Outputs, "modern_unicode");
            Check(unicodeRes.Outputs is [{ Kind: "text", Text: "中文", TextMode: TextInjectionProtocol.ModeUnicode }],
                "Modern Host TextInput mode emits text with TextMode=unicode");

            // Legacy Host (SupportsHostTextInjectionPolicy == false) never emits TextMode
            var legacy = new KeyboardInputEngine { SupportsHostTextInjectionPolicy = false, Mode = KeyboardInputMode.Auto };
            var legacyAuto = legacy.HandleImeCommitText("hello", timestampMs: 1700, canSend: true);
            Check(legacyAuto.Outputs is [{ Kind: "text", Text: "hello", TextMode: null }],
                "Legacy Host Auto mode omits TextMode");
        }

        var notices = new RelaxDesk.Mobile.Media.TextInjectionNotices(7);
        bool Notice(long sequence, string status) => notices.Accept(sequence, 18, status, 1000 + sequence);
        Check(!Notice(7, TextInjectionProtocol.StatusPartial), "Previous activity binding ignored");
        Check(Notice(8, TextInjectionProtocol.StatusUnicodeFallback), "First fallback");
        Check(!Notice(9, TextInjectionProtocol.StatusUnicodeFallback), "Throttle duplicate fallback");
        Check(Notice(10, TextInjectionProtocol.StatusScancode), "Scancode clears warning");
        Check(Notice(11, TextInjectionProtocol.StatusUnicodeFallback), "Fallback after recovery");
        Check(!Notice(10, TextInjectionProtocol.StatusScancode), "Out-of-order recovery ignored");
        Check(Notice(12, TextInjectionProtocol.StatusPartial) && Notice(13, TextInjectionProtocol.StatusPartial),
            "Independent failures are never throttled");
        Check(!Notice(13, TextInjectionProtocol.StatusPartial) && !Notice(19, TextInjectionProtocol.StatusRejected),
            "Duplicate or unsent sequence ignored");
        Check(!Notice(14, TextInjectionProtocol.StatusUnknown) && notices.ResultUnknown,
            "Unconfirmed worker input is passive even on first receipt");
        Check(!notices.Accept(15, 18, TextInjectionProtocol.StatusUnknown, 15000) && notices.ResultUnknown,
            "Typing after the old cooldown cannot cause an unknown toast");
        Check(!Notice(14, TextInjectionProtocol.StatusUnicode) && notices.ResultUnknown,
            "Passive receipts still advance the sequence");
        Check(Notice(16, TextInjectionProtocol.StatusRejected) && !notices.ResultUnknown &&
            Notice(17, TextInjectionProtocol.StatusRejected), "Explicit rejections are never hidden");
        Check(!Notice(18, TextInjectionProtocol.StatusUnknown) && notices.ResultUnknown &&
            notices.Accept(19, 19, TextInjectionProtocol.StatusUnicode, 16000) && !notices.ResultUnknown,
            "Confirmed submission clears the passive note");
        Check(!new RelaxDesk.Mobile.Media.TextInjectionNotices(19).ResultUnknown,
            "An old binding cannot leak its result");

        return checks;
    }
}
