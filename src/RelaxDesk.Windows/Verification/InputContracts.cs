using System.Runtime.InteropServices;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Input;

namespace RelaxDesk.Windows.Verification;

public static class InputContracts
{
    public static WindowsInputSession CreateLoopbackSession() => new(
        batch => checked((uint)batch.Length), () => { },
        () => new(new(0, 0, 1920, 1080), new(0, 0, 1920, 1080)));

    public static void Run()
    {
        int count=0;
        void Check(bool value){if(!value)throw new IOException($"Native input contract {count+1} failed");count++;}
        using (var inputThread = new InputDesktopThread())
        {
            int firstThread = 0, secondThread = 0;
            inputThread.Invoke(() => { firstThread = Environment.CurrentManagedThreadId; Check(!Thread.CurrentThread.IsThreadPoolThread); });
            inputThread.Invoke(() => secondThread = Environment.CurrentManagedThreadId);
            Check(firstThread == secondThread && firstThread != Environment.CurrentManagedThreadId);
            try { inputThread.Invoke(() => throw new IOException("input-thread-marker")); throw new InvalidOperationException("Input thread swallowed failure"); }
            catch (IOException error) { Check(error.Message == "input-thread-marker"); }
            inputThread.Invoke(() => secondThread = Environment.CurrentManagedThreadId);
            Check(firstThread == secondThread);
        }
        var geometry=new InputGeometry(new(0,0,1920,1080),new(-1920,-200,3840,1280));
        NativeInput[] Plan(RemoteInput value)=>WindowsInputPlan.Build(value,geometry);
        Check(Marshal.SizeOf<NativeInput>()==(IntPtr.Size==8?40:28));
        Check(Marshal.OffsetOf<NativeInput>(nameof(NativeInput.Value)).ToInt32()==(IntPtr.Size==8?8:4));
        var control=Plan(new("key",VirtualKey:0xA3,ScanCode:29,Extended:true))[0];Check(control.Value.Keyboard is{Key:0,Scan:29,Flags:9});
        var up=WindowsInputPlan.Release(control);Check(up.Value.Keyboard.Flags==11);Check(WindowsInputPlan.Identity(control)==WindowsInputPlan.Identity(up));
        Check(Plan(new("key",VirtualKey:0x13))[0].Value.Keyboard is{Key:0x13,Scan:0,Flags:0});
        Check(Plan(new("key",VirtualKey:65,ScanCode:30,RepeatCount:32)).Length==32);
        var text=Plan(new("text",Text:"中😀"));Check(text.Length==6);Check(text.All(i=>i.Value.Keyboard.Key==0));Check(text.Select(i=>i.Value.Keyboard.Flags).SequenceEqual(new uint[]{4,6,4,6,4,6}));
        foreach(int button in Enumerable.Range(1,5))
        {
            var down=Plan(new("button",Button:button))[0];var release=Plan(new("button",Button:button,Up:true))[0];
            Check(!WindowsInputPlan.IsUp(down)&&WindowsInputPlan.IsUp(release));Check(WindowsInputPlan.Identity(down)==WindowsInputPlan.Identity(release));Check(WindowsInputPlan.Release(down).Value.Mouse.Flags==release.Value.Mouse.Flags);
            Check(down.Value.Mouse.Data==(button>=4?(uint)(button-3):0));
        }
        var wheel=Plan(new("wheel",WheelX:-17,WheelY:23));Check(wheel.Length==2);Check(wheel[0].Value.Mouse is{Flags:0x800,Data:23});Check(wheel[1].Value.Mouse.Flags==0x1000&&unchecked((int)wheel[1].Value.Mouse.Data)==-17);
        var move=Plan(new("move"))[0];Check(move.Value.Mouse is{Flags:0xC001,X:32776,Y:10265});
        var edge=Plan(new("move",X:65535,Y:65535))[0];Check(edge.Value.Mouse.X==65527&&edge.Value.Mouse.Y==65510);
        var sends=new List<NativeInput[]>();int accepted=1;int ensures=0;
        using(var session=new WindowsInputSession(batch=>{sends.Add(batch);return (uint)Math.Min(accepted,batch.Length);},()=>ensures++,()=>geometry))
        {
            try{session.Inject(new("text",Text:"a"));throw new IOException("Partial input accepted");}catch(IOException){Check(session.HeldCount==1);}
            Check(sends[0].Length==2);session.ReleaseAll();Check(session.HeldCount==0);Check(sends[1][0].Value.Keyboard is{Scan:97,Flags:6});
            accepted=32;session.Inject(new("key",VirtualKey:0xA3,ScanCode:29,Extended:true,RepeatCount:32));Check(session.HeldCount==1);
            session.Inject(new("button",Button:5));Check(session.HeldCount==2);session.Inject(new("release"));Check(session.HeldCount==0);Check(sends[^1].Length==2);
            Check(WindowsInputPlan.IsUp(sends[^1][0])&&WindowsInputPlan.IsUp(sends[^1][1]));Check(ensures>=5);
            accepted=0;try{session.Inject(new("key",VirtualKey:65));throw new InvalidOperationException("Zero accepted");}catch(IOException){Check(session.HeldCount==0);}
        }
        sends.Clear();
        var acceptedCounts = new Queue<uint>(new uint[] { 1, 1, 1, 0, 0, 1, 1 });
        using (var ordinary = new WindowsInputSession(batch =>
        {
            sends.Add(batch);
            return acceptedCounts.TryDequeue(out uint limit) ? limit : (uint)batch.Length;
        }, () => { }, () => geometry))
        {
            Check(!ordinary.TryInjectOrdinary(new("text", Text: "a")) && ordinary.HeldCount == 0);
            Check(sends.Count == 2 && WindowsInputPlan.IsUp(sends[1][0]));
            Check(!ordinary.TryInjectOrdinary(new("text", Text: "b")) && ordinary.HeldCount == 1);
            Check(!ordinary.TryInjectOrdinary(new("key", VirtualKey: 66)) && sends.Count == 5 && WindowsInputPlan.IsUp(sends[4][0]));
            Check(ordinary.TryInjectOrdinary(new("key", VirtualKey: 67)) && ordinary.HeldCount == 1);
            Check(sends.Count == 7 && WindowsInputPlan.IsUp(sends[5][0]) && sends[6][0].Value.Keyboard.Key == 67);
        }
        // A failed key release must not suppress all later pointer motion.
        var recoverySends = new List<NativeInput[]>();
        var recoveryResults = new Queue<uint>(new uint[] { 1, 0, 0, 0, 1, 1, 1 });
        using (var recovery = new WindowsInputSession(batch =>
        {
            recoverySends.Add(batch);
            return recoveryResults.TryDequeue(out var result) ? result : (uint)batch.Length;
        }, () => { }, () => geometry))
        {
            Check(recovery.TryInjectOrdinary(new("key", VirtualKey: 65)));
            Check(!recovery.TryInjectOrdinary(new("key", VirtualKey: 65, Up: true)));
            Check(recovery.TryInjectOrdinary(new("move", X: 1000, Y: 1000)));
            Check(recovery.HeldCount == 1 && recoverySends[^1][0].Type == 0);
            Check(recovery.TryInjectOrdinary(new("button", Button: 1)));
            Check(WindowsInputPlan.IsUp(recoverySends[^2][0]) && recoverySends[^1][0].Type == 0);
        }
        bool permitted=false;using(var session=new WindowsInputSession(_=>throw new InvalidOperationException("Desktop guard bypassed"),()=>{if(!permitted)throw new IOException("Desktop unavailable");},()=>geometry))
        {try{session.Inject(new("key",VirtualKey:65));throw new InvalidOperationException("Guard bypassed");}catch(IOException){Check(session.HeldCount==0);}}
        var retryBatches=new List<NativeInput[]>();permitted=true;
        using(var interrupted=new WindowsInputSession(batch=>{retryBatches.Add(batch);return (uint)batch.Length;},()=>{if(!permitted)throw new IOException("Desktop unavailable");},()=>geometry,true))
        {
            interrupted.Inject(new("key",VirtualKey:0xA3,ScanCode:29,Extended:true));permitted=false;
            try{interrupted.ReleaseAll();throw new InvalidOperationException("Guard bypassed during release");}catch(IOException){Check(interrupted.HeldCount==1);}
        }
        Check(retryBatches.Count==1);permitted=true;
        using(var next=new WindowsInputSession(batch=>{retryBatches.Add(batch);return (uint)batch.Length;},()=>{},()=>geometry,true))
        {
            next.Inject(new("key",VirtualKey:66));Check(retryBatches.Count==3);
            Check(retryBatches[1] is[{Type:1}]&&retryBatches[1][0].Value.Keyboard is{Scan:29,Flags:11});
            Check(retryBatches[2][0].Value.Keyboard is{Key:66,Flags:0});Check(next.HeldCount==1);
        }
        Check(retryBatches.Count==4&&WindowsInputPlan.IsUp(retryBatches[^1][0]));
        count += RunTextInjectionPlannerContracts(geometry);
        Console.WriteLine($"PASS {count} native input ABI/plan/partial-send/cleanup/text-planner contracts; non-injecting delegates, no foreground/UIPI/IME acceptance");
    }

