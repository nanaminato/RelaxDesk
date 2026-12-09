using RelaxDesk.Windows.Capture;

namespace RelaxDesk.Windows.Verification;

public static class CaptureRefreshContracts
{
    private sealed class FakeCapture:ICaptureBackend
    {
        public string Name => "isolated-capture";
        public bool Fresh, Fail, WaitForFirstFrame, HasCache = true;
        public int CachedReads;
        public List<int> CaptureWaits { get; } = [];
        private readonly CapturedFrame _frame=new(1,1,[1,2,3,4],new(0,1,[],[],0,0,false,0,0,0,0,0,0,[]));
        public CapturedFrame? Capture(int timeoutMilliseconds = 100)
        {
            CaptureWaits.Add(timeoutMilliseconds);
            if (Fail) throw new IOException("Injected capture access loss");
            return Fresh || (WaitForFirstFrame && timeoutMilliseconds > 0) ? _frame : null;
        }
        public CapturedFrame? CachedFrame() { CachedReads++; return HasCache ? _frame : null; }
        public byte[] ReadPixels(CapturedFrame frame)=>frame.Bgra!;public void Dispose(){}
    }
    public static void Run()
    {
        using var capture=new FakeCapture();int count=0;void Check(bool value){if(!value)throw new IOException("Capture refresh contract");count++;}
        Check(CaptureFrameRefresh.Read(capture,false) is null&&capture.CachedReads==0);
        Check(CaptureFrameRefresh.Read(capture,true)?.Bgra is [1,2,3,4]&&capture.CachedReads==1);
        Check(capture.CaptureWaits is [100, 0]);
        capture.Fresh=true;Check(CaptureFrameRefresh.Read(capture,true) is not null&&capture.CachedReads==1);
        capture.Fail=true;bool failed=false;try{CaptureFrameRefresh.Read(capture,true);}catch(IOException){failed=true;}Check(failed&&capture.CachedReads==1);
        Check(capture.CaptureWaits is [100, 0, 0, 0]);
        using var idle = new FakeCapture();
        Check(CaptureFrameRefresh.Read(idle, false, normalWaitMilliseconds: 16) is null &&
            idle.CaptureWaits is [16] && idle.CachedReads == 0);
        using var cold = new FakeCapture { HasCache = false, WaitForFirstFrame = true };
        Check(CaptureFrameRefresh.Read(cold, true, normalWaitMilliseconds: 16)?.Bgra is [1, 2, 3, 4] &&
            cold.CaptureWaits is [0, 100] && cold.CachedReads == 1);
        var initialMeta = new CaptureMetadata(100, 1, [0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []);
        Check(initialMeta.Classify(0) == CaptureChangeKind.DesktopChanged);
        var pointerOnlyMeta = new CaptureMetadata(100, 0, [], [], 10, 20, true, 1, 1, 2, 1, 0, 0, [128, 128]);
        Check(pointerOnlyMeta.Classify(100) == CaptureChangeKind.PointerOnly);
        var unchangedMeta = new CaptureMetadata(0, 0, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []);
        Check(unchangedMeta.Classify(100) == CaptureChangeKind.Unchanged);
        var unknownMeta = new CaptureMetadata(100, 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []);
        Check(unknownMeta.Classify(100) == CaptureChangeKind.Unknown);
        Console.WriteLine($"PASS {count} capture refresh contracts: normal idle stays idle, explicit refresh uses owned cached image, fresh frames win and access errors never fall back; fake capture, no physical desktop claim");
    }
}
