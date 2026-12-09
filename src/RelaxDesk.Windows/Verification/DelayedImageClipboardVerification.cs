using System.Runtime.InteropServices;
using System.Text;
using RelaxDesk.Windows.Verification;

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
                    Check(WindowsTextClipboard.IsClipboardFormatAvailable(png) && WindowsTextClipboard.IsClipboardFormatAvailable(WindowsTextClipboard.DibV5), "both formats are advertised");
                    Check(fetches == 0, "format availability did not fetch pixels");

                    var paste = Task.Run(() =>
                    {
                        if (desktop != 0 && !SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                        if (!WindowsTextClipboard.OpenClipboard(0)) throw new System.ComponentModel.Win32Exception();
                        try
                        {
                            Check(WindowsTextClipboard.GetClipboardOwner() == clipboard._window, "fixture still owns the clipboard");
                            Check(WindowsTextClipboard.ReadMemory(WindowsTextClipboard.UnicodeText, 256, out var text) &&
                                Encoding.Unicode.GetString(text!).TrimEnd('\0') == "eager text" && fetches == 0,
                                "text remains available without fetching pixels");
                            Check(WindowsTextClipboard.ReadMemory(png, 4096, out var bytes) && bytes is not null &&
                                ClipboardImageCodec.DecodePng(WindowsTextClipboard.NormalizePng(bytes), out _, out _).SequenceEqual(pixels),
                                "GetClipboardData renders PNG");
                            Check(WindowsTextClipboard.ReadMemory(WindowsTextClipboard.DibV5, 4096, out var dib) && dib is not null &&
                                ClipboardImageCodec.DecodePng(ClipboardImageCodec.DibToPng(dib), out _, out _).SequenceEqual(pixels),
                                "DIBV5 renders from the same PNG");
                        }
                        finally { WindowsTextClipboard.CloseClipboard(); }
                    });
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (!paste.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        WindowsTextClipboard.PumpMessages();
                        Thread.Sleep(2);
                    }
                    paste.WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
                    Check(fetches == 1, "PNG and DIBV5 shared one download");
                    Check(Offer(first: false), "fixture retains ownership for unread teardown");
                }
                finally
                {
                    if (requireEmptyDesktopClipboard && WindowsTextClipboard.OpenClipboard(clipboard._window))
                    {
                        try { if (WindowsTextClipboard.GetClipboardOwner() == clipboard._window) WindowsTextClipboard.EmptyClipboard(); }
                        finally { WindowsTextClipboard.CloseClipboard(); }
                    }
                }

                bool Offer(bool first)
                {
                    if (!WindowsTextClipboard.OpenClipboard(clipboard._window)) throw new System.ComponentModel.Win32Exception();
                    try
                    {
                        if (first ? requireEmptyDesktopClipboard && WindowsTextClipboard.CountClipboardFormats() != 0 :
                            WindowsTextClipboard.GetClipboardOwner() != clipboard._window) return false;
                        if (!WindowsTextClipboard.EmptyClipboard()) throw new System.ComponentModel.Win32Exception();
                        nint text = WindowsTextClipboard.Allocate(Encoding.Unicode.GetBytes("eager text\0"));
                        if (WindowsTextClipboard.SetClipboardData(WindowsTextClipboard.UnicodeText, text) == 0)
                        {
                            WindowsTextClipboard.GlobalFree(text);
                            throw new System.ComponentModel.Win32Exception();
                        }
                        clipboard.RegisterDelayedImage(id);
                        return true;
                    }
                    finally { WindowsTextClipboard.CloseClipboard(); }
                }
            }
            Check(fetches == 1, "destroying an unread offer did not transfer it");
            Console.WriteLine($"PASS native delayed PNG/DIBV5 clipboard, eager text, one fetch and unread teardown ({(station == 0 ? "initially empty clipboard" : "isolated window station")})");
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