    private sealed class MockKeyboardLayoutMapper : IKeyboardLayoutMapper
    {
        public const nint EnUs = 0x04090409;
        public const nint DeDe = 0x04070407;
        public const nint FrFr = 0x040C040C;
        public const nint JaJp = 0x04110411;

        private readonly Dictionary<(nint Hkl, char Ch), (int Vk, int ShiftState, uint Vsc, bool Dead)> _map = new();
        private readonly Dictionary<(nint Hkl, uint Vk, bool Shift, bool Caps), (int Count, char Ch)> _reverse = new();

        public MockKeyboardLayoutMapper()
        {
            // en-US basics
            AddLetter(EnUs, 'a', 'A', 0x41, 0x1E);
            AddLetter(EnUs, 'b', 'B', 0x42, 0x30);
            AddLetter(EnUs, 'y', 'Y', 0x59, 0x15);
            AddLetter(EnUs, 'z', 'Z', 0x5A, 0x2C);
            AddUnshifted(EnUs, '1', 0x31, 0x02, capsAffected: false);
            AddShifted(EnUs, '!', 0x31, 0x02, capsAffected: false);
            AddUnshifted(EnUs, ' ', 0x20, 0x39, capsAffected: false);

            // de-DE (QWERTZ: Y and Z swapped, dead key '^', AltGr '@')
            AddLetter(DeDe, 'a', 'A', 0x41, 0x1E);
            AddLetter(DeDe, 'y', 'Y', 0x59, 0x2C);
            AddLetter(DeDe, 'z', 'Z', 0x5A, 0x15);
            _map[(DeDe, '@')] = (0x51, 0x06, 0x10, false); // Ctrl+Alt (AltGr)
            _map[(DeDe, '^')] = (0xDC, 0x00, 0x29, true);  // Dead key
            _reverse[(DeDe, 0xDC, false, false)] = (-1, '^');
            _reverse[(DeDe, 0xDC, false, true)] = (-1, '^');

            // fr-FR (AZERTY: A on 0x10, Q on 0x1E, '1' requires Shift on 0x02)
            AddLetter(FrFr, 'a', 'A', 0x41, 0x10);
            AddLetter(FrFr, 'q', 'Q', 0x51, 0x1E);
            AddShifted(FrFr, '1', 0x31, 0x02, capsAffected: true); // CapsLock affects number row in AZERTY

            // ja-JP (JIS subset: '@' unshifted on 0x1A)
            AddLetter(JaJp, 'a', 'A', 0x41, 0x1E);
            AddUnshifted(JaJp, '@', 0xC0, 0x1A, capsAffected: false);
        }

