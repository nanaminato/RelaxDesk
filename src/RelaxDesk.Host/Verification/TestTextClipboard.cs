using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Host.Verification;

// Explicit loopback-only test backend. Never reads/writes the Windows clipboard.
internal sealed class TestTextClipboard(bool fail = false) : ITextClipboard
{
    private long _version = 1;
    private int _reads;
    private string _text = "initial test clipboard";
    public bool TryRead(out ClipboardSnapshot snapshot)
    {
        if (fail) throw new IOException("Injected clipboard backend failure");
        if (++_reads == 3) { _text = "Host 中文 / 日本語\r\nclipboard test"; _version++; }
        snapshot = new(_version, _text); return true;
    }
    public bool TryWrite(string value, long expectedVersion, out long writtenVersion)
    {
        writtenVersion = _version;
        if (_version != expectedVersion) return false;
        _text = value; writtenVersion = ++_version;
        Console.WriteLine("test_clipboard_remote_applied=True content_logged=False"); return true;
    }
    public void Dispose() => Console.WriteLine("test_clipboard_disposed=True");
}
