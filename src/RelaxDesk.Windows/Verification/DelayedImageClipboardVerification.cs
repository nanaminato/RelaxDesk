using System.Runtime.InteropServices;
using System.Text;
using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Windows.Clipboard;

public sealed partial class WindowsTextClipboard
{
    [DllImport("user32.dll")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern nint CreateWindowStation(string name, uint flags, uint access, nint security);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError=true)]
    private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", SetLastError=true)]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern bool CloseWindowStation(nint station);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    // Run as a dedicated process. A private window station has a separate
    // clipboard from WinSta0, so these native calls use only fixture data.
    public static void VerifyDelayedImageClipboard(bool requireEmptyDesktopClipboard = false)
    {
        nint previousStation = GetProcessWindowStation();
        nint previousDesktop = GetThreadDesktop(GetCurrentThreadId());
        nint station = requireEmptyDesktopClipboard ? 0 :
            CreateWindowStation("RelaxDeskImages-" + Guid.NewGuid().ToString("N"), 0, 0x1F, 0);
        if (station == 0 && !requireEmptyDesktopClipboard) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not create a private window station");
        nint desktop = 0;
        try
        {
            if (station != 0)
            {
                if (!SetProcessWindowStation(station)) throw new System.ComponentModel.Win32Exception();
                desktop = CreateDesktop("ImageClipboard", 0, 0, 0, 0xC7, 0);
                if (desktop == 0 || !SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
            }

            Guid id = Guid.NewGuid();
            byte[] pixels = [3, 50, 200, 255];
            byte[] image = ClipboardImageCodec.Encode(pixels, 1, 1);
            int fetches = 0;
            using (var clipboard = new WindowsTextClipboard())
            {
                if (station != 0)
                {
                    Check(GetClipboardSequenceNumber() == 0, "private clipboard starts at sequence zero");
                    Check(clipboard.ReadDesktopContent(new(Text: true, Image: false, Html: false), out var empty) &&
                        empty is { Version: 0, Content.Clear: true }, "sequence zero is a readable empty clipboard");
                }
                clipboard.ConfigureImagePull(request =>
                {
                    if (request != id) throw new IOException("Wrong delayed image offer");
                    Interlocked.Increment(ref fetches);
                    return Task.FromResult<byte[]?>(image);
                });
                uint png = clipboard.Format(ref clipboard._pngFormat, "PNG");
                if (!Offer(first: true))
                {
                    Console.WriteLine("SKIP native clipboard test because the desktop clipboard already contains data");
                    Environment.ExitCode = 2;
                    return;
                }
                try
                {
                    Check(IsClipboardFormatAvailable(png) && IsClipboardFormatAvailable(DibV5), "both formats are advertised");
                    Check(fetches == 0, "format availability did not fetch pixels");

                    var paste = Task.Run(() =>
                    {
                        if (desktop != 0 && !SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                        Check(SpinWait.SpinUntil(() => OpenClipboard(0), 1000), "paste opens clipboard");
                        try
                        {
                            Check(GetClipboardOwner() == clipboard._window, "fixture still owns the clipboard");
                            Check(ReadMemory(UnicodeText, 256, out var text) &&
                                Encoding.Unicode.GetString(text!).TrimEnd('\0') == "eager text" && fetches == 0,
                                "text remains available without fetching pixels");
                            Check(ReadMemory(8, 4096, out var legacy) && legacy is not null &&
                                ClipboardImageCodec.DecodePng(ClipboardImageCodec.DibToPng(legacy), out _, out _).SequenceEqual(pixels),
                                "classic DIB paste before any PNG request");
                            Check(GetClipboardData(2) != 0, "Win32 bitmap paste");
                            Check(ReadMemory(png, 4096, out var bytes) && bytes is not null &&
                                ClipboardImageCodec.DecodePng(ReadPngAllocation(bytes), out _, out _).SequenceEqual(pixels),
                                "GetClipboardData renders PNG");
                            Check(ReadMemory(DibV5, 4096, out var dib) && dib is not null &&
                                ClipboardImageCodec.DecodePng(ClipboardImageCodec.DibToPng(dib), out _, out _).SequenceEqual(pixels),
                                "DIBV5 renders from the same PNG");
                        }
                        finally { CloseClipboard(); }
                    });
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (!paste.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        PumpMessages();
                        Thread.Sleep(2);
                    }
                    paste.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
                    Check(fetches == 1, "bitmap, PNG and DIBV5 shared one download");
                    byte[] dib = new byte[44];
                    dib[0] = 40;
                    dib[4] = dib[8] = dib[12] = 1;
                    dib[14] = 32;
                    pixels.CopyTo(dib, 40);
                    VerifySource((8, dib));
                    dib[43] = 0; // The high byte of BI_RGB is reserved, not an alpha channel.
                    VerifySource((8, dib));
                    VerifySource((8, ClipboardImageCodec.PngToDib(image)));
                    VerifySource((png, image), (15, ClipboardFileFormat.Encode([@"C:\Fixtures\screenshot.png"])));
                    VerifySource((png, [.. image, .. new byte[512], 123]));
                    VerifySource((clipboard.Format(ref clipboard._mimePngFormat, "image/png"), image));
                    VerifySource((png, [1, 2, 3]), (8, dib));
                    Check(Offer(first: false), "fixture retains ownership for unread teardown");
                }
                finally
                {
                    if (requireEmptyDesktopClipboard && clipboard.TryOpenClipboard())
                    {
                        try { if (GetClipboardOwner() == clipboard._window) EmptyClipboard(); }
                        finally { CloseClipboard(); }
                    }
                }

                void VerifySource(params (uint Format, byte[] Bytes)[] entries)
                {
                    Check(clipboard.TryOpenClipboard(), "source opens clipboard");
                    try
                    {
                        Check(GetClipboardOwner() == clipboard._window && EmptyClipboard(), "reset fixture");
                        foreach (var entry in entries)
                        {
                            nint memory = Allocate(entry.Bytes);
                            if (SetClipboardData(entry.Format, memory) != 0) continue;
                            GlobalFree(memory);
                            throw new IOException("Could not publish screenshot fixture");
                        }
                    }
                    finally { CloseClipboard(); }
                    string stage = $"screenshot source formats {string.Join(',', entries.Select(entry => entry.Format))}";
                    Check(clipboard.ReadDesktopContent(new(true, true, true, true), out var snapshot), stage + " read");
                    Check(!snapshot.Echo && !snapshot.LocalFileSelection, stage + " classified as local image");
                    Check(snapshot.Content?.Png != null, stage + " PNG available");
                    Check(ClipboardImageCodec.DecodePng(snapshot.Content!.Png!, out _, out _).SequenceEqual(pixels),
                        stage + " pixels");
                    Check(clipboard.IsCurrentImageSource(snapshot.Version), stage + " current source");
                }

                bool Offer(bool first)
                {
                    Check(clipboard.TryOpenClipboard(), "offer opens clipboard");
                    try
                    {
                        if (first ? requireEmptyDesktopClipboard && CountClipboardFormats() != 0 :
                            GetClipboardOwner() != clipboard._window) return false;
                        if (!EmptyClipboard()) throw new System.ComponentModel.Win32Exception();
                        nint text = Allocate(Encoding.Unicode.GetBytes("eager text\0"));
                        if (SetClipboardData(UnicodeText, text) == 0)
                        {
                            GlobalFree(text);
                            throw new System.ComponentModel.Win32Exception();
                        }
                        clipboard.RegisterDelayedImage(id);
                        return true;
                    }
                    finally { CloseClipboard(); }
                }
            }
            Check(fetches == 1, "destroying an unread offer did not transfer it");
            Console.WriteLine($"PASS screenshot formats, delayed PNG/DIBV5/DIB/bitmap paste, eager text, one fetch and unread teardown ({(station == 0 ? "initially empty clipboard" : "isolated window station")})");
        }
        finally
        {
            if (station != 0)
            {
                SetThreadDesktop(previousDesktop);
                SetProcessWindowStation(previousStation);
                if (desktop != 0) CloseDesktop(desktop);
                CloseWindowStation(station);
            }
        }

        static void Check(bool result, string stage)
        {
            if (!result) throw new IOException("Delayed image clipboard: " + stage);
        }
    }
}