        private void AddLetter(nint hkl, char lower, char upper, int vk, uint vsc)
        {
            _map[(hkl, lower)] = (vk, 0x00, vsc, false);
            _map[(hkl, upper)] = (vk, 0x01, vsc, false);
            _reverse[(hkl, (uint)vk, false, false)] = (1, lower);
            _reverse[(hkl, (uint)vk, true, false)] = (1, upper);
            _reverse[(hkl, (uint)vk, false, true)] = (1, upper);
            _reverse[(hkl, (uint)vk, true, true)] = (1, lower);
        }

        private void AddUnshifted(nint hkl, char ch, int vk, uint vsc, bool capsAffected)
        {
            _map[(hkl, ch)] = (vk, 0x00, vsc, false);
            _reverse[(hkl, (uint)vk, false, false)] = (1, ch);
            _reverse[(hkl, (uint)vk, false, true)] = capsAffected ? (1, char.ToUpperInvariant(ch)) : (1, ch);
        }

        private void AddShifted(nint hkl, char ch, int vk, uint vsc, bool capsAffected)
        {
            _map[(hkl, ch)] = (vk, 0x01, vsc, false);
            _reverse[(hkl, (uint)vk, true, false)] = (1, ch);
            _reverse[(hkl, (uint)vk, true, true)] = capsAffected ? (1, '&') : (1, ch);
        }

        public short VkKeyScanEx(char ch, nint hkl) =>
            _map.TryGetValue((hkl, ch), out var entry)
                ? unchecked((short)((entry.ShiftState << 8) | (entry.Vk & 0xFF)))
                : (short)-1;

        public uint MapVirtualKeyEx(uint code, uint mapType, nint hkl)
        {
            foreach (var pair in _map)
            {
                if (pair.Key.Hkl == hkl && pair.Value.Vk == (int)code)
                    return pair.Value.Vsc;
            }
            return 0;
        }

