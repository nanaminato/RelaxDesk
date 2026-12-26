using RelaxDesk.Mobile.Media;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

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
            // Accept a file announcement without writing it to Android's clipboard.
            // Only an explicit user request will query the current offer and its sizes.
            writtenVersion = snapshot.Version;
            if (!started || expectedVersion != writtenVersion) return false;
            snapshot = new(++writtenVersion, content.Text is null ? null : new(Text: content.Text), Echo: true);
            return true;
        }
    }

    public void Dispose() { lock (sync) { started = false; snapshot = new(0, null); } }
}

internal sealed record IncomingOffer(string Id, int Count, long Expires);

internal sealed class SessionTransfers : IAsyncDisposable
{
    readonly List<IncomingOffer> incoming = [];
    readonly AccessGate gate = new();
    public event Action? OffersChanged;

    public IncomingOffer[] Incoming()
    {
        lock (incoming)
        {
            incoming.RemoveAll(item => item.Expires <= Environment.TickCount64);
            return CanDownload ? incoming.ToArray() : [];
        }
    }

    public void ReceiveOffer(Packet packet)
    {
        if (!client.SupportsSendTo || !SendToProtocol.Valid(packet))
            throw new InvalidDataException("Invalid Send To request");
        if (Token.IsCancellationRequested || !gate.Allows(SessionCapabilities.FileTransfer) ||
            !gate.Allows(SessionCapabilities.ClipboardFiles)) return;
        lock (incoming)
        {
            if (incoming.Any(item => item.Id == packet.Text)) return;
            if (incoming.Count >= SendToProtocol.MaximumOffers) incoming.RemoveAt(0);
            incoming.Add(new(packet.Text!, (int)packet.Sequence, Environment.TickCount64 + (long)SendToProtocol.Lifetime.TotalMilliseconds));
        }
        OffersChanged?.Invoke();
    }

    public void Dismiss(IncomingOffer item)
    {
        lock (incoming) incoming.Remove(item);
        OffersChanged?.Invoke();
    }

    public async Task<DownloadSelection> Review(IncomingOffer item, CancellationToken ct)
    {
        if (!Incoming().Contains(item) || files is not { } current || jobs == null)
            throw new TransferRejectedException("access-denied");
        var result = await jobs.Preview(current, ct, item.Id);
        if (result.Files.Count != item.Count || !Incoming().Contains(item))
            throw new TransferRejectedException("source-changed");
        return result;
    }
    readonly ManualTextClipboard text = new();
    readonly ClipboardContentSession? clipboard;
    readonly FileTransferManager? jobs;
    readonly SessionClient client;
    readonly BandwidthCoordinator? bandwidth;
    FileTransferClient? files;
    Task? recovery;
    public string Host => client.SupportsDurableUpload
        ? client.VerifiedFingerprint + "/" + client.FileScope : client.VerifiedFingerprint;
    public bool SupportsDurableUpload => client.SupportsDurableUpload;
    public CancellationToken Token { get; }
    public bool CanUpload => !Token.IsCancellationRequested && gate.Allows(SessionCapabilities.FileTransfer) && files?.Active == true;
    public bool CanDownload => CanUpload && gate.Allows(SessionCapabilities.ClipboardFiles);
    public bool CanBrowse => CanDownload && files?.SupportsTransferBrowse == true;
    public Task<DownloadSelection> Browse(string directory, CancellationToken ct) =>
        CanBrowse && files is { } current && jobs != null
            ? jobs.Browse(current, directory, ct)
            : throw new TransferRejectedException("access-denied");

    public Task<DownloadSelection> PreviewDownloads(CancellationToken ct) =>
        CanDownload && files is { } current && jobs != null
            ? jobs.Preview(current, ct)
            : throw new TransferRejectedException("access-denied");

    public bool CanCopy => !Token.IsCancellationRequested && gate.Allows(SessionCapabilities.ClipboardText) && clipboard?.Completion.IsCompleted == false;
    public bool CanWriteText => CanCopy && clipboard?.CanWriteText == true;
    public Task<ClipboardWriteResult> WriteTextAsync(string value) => CanWriteText
        ? clipboard!.WriteTextAsync(value) : Task.FromResult(ClipboardWriteResult.Rejected);
    public string? Received => CanCopy ? text.Received : null;
    public bool Send(string? value) => CanCopy && text.Send(value);

    public SessionTransfers(SessionClient client, CancellationToken token, FileTransferManager? jobs = null, BandwidthCoordinator? bandwidth = null)
    {
        Token = token;
        this.jobs = jobs;
        this.bandwidth = bandwidth;
        this.client = client;
        gate.Approve(client.Features);
        if (client.Data is { } data) Attach(data);
        if (client.ClipboardData is { } stream)
            clipboard = new(stream, () => text, gate, token, receiveFiles: gate.Allows(SessionCapabilities.ClipboardFiles),
                textWrites: client.SupportsClipboardTextWrite ? ClipboardWriteRole.Viewer : ClipboardWriteRole.Disabled);
    }

    void Attach(Stream stream)
    {
        files = new(stream, Token, supportsResume: client.SupportsFileResume,
            supportsClipboardFiles: gate.Allows(SessionCapabilities.ClipboardFiles),
            supportsClipboardDownload: client.SupportsClipboardDownload,
            supportsTransferBrowse: client.SupportsTransferBrowse,
            supportsDurableUpload: SupportsDurableUpload) { Bandwidth = bandwidth };
        if (CanUpload) jobs?.Attach(Host, files, () => CanDownload);
    }

    public void Recover(Packet offer)
    {
        if (!client.SupportsFileRecovery || !FileRecoveryProtocol.IsOffer(offer) || recovery != null)
            throw new InvalidDataException("Unexpected file recovery offer");
        recovery = RecoverAsync(offer);
    }

    async Task RecoverAsync(Packet offer)
    {
        try
        {
            if (files is { } previous)
            {
                jobs?.Detach(previous);
                previous.RetireTransportForRecovery();
                await previous.DisposeAsync();
            }
            var stream = await client.ReattachFile(offer, Token);
            if (gate.Allows(SessionCapabilities.FileTransfer) && !Token.IsCancellationRequested) Attach(stream);
            else stream.Dispose();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            System.Security.Authentication.AuthenticationException or ObjectDisposedException) { }
    }

    public void Revoke(string feature)
    {
        gate.RevokeFeature(feature);
        if (feature is SessionCapabilities.FileTransfer or SessionCapabilities.ClipboardFiles)
        {
            lock (incoming) incoming.Clear();
            OffersChanged?.Invoke();
        }
        if (feature == SessionCapabilities.ClipboardFiles && files is { } source)
            jobs?.ExpireDownloads(source, "access-denied");
        if (feature == SessionCapabilities.FileTransfer && files is { } current)
        {
            jobs?.Detach(current, revoked: true);
            current.RetireTransportForRecovery();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (recovery is not null) await recovery;
        if (files is not null) jobs?.Detach(files);
        if (clipboard is not null) await clipboard.DisposeAsync();
        if (files is not null) await files.DisposeAsync();
    }
}
