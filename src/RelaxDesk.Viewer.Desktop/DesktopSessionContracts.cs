using Avalonia;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using Avalonia.Controls;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Transport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed class ContractAudioSink : IAudioEndpoint
{
    internal int Writes;
    public bool IsDefaultDevice() => true;
    public AudioFrame? Read() => throw new InvalidOperationException();
    public int Write(ReadOnlySpan<byte> samples)
    {
        if (!samples.IsEmpty) Interlocked.Increment(ref Writes);
        return samples.Length;
    }
    public void Flush() { }
    public void Dispose() { }
}

internal static partial class DesktopSessionContracts
{
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint key, nint flags);

    private static void VerifyCodecPlayback()
    {
        List<MediaCodec> requests = [];
        var auto = new DesktopCodecPlayback(VideoCodecPreference.Auto, requests.Add);
        long second = Stopwatch.Frequency;
        auto.Decoded(MediaCodec.Av1, 0, false);
        auto.Decoded(MediaCodec.Av1, second, false);
        auto.CheckTimeout(2 * second);
        auto.Reject(MediaCodec.Av1);
        auto.Decoded(MediaCodec.Hevc, 3 * second, false);
        auto.Decoded(MediaCodec.Hevc, 4 * second, true);
        auto.CheckTimeout(6 * second);
        if (auto.Pending || auto.Accept(MediaCodec.Av1) || !auto.Accept(MediaCodec.Hevc))
            throw new IOException("Codec timeout or late AV1 frame");
        auto.Reject(MediaCodec.Hevc);
        if (!requests.SequenceEqual([MediaCodec.Av1, MediaCodec.Hevc]) ||
            auto.Accept(MediaCodec.Hevc) || !auto.Accept(MediaCodec.H264))
            throw new IOException("Automatic codec fallback order");
        foreach (var (choice, expected) in new[] { (VideoCodecPreference.Av1, MediaCodec.Av1),
            (VideoCodecPreference.Hevc, MediaCodec.Hevc), (VideoCodecPreference.H264, MediaCodec.H264) })
        {
            var manual = new DesktopCodecPlayback(choice, requests.Add);
            if (!manual.Accept(expected)) throw new IOException("Preferred codec rejected");
            try { manual.Accept(MediaCodec.DeflateBgra); throw new IOException("Unexpected codec accepted"); }
            catch (NotSupportedException) { }
            try { manual.Reject(expected); throw new IOException("Forced codec silently replaced"); }
            catch (NotSupportedException) { }
        }
        Console.WriteLine("PASS manual codec enforcement, automatic AV1 and HEVC timeout and rejection");
    }

    private static void VerifyHdrPlayback()
    {
        // Same generated Main10 SPS and IDR header as MediaChecks.
        var pq = Convert.FromHexString("00000142010102200000030090000003000003001EA0142061365959A4932BC05A848804820000030002000003000210000001280180");
        int requests = 0;
        bool supported = true;
        DesktopHdrPlayback Create() => new(() => requests++, _ => supported);
        var hdr = Create();
        if (!hdr.Accept(true, false, true, pq)) throw new IOException("Main10 PQ rejected");
        long second = Stopwatch.Frequency;
        hdr.Decoded(0, false);
        hdr.CheckOutput(second, 0);
        hdr.Decoded(second, true);
        hdr.CheckOutput(3 * second, 0);
        if (!hdr.Active || hdr.Pending || requests != 0) throw new IOException("Premature HDR fallback");
        hdr.Decoded(3 * second, false);
        hdr.Decoded(4 * second, false);
        hdr.CheckOutput(5 * second, 0);
        hdr.Reject();
        if (requests != 1 || hdr.Active || hdr.Pending || hdr.Accept(true, false, true, pq) ||
            !hdr.Accept(false, false, true, [])) throw new IOException("HDR timeout or late frame");
        hdr = Create();
        supported = false;
        hdr.Accept(true, false, true, pq);
        hdr.CheckOutput(second, 0);
        if (requests != 2 || Create().Accept(true, true, true, pq) ||
            Create().Accept(true, false, true, pq.AsSpan(0, 24)) || requests != 4)
            throw new IOException("HDR output loss, bitmap or malformed key frame");
        Console.WriteLine("PASS HDR playback state, timeout, output loss and one-shot SDR fallback (synthetic)");
    }

    internal static async Task Run(string hostPath, Window window, NativeVideoSurface surface, bool udp, bool recovery)
    {
        VerifyCodecPlayback();
        VerifyHdrPlayback();
        if (recovery)
        {
            await RunCase(hostPath, window, surface, false, Scenario.Recover);
            return;
        }
        if (!udp)
        {
            await RunCase(hostPath, window, surface, false, Scenario.RejectFingerprint);
            await RunCase(hostPath, window, surface, false, Scenario.Deny);
            await RunCase(hostPath, window, surface, false, Scenario.Cancel);
            await RunCase(hostPath, window, surface, false, Scenario.Resolution);
            await RunCase(hostPath, window, surface, false, Scenario.Independent);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentDrop);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentStall);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentSoftware);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentHardware);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentFallback);
            if (!DesktopAttempt.RequiresBitmap(["h264", MediaProtocol.HybridTextRefinement]) ||
                !DesktopAttempt.RequiresBitmap(["h264", MediaProtocol.Hevc444]) ||
                !DesktopAttempt.RequiresBitmap(["h264", "h264-444"]) ||
                DesktopAttempt.RequiresBitmap(["h264", "deflate"]))
                throw new IOException("Unexpected presentation mode for negotiated codecs");
            await RunCase(hostPath, window, surface, false, Scenario.Rgb);
            await RunCase(hostPath, window, surface, false, Scenario.Hybrid);
            await RunCase(hostPath, window, surface, false, Scenario.Bitmap);
            await RunCase(hostPath, window, surface, false, Scenario.Audio);
            await RunCase(hostPath, window, surface, false, Scenario.Pointer);
            await RunCase(hostPath, window, surface, false, Scenario.Files);
            await RunCase(hostPath, window, surface, false, Scenario.CancelFiles);
        }
        await RunCase(hostPath, window, surface, udp, Scenario.Approve);
    }

}