        public int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState, Span<char> buffer, uint flags, nint hkl)
        {
            bool shift = (keyState[0x10] & 0x80) != 0 || (keyState[0xA0] & 0x80) != 0;
            bool caps = (keyState[0x14] & 0x01) != 0;
            if (!_reverse.TryGetValue((hkl, virtualKey, shift, caps), out var result)) return 0;
            if (result.Count == 1 && buffer.Length > 0) buffer[0] = result.Ch;
            return result.Count;
        }
    }

    private sealed class SequenceForegroundProvider(params ForegroundWindowSnapshot[] snapshots) : IForegroundContextProvider
    {
        private int _index;
        public ForegroundWindowSnapshot Capture()
        {
            int current = Math.Min(_index, snapshots.Length - 1);
            if (_index < snapshots.Length - 1) _index++;
            return snapshots[current];
        }
    }

    private static ForegroundWindowSnapshot MakeSnapshot(
        string processName = "vmware.exe",
        string windowClass = "MKSEmbedded",
        string rootClass = "VMUIFrame",
        nint hkl = MockKeyboardLayoutMapper.EnUs,
        nint hwnd = 100,
        nint owner = 0,
        string desktop = "Default",
        bool secure = false,
        bool capsOn = false,
        bool capsReliable = true,
        bool localMod = false) =>
        new(hwnd, hwnd, owner, 42, 1234, processName, windowClass, rootClass, hkl, desktop, 1, secure, capsOn, capsReliable, localMod);

    private static int RunTextInjectionPlannerContracts(InputGeometry geometry)
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new IOException($"Text planner contract {count + 1} failed: {message}"); count++; }

        var mapper = new MockKeyboardLayoutMapper();
        var classifier = TextTargetClassifier.Default;
        var defaultOpts = new TextInjectionOptions(AutoClassificationEnabled: true, AllowNestedRdpAuto: true, MaxBatchEvents: 128);

        string? Result(TextInjectionOutcome? outcome, bool modern = true) =>
            TextInjectionOutcome.Status(outcome, TextInjectionProtocol.ModeAuto, modern);
        Check(Result(null) == TextInjectionProtocol.StatusUnknown && Result(null, false) == null,
            "elevated/service forwarding has no OS receipt");
        var unavailable = new TextInjectionOutcome(TextInjectionRoute.Unavailable, "send_rejected", TextTargetCategory.Unknown);
        Check(Result(unavailable) == TextInjectionProtocol.StatusRejected, "zero native events");
        Check(Result(unavailable with { PartialOrAborted = true }) == TextInjectionProtocol.StatusPartial,
            "partial native submission");
        Check(Result(unavailable, false) == TextInjectionProtocol.StatusUnavailable, "legacy viewer status");
        Check(Result(unavailable with { Route = TextInjectionRoute.Scancode }) == TextInjectionProtocol.StatusScancode,
            "scan recovery");
        Check(Result(unavailable with { Route = TextInjectionRoute.Unicode }) == TextInjectionProtocol.StatusUnicode,
            "ordinary Unicode submission");

        // 1. Classifier rules: verified consoles vs ordinary windows, dialogs, owned popups, secure desktop
        Check(classifier.Classify(MakeSnapshot("vmware.exe", "MKSEmbedded")).Category == TextTargetCategory.VerifiedVmConsole, "VMware console");
        Check(classifier.Classify(MakeSnapshot("vmplayer.exe", "MKSEmbedded")).Category == TextTargetCategory.VerifiedVmConsole, "VMware Player console");
        Check(classifier.Classify(MakeSnapshot("vmware.exe", "#32770")).Category == TextTargetCategory.Ordinary, "VMware dialog not classified");
        Check(classifier.Classify(MakeSnapshot("vmware.exe", "MKSEmbedded", owner: 99)).Category == TextTargetCategory.Ordinary, "Owned popup not classified");
        foreach (string focus in new[] { "Qt6QWindowIcon", "QWidget", "QToolBar", "Edit", "#32770" })
        {
            var qt = MakeSnapshot("VirtualBoxVM.exe", focus, "Qt6QWindowIcon");
            Check(classifier.Classify(qt).Category != TextTargetCategory.VerifiedVmConsole, "unverified Qt child");
            Check(TextInjectionPlanner.Plan("1", TextInjectionProtocol.ModeScancodePreferred, qt, false,
                mapper, classifier, defaultOpts).Route == TextInjectionRoute.Scancode, "manual VirtualBox scan");
        }
        Check(classifier.Classify(MakeSnapshot("vmconnect.exe", "IHWindowClass")).Category == TextTargetCategory.VerifiedVmConsole, "Hyper-V VMConnect");
        Check(classifier.Classify(MakeSnapshot("mstsc.exe", "IHWindowClass")).Category == TextTargetCategory.VerifiedVmConsole, "Nested mstsc");
        Check(classifier.Classify(MakeSnapshot("mstsc.exe", "IHWindowClass"), allowNestedRdp: false).Category == TextTargetCategory.Ordinary, "Nested mstsc opt-out");
        Check(classifier.Classify(MakeSnapshot("notepad.exe", "Edit")).Category == TextTargetCategory.Ordinary, "Ordinary Notepad");
        Check(classifier.Classify(MakeSnapshot("vmware.exe", "MKSEmbedded", desktop: "Winlogon", secure: true)).Category == TextTargetCategory.SecureDesktop, "Secure desktop");

        // 2. en-US planning: "aA" -> a down, a up, LShift down, a down, a up, LShift up
        var vmUs = MakeSnapshot();
        var planUs = TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeAuto, vmUs, false, mapper, classifier, defaultOpts);
        Check(planUs.Route == TextInjectionRoute.Scancode && planUs.Events.Length == 6, "en-US aA scancode plan");
        Check(planUs.Events[0].Value.Keyboard is { Key: 0, Scan: 0x1E, Flags: 8 }, "a down");
        Check(planUs.Events[1].Value.Keyboard is { Key: 0, Scan: 0x1E, Flags: 10 }, "a up");
        Check(planUs.Events[2].Value.Keyboard is { Key: 0, Scan: 0x2A, Flags: 8 }, "LShift down");
        Check(planUs.Events[3].Value.Keyboard is { Key: 0, Scan: 0x1E, Flags: 8 }, "A down");
        Check(planUs.Events[4].Value.Keyboard is { Key: 0, Scan: 0x1E, Flags: 10 }, "A up");
        Check(planUs.Events[5].Value.Keyboard is { Key: 0, Scan: 0x2A, Flags: 10 }, "LShift up");

        // 3. Auto on ordinary Notepad -> Unicode; ScancodePreferred on Notepad -> Scancode; Unicode on VMware -> Unicode
        var notepad = MakeSnapshot("notepad.exe", "Edit");
        Check(TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeAuto, notepad, false, mapper, classifier, defaultOpts).Route == TextInjectionRoute.Unicode, "Auto on Notepad stays Unicode");
        Check(TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeScancodePreferred, notepad, false, mapper, classifier, defaultOpts).Route == TextInjectionRoute.Scancode, "ScancodePreferred forces scancode");
        Check(TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeUnicode, vmUs, false, mapper, classifier, defaultOpts).Route == TextInjectionRoute.Unicode, "Forced Unicode stays Unicode on VM");
        Check(TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeAuto, vmUs, false, mapper, classifier, defaultOpts with { AutoClassificationEnabled = false }).Route == TextInjectionRoute.Unicode, "Auto disabled kill-switch");

        // 4. Multi-layout: de-DE (Y/Z swap, AltGr rejected, dead key rejected), fr-FR (AZERTY), ja-JP (JIS '@')
        var vmDe = MakeSnapshot(hkl: MockKeyboardLayoutMapper.DeDe);
        var planDe = TextInjectionPlanner.Plan("yz", TextInjectionProtocol.ModeAuto, vmDe, false, mapper, classifier, defaultOpts);
        Check(planDe.Route == TextInjectionRoute.Scancode && planDe.Events[0].Value.Keyboard.Scan == 0x2C && planDe.Events[2].Value.Keyboard.Scan == 0x15, "de-DE Y/Z swap");
        var planAltGr = TextInjectionPlanner.Plan("@", TextInjectionProtocol.ModeAuto, vmDe, false, mapper, classifier, defaultOpts);
        Check(planAltGr.Route == TextInjectionRoute.Unicode && planAltGr.ReasonCode == "altgr_unsupported", "de-DE AltGr rejected in stage 1");
        var planDead = TextInjectionPlanner.Plan("^", TextInjectionProtocol.ModeAuto, vmDe, false, mapper, classifier, defaultOpts);
        Check(planDead.Route == TextInjectionRoute.Unicode && planDead.ReasonCode == "dead_key", "de-DE dead key rejected");

        var vmFr = MakeSnapshot(hkl: MockKeyboardLayoutMapper.FrFr);
        var planFr = TextInjectionPlanner.Plan("aq1", TextInjectionProtocol.ModeAuto, vmFr, false, mapper, classifier, defaultOpts);
        Check(planFr.Route == TextInjectionRoute.Scancode && planFr.Events[0].Value.Keyboard.Scan == 0x10 && planFr.Events[2].Value.Keyboard.Scan == 0x1E && planFr.Events[4].Value.Keyboard.Scan == 0x2A, "fr-FR AZERTY mapping");

        var vmJa = MakeSnapshot(hkl: MockKeyboardLayoutMapper.JaJp);
        var planJa = TextInjectionPlanner.Plan("@a", TextInjectionProtocol.ModeAuto, vmJa, false, mapper, classifier, defaultOpts);
        Check(planJa.Route == TextInjectionRoute.Scancode && planJa.Events[0].Value.Keyboard.Scan == 0x1A && planJa.Events[2].Value.Keyboard.Scan == 0x1E, "ja-JP JIS @ mapping");

        // 5. CapsLock inversion & unreliable CapsLock handling
        var vmCapsOn = MakeSnapshot(capsOn: true, capsReliable: true);
        var planCaps = TextInjectionPlanner.Plan("aA", TextInjectionProtocol.ModeAuto, vmCapsOn, false, mapper, classifier, defaultOpts);
        Check(planCaps.Route == TextInjectionRoute.Scancode && planCaps.Events.Length == 6 &&
              planCaps.Events[0].Value.Keyboard.Scan == 0x2A && planCaps.Events[4].Value.Keyboard.Scan == 0x1E, "CapsLock ON flips Shift for aA");

        var vmCapsUnreliable = MakeSnapshot(capsOn: false, capsReliable: false);
        var planUnreliableLetter = TextInjectionPlanner.Plan("a", TextInjectionProtocol.ModeAuto, vmCapsUnreliable, false, mapper, classifier, defaultOpts);
        Check(planUnreliableLetter.Route == TextInjectionRoute.Unicode && planUnreliableLetter.ReasonCode == "capslock_unreliable", "Unreliable CapsLock rejects letters");
        var planUnreliableDigit = TextInjectionPlanner.Plan("1!", TextInjectionProtocol.ModeAuto, vmCapsUnreliable, false, mapper, classifier, defaultOpts);
        Check(planUnreliableDigit.Route == TextInjectionRoute.Scancode, "Unreliable CapsLock still maps invariant digits/symbols on en-US");

        Check(TextInjectionPlanner.Plan("1", TextInjectionProtocol.ModeAuto, vmFr with { CapsLockReliable = false },
            false, mapper, classifier, defaultOpts).Route == TextInjectionRoute.Unicode, "unstable AZERTY number row");
        Check(TextInjectionPlanner.Plan("1", TextInjectionProtocol.ModeAuto, vmCapsOn,
            false, mapper, classifier, defaultOpts).Route == TextInjectionRoute.Scancode, "stable en-US digit with CapsLock");

        // 6. Unmappable/mixed text & control chars fall back cleanly as whole-message Unicode (no mixing)
        var planMixed = TextInjectionPlanner.Plan("ab中文", TextInjectionProtocol.ModeScancodePreferred, vmUs, false, mapper, classifier, defaultOpts);
        Check(planMixed.Route == TextInjectionRoute.Unicode && planMixed.Events.All(e => e.Value.Keyboard.Flags is 4 or 6), "Mixed ASCII+CJK falls back wholly to Unicode");
        var planCtrl = TextInjectionPlanner.Plan("a\nb", TextInjectionProtocol.ModeScancodePreferred, vmUs, false, mapper, classifier, defaultOpts);
        Check(planCtrl.Route == TextInjectionRoute.Unicode && planCtrl.ReasonCode == "control_char", "Control char falls back to Unicode");
        var planEmoji = TextInjectionPlanner.Plan("a😀", TextInjectionProtocol.ModeScancodePreferred, vmUs, false, mapper, classifier, defaultOpts);
        Check(planEmoji.Route == TextInjectionRoute.Unicode && planEmoji.ReasonCode == "non_bmp_char", "Emoji falls back to Unicode");

        // 7. Active modifier conflict (remote held or local active) -> Unicode fallback, never releases held keys
        var planLocalMod = TextInjectionPlanner.Plan("a", TextInjectionProtocol.ModeScancodePreferred, MakeSnapshot(localMod: true), false, mapper, classifier, defaultOpts);
        Check(planLocalMod.Route == TextInjectionRoute.Unicode && planLocalMod.ReasonCode == "active_modifier_conflict", "Local active modifier falls back");

        var sentBatches = new List<NativeInput[]>();
        using (var heldSession = new WindowsInputSession(
            batch => { sentBatches.Add(batch); return (uint)batch.Length; },
            () => { }, () => geometry, production: false,
            foreground: new SequenceForegroundProvider(vmUs), layoutMapper: mapper, classifier: classifier, textOptions: defaultOpts))
        {
            heldSession.Inject(new RemoteInput("key", VirtualKey: 0xA2, ScanCode: 0x1D));
            Check(heldSession.HeldCount == 1, "Remote Ctrl held");
            heldSession.Inject(new RemoteInput("text", Text: "a", TextMode: TextInjectionProtocol.ModeScancodePreferred));
            Check(heldSession.HeldCount == 1, "Held remote Ctrl untouched after text fallback");
            Check(heldSession.LastTextInjectionOutcome is { Route: TextInjectionRoute.Unicode, ReasonCode: "active_modifier_conflict" }, "Remote held key triggers Unicode fallback");
        }

        // 8. Focus change BEFORE first batch -> aborts without sending anything
        sentBatches.Clear();
        var otherWindow = MakeSnapshot("notepad.exe", "Edit", hwnd: 200);
        using (var focusBeforeSession = new WindowsInputSession(
            batch => { sentBatches.Add(batch); return (uint)batch.Length; },
            () => { }, () => geometry, production: false,
            foreground: new SequenceForegroundProvider(vmUs, otherWindow), layoutMapper: mapper, classifier: classifier, textOptions: defaultOpts))
        {
            focusBeforeSession.Inject(new RemoteInput("text", Text: "ab", TextMode: TextInjectionProtocol.ModeAuto));
            Check(sentBatches.Count == 0, "Focus change before first batch sends zero native events");
            Check(focusBeforeSession.LastTextInjectionOutcome is { Route: TextInjectionRoute.Unavailable, ReasonCode: "focus_changed", PartialOrAborted: false }, "Reports focus_changed");
        }

        // 9. Focus change BETWEEN batches -> stops at boundary, does not continue or fallback
        sentBatches.Clear();
        var smallBatchOpts = defaultOpts with { MaxBatchEvents = 4 };
        using (var focusMidSession = new WindowsInputSession(
            batch => { sentBatches.Add(batch); return (uint)batch.Length; },
            () => { }, () => geometry, production: false,
            foreground: new SequenceForegroundProvider(vmUs, vmUs, otherWindow), layoutMapper: mapper, classifier: classifier, textOptions: smallBatchOpts))
        {
            focusMidSession.Inject(new RemoteInput("text", Text: "abab", TextMode: TextInjectionProtocol.ModeAuto));
            Check(sentBatches.Count == 1 && sentBatches[0].Length == 4, "Only first batch sent before mid-flight focus change");
            Check(focusMidSession.LastTextInjectionOutcome is { Route: TextInjectionRoute.Unavailable, ReasonCode: "focus_changed_partial", PartialOrAborted: true }, "Reports focus_changed_partial");
        }

        var failures = new List<string>();
        void CheckGuard(string label, string? mode, string text, ForegroundWindowSnapshot[] targets, int expected)
        {
            sentBatches.Clear();
            using var guarded = new WindowsInputSession(
                batch => { sentBatches.Add(batch); return (uint)batch.Length; }, () => { }, () => geometry,
                foreground: new SequenceForegroundProvider(targets), layoutMapper: mapper, textOptions: smallBatchOpts);
            guarded.Inject(new("text", Text: text, TextMode: mode));
            if (sentBatches.Count != expected || guarded.HeldCount != 0 ||
                guarded.LastTextInjectionOutcome is not { Route: TextInjectionRoute.Unavailable } outcome ||
                outcome.PartialOrAborted != (expected > 0)) failures.Add(label);
            count++;
        }
        CheckGuard("legacy Unicode", null, "test", [vmUs, otherWindow], 0);
        foreach (var mode in new[] { TextInjectionProtocol.ModeAuto, TextInjectionProtocol.ModeUnicode })
            CheckGuard(mode, mode, new string('a', 1000) + "😀", [vmUs, otherWindow], 0);
        foreach (var missing in new[] { vmUs with { Hwnd = 0 }, vmUs with { RootHwnd = 0 },
            vmUs with { ThreadId = 0 }, vmUs with { ProcessId = 0 }, vmUs with { KeyboardLayout = 0 },
            vmUs with { DesktopEpoch = 0 }, vmUs with { InputDesktop = "" } })
            CheckGuard("unverified", TextInjectionProtocol.ModeUnicode, "a", [missing], 0);
        foreach (int key in new[] { 0xA2, 0xA0, 0xA5, 0x5B, 0x5C })
        {
            bool down = Win32ForegroundContextProvider.HasAnyLocalModifierDown(
                vk => vk == key ? short.MinValue : (short)0);
            CheckGuard($"modifier {key}", TextInjectionProtocol.ModeAuto, "abab",
                [vmUs, vmUs, vmUs with { HasLocalActiveModifier = down }], 1);
        }
        long initialEpoch = InputDesktopEpoch.Current;
        if (initialEpoch > 0)
        {
            InputDesktopEpoch.Switched();
            InputDesktopEpoch.Switched();
            long returned = InputDesktopEpoch.Current;
            Check(returned >= initialEpoch + 2, "desktop callback advances production epoch");
            var originalDesktop = vmUs with { DesktopEpoch = initialEpoch };
            CheckGuard("desktop round trip", TextInjectionProtocol.ModeAuto, "abab",
                [originalDesktop, originalDesktop, vmUs with { DesktopEpoch = returned }], 1);
        }
        else Console.WriteLine("SKIP WinEvent callback check (no desktop hook). Text injection fails closed.");
        foreach (var changed in new[] { vmUs with { HasLocalActiveModifier = true }, vmUs with { CapsLockOn = true },
            vmCapsUnreliable, vmUs with { DesktopEpoch = 3 }, vmDe, vmUs with { RootHwnd = 5 } })
            CheckGuard("batch guard", TextInjectionProtocol.ModeAuto, "abab", [vmUs, vmUs, changed], 1);
        if (failures.Count > 0) throw new IOException("Text guard failures: " + string.Join(", ", failures));

        // 10. Partial SendInput failure during synthetic Shift cleans up only synthetic held keys
        sentBatches.Clear();
        var partialResults = new Queue<uint>([2, 2]); // accepts LShift down + A down, then releases both
        using (var partialSession = new WindowsInputSession(
            batch => { sentBatches.Add(batch); return partialResults.TryDequeue(out uint r) ? r : (uint)batch.Length; },
            () => { }, () => geometry, production: false,
            foreground: new SequenceForegroundProvider(vmUs), layoutMapper: mapper, classifier: classifier, textOptions: defaultOpts))
        {
            Check(!partialSession.TryInjectOrdinary(new RemoteInput("text", Text: "A", TextMode: TextInjectionProtocol.ModeAuto)), "Partial scancode send fails cleanly");
            Check(partialSession.HeldCount == 0, "Cleanup releases synthetic Shift and A");
            Check(sentBatches.Count == 2 && sentBatches[1].All(WindowsInputPlan.IsUp), "Cleanup batch sends only key-ups");
            Check(partialSession.LastTextInjectionOutcome is { Route: TextInjectionRoute.Unavailable, ReasonCode: "send_rejected", PartialOrAborted: true }, "Reports send_rejected");
        }

        sentBatches.Clear();
        var blockedReleases = new Queue<uint>([2, 1, 0, 1, 2]);
        using (var guarded = new WindowsInputSession(
            batch => { sentBatches.Add(batch); return blockedReleases.Dequeue(); },
            () => { }, () => geometry, foreground: new SequenceForegroundProvider(vmUs), layoutMapper: mapper))
        {
            Check(!guarded.TryInjectOrdinary(new("text", Text: "A", TextMode: TextInjectionProtocol.ModeAuto))
                && guarded.HeldCount == 1, "partial cleanup leaves only synthetic Shift");
            Check(!guarded.TryInjectOrdinary(new("text", Text: "b", TextMode: TextInjectionProtocol.ModeAuto))
                && guarded.LastTextInjectionOutcome is { PartialOrAborted: false, ReasonCode: "cleanup_pending" },
                "blocked release prevents new input");
            Check(guarded.TryInjectOrdinary(new("text", Text: "a", TextMode: TextInjectionProtocol.ModeAuto))
                && guarded.HeldCount == 0 && sentBatches.Count == 5 &&
                sentBatches[2] is [{ Value.Keyboard: { Scan: 0x2A, Flags: 10 } }] &&
                sentBatches[3] is [{ Value.Keyboard: { Scan: 0x2A, Flags: 10 } }] &&
                sentBatches[4][0].Value.Keyboard.Scan == 0x1E, "retry only the outstanding release without replay");
        }

        foreach (uint accepted in new uint[] { 0, 1, 2 })
        {
            sentBatches.Clear();
            var results = new Queue<uint>([1, accepted, 0, 1]);
            using var guarded = new WindowsInputSession(
                batch => { sentBatches.Add(batch); return results.TryDequeue(out uint n) ? n : (uint)batch.Length; },
                () => { }, () => geometry, foreground: new SequenceForegroundProvider(vmUs), layoutMapper: mapper);
            guarded.Inject(new("key", VirtualKey: 0xA2, ScanCode: 0x1D));
            Check(!guarded.TryInjectOrdinary(new("text", Text: "ab", TextMode: TextInjectionProtocol.ModeUnicode))
                && guarded.LastTextInjectionOutcome?.PartialOrAborted == (accepted > 0), "Unicode short write");
            if (accepted == 1)
            {
                Check(guarded.HeldCount == 2, "deferred Unicode release");
                guarded.Inject(new("key", VirtualKey: 66));
                Check(sentBatches[3] is [{ Value.Keyboard.Flags: 6 }] && guarded.HeldCount == 2, "cleanup before next key");
            }
            Check(sentBatches.Skip(2).All(batch => batch.All(key => key.Value.Keyboard.Scan != 0x1D)),
                "never release existing Ctrl");
            results.Clear();
        }
        return count;
    }
}
