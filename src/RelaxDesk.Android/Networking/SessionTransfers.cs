using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile;

// Never poll the OS clipboard. Only explicit foreground actions cross this boundary.
internal sealed class ManualTextClipboard : IContentClipboard
{
    readonly object sync = new();
    ClipboardContentSnapshot snapshot = new(0, null);
    bool started;
    public string? Received { get { lock (sync) return snapshot.Echo ? snapshot.Content?.Text : null; } }

    public bool Send(string? text)
    {
        if (string.IsNullOrEmpty(text) || !ClipboardTextProtocol.ValidText(text)) return false;
        lock (sync)
        {
            if (!started) return false;
            snapshot = new(snapshot.Version + 1, new(Text: text));
            return true;
        }
    }

    public bool TryRead(ClipboardFormats formats, out ClipboardContentSnapshot value)
    {
        lock (sync)
        {
            started = formats.Text;
            value = snapshot;
            return true;
        }
    }

    public bool TryWrite(ClipboardContent content, long expectedVersion, out long writtenVersion)
    {
        lock (sync)
        {
            writtenVersion = snapshot.Version;
            if (!started || expectedVersion != writtenVersion) return false;
            snapshot = new(++writtenVersion, content.Text is null ? null : new(Text: content.Text), Echo: true);
            return true;
        }
    }

    public void Dispose() { lock (sync) { started = false; snapshot = new(0, null); } }
}

internal sealed class SessionTransfers : IAsyncDisposable
{
    readonly AccessGate gate = new();
    readonly ManualTextClipboard text = new();
    readonly ClipboardContentSession? clipboard;
    readonly FileTransferClient? files;
    public CancellationToken Token { get; }
    public bool CanUpload => !Token.IsCancellationRequested && gate.Allows(SessionCapabilities.FileTransfer) && files?.Active == true;
    public bool CanCopy => !Token.IsCancellationRequested && gate.Allows(SessionCapabilities.ClipboardText) && clipboard?.Completion.IsCompleted == false;
    public string? Received => CanCopy ? text.Received : null;
    public bool Send(string? value) => CanCopy && text.Send(value);

    public SessionTransfers(SessionClient client, CancellationToken token)
    {
        Token = token;
        gate.Approve(client.Features);
        if (client.Data is { } data) files = new(data, token, maximumBytesPerSecond: 20 * 1024 * 1024);
        if (client.ClipboardData is { } stream)
            clipboard = new(stream, () => text, gate, token, receiveFiles: false);
    }

    public async Task Upload(string name, Stream source, Action<TransferProgress>? progress = null, CancellationToken ct = default)
    {
        if (!CanUpload || string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(['/', '\\', ':']) >= 0) throw new InvalidDataException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Token, ct);
        await files!.Upload(name, source, overwrite: false, linked.Token, progress: progress);
    }

    public void Revoke(string feature)
    {
        gate.RevokeFeature(feature);
        if (feature == SessionCapabilities.FileTransfer) files?.RetireTransportForRecovery();
    }

    public async ValueTask DisposeAsync()
    {
        if (clipboard is not null) await clipboard.DisposeAsync();
        if (files is not null) await files.DisposeAsync();
    }
}
