using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Android.Tests;

internal static class AudioPlaybackWatermarkTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string msg)
        {
            if (!pass) throw new InvalidOperationException(msg);
            checks++;
        }

        var wm = new AudioPlaybackWatermark();

        // Prefill before playback head advances is never dropped or flushed
        Check(wm.Evaluate(200, playbackStarted: false) == AudioBacklogAction.Play,
            "Never flush or drop before AudioTrack playback head starts advancing");
        Check(wm.Evaluate(double.NaN, playbackStarted: true) == AudioBacklogAction.Play,
            "NaN queuedMs falls back to Play");
        Check(wm.Evaluate(-5, playbackStarted: true) == AudioBacklogAction.Play,
            "Negative queuedMs falls back to Play");

        // Normal low latency plays without trimming
        for (int i = 0; i < 10; i++)
            Check(wm.Evaluate(35, playbackStarted: true) == AudioBacklogAction.Play, "Normal 35ms queue plays");

        // Transient 3-frame spike below sustained threshold does not drop
        Check(wm.Evaluate(90, true) == AudioBacklogAction.Play, "High frame 1 plays");
        Check(wm.Evaluate(92, true) == AudioBacklogAction.Play, "High frame 2 plays");
        Check(wm.Evaluate(95, true) == AudioBacklogAction.Play, "High frame 3 plays");
        Check(wm.Evaluate(50, true) == AudioBacklogAction.Play, "Recovery below high watermark resets streak");

        // Sustained 4-frame high backlog enters alternating drain until <= targetMs (40ms)
        Check(wm.Evaluate(80, true) == AudioBacklogAction.Play, "Sustained 1");
        Check(wm.Evaluate(82, true) == AudioBacklogAction.Play, "Sustained 2");
        Check(wm.Evaluate(85, true) == AudioBacklogAction.Play, "Sustained 3");
        Check(wm.Evaluate(88, true) == AudioBacklogAction.DropFrame, "Sustained 4 triggers first drop");
        Check(wm.Evaluate(68, true) == AudioBacklogAction.Play, "Alternating play during drain");
        Check(wm.Evaluate(60, true) == AudioBacklogAction.DropFrame, "Alternating drop during drain");
        Check(wm.Evaluate(38, true) == AudioBacklogAction.Play, "Dropping below target exits drain");
        Check(wm.Evaluate(55, true) == AudioBacklogAction.Play, "Post-drain 55ms plays normally");
        Check(wm.DroppedFrames == 2, "DroppedFrames counter accurate");

        // Severe backlog >= 150ms triggers immediate FlushAndPlay
        Check(wm.Evaluate(166, true) == AudioBacklogAction.FlushAndPlay, "166ms backlog triggers FlushAndPlay");
        Check(wm.HardFlushes == 1, "HardFlushes counter incremented");
        Check(wm.Evaluate(40, true) == AudioBacklogAction.Play, "Post-flush plays normally");

        return checks;
    }
}
