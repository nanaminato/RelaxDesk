using System.Net.Sockets;
using System.Threading.Channels;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Clipboard;

// Keep the clipboard provider and Lamport state for the authenticated session.
// Each replacement TLS stream starts with its own transport sequence.
public sealed class ClipboardContentSession : IAsyncDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromSeconds(30);
    private readonly AccessGate _gate;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _parent;
    private readonly Action<string> _diagnostic;
    private readonly bool _filesInitiallyGranted, _receiveFiles;
    private readonly Func<CancellationToken, Task<Stream?>>? _reattach;

    private readonly Channel<ClipboardContentUpdate> _updates = Channel.CreateBounded<ClipboardContentUpdate>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly TaskCompletionSource<bool> _fileFallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _delayedImages;
    private readonly object _imageLock = new();
    private (Guid Id, long Version, byte[] Bytes)? _offeredImage;
    private Func<long, bool>? _sourceIsCurrent;
    private Func<Guid, Task<byte[]?>>? _pullImage;
    private int _disposed, _recovering;
    public Task<bool> FileFallback => _fileFallback.Task;
    public bool FileFallbackActive => Volatile.Read(ref _recovering) != 0;
    public Task Completion { get; }

    public ClipboardContentSession(Stream stream, Func<IContentClipboard> create, AccessGate gate, CancellationToken ct,
        Action<string>? diagnostic = null, int pollMilliseconds = 250, bool receiveFiles = true,
        Func<CancellationToken, Task<Stream?>>? reattach = null, bool delayedImages = false)
    {
        if (pollMilliseconds is < 10 or > 1000) throw new ArgumentOutOfRangeException(nameof(pollMilliseconds));
        this._gate = gate;
        _parent = ct;
        this._diagnostic = diagnostic ?? (_ => { });
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _filesInitiallyGranted = ClipboardFormats.Granted(gate).Files;
        this._receiveFiles = receiveFiles;
        this._reattach = reattach;
        this._delayedImages = delayedImages;
        Completion = Task.Run(() => Run(stream, create, pollMilliseconds));
    }

    public void Stop()
    {
        SessionCapabilities.RevokeClipboard(_gate);
        _stop.Cancel();
    }

    private async Task Run(Stream initial, Func<IContentClipboard> create, int interval)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        IContentClipboard Create()
        {
            var provider = create();
            if (!_delayedImages) return provider;
            try
            {
                provider.ConfigureImagePull(id => Volatile.Read(ref _pullImage)?.Invoke(id) ?? Task.FromResult<byte[]?>(null));
                _sourceIsCurrent = provider.IsCurrentImageSource;
                return provider;
            }
            catch
            {
                provider.Dispose();
                throw;
            }
        }

        await using var worker = new ClipboardContentSynchronizer(Create, _gate,
            update => _updates.Writer.TryWrite(update), lifetime.Token, _diagnostic, interval,
            () =>
            {
                _updates.Reader.TryRead(out _);
                if (_delayedImages) lock (_imageLock) _offeredImage = null;
            },
            _delayedImages ? PrepareImageOffer : null);
        _ = worker.Completion.ContinueWith(_ =>
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var ct = lifetime.Token;
        Stream? current = initial;
        try
        {
            while (current is not null)
            {
                try
                {
                    await RunTransport(current, worker, ct);
                    break;
                }
                catch (IOException error) when (!ct.IsCancellationRequested)
                {
                    _diagnostic($"clipboard_rich_disabled stage=transport error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                }

                var formats = ClipboardFormats.Granted(_gate);
                if (!formats.Any || (_reattach is null && !formats.Files)) break;

                Volatile.Write(ref _recovering, 1);
                if (formats.Files) _fileFallback.TrySetResult(true);
                if (_reattach is null)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                }

                current = null;
                int delaySeconds = 1;
                using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recoveryDeadline.CancelAfter(RecoveryLimit);
                var recovery = recoveryDeadline.Token;
                while (!recovery.IsCancellationRequested && ClipboardFormats.Granted(_gate).Any)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), recovery);
                        current = await _reattach(recovery);
                        if (current is null) break;
                        if (recovery.IsCancellationRequested || !ClipboardFormats.Granted(_gate).Any)
                        {
                            Close(current);
                            current = null;
                            break;
                        }
                        Volatile.Write(ref _recovering, 0);
                        _diagnostic("clipboard_rich_recovered");
                        break;
                    }
                    catch (OperationCanceledException) when (recovery.IsCancellationRequested) { break; }
                    catch (Exception error) when (!recovery.IsCancellationRequested &&
                        error is IOException or SocketException or OperationCanceledException)
                    {
                        _diagnostic($"clipboard_rich_recovery_retry error_type={error.GetType().Name}");
                        delaySeconds = Math.Min(delaySeconds * 2, 15);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested)
                _diagnostic($"clipboard_rich_disabled stage=transport error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
        }
        finally
        {
            Volatile.Write(ref _recovering, 0);
            _fileFallback.TrySetResult(false);
            _updates.Writer.TryComplete();
            if (!_parent.IsCancellationRequested) SessionCapabilities.RevokeClipboard(_gate);
        }
    }

    private ClipboardContentUpdate PrepareImageOffer(ClipboardContentUpdate update, long version)
    {
        lock (_imageLock)
        {
            if (update.Content.Png is not { } png)
            {
                _offeredImage = null;
                return update;
            }
            Guid id = Guid.NewGuid();
            _offeredImage = (id, version, png);
            return update with { Content = update.Content with { Png = null, ImageOffer = id } };
        }
    }

    private byte[]? CurrentImage(Guid id)
    {
        if (!_gate.Allows(SessionCapabilities.ClipboardImage)) return null;
        lock (_imageLock)
            return _offeredImage is { } image && image.Id == id && _sourceIsCurrent?.Invoke(image.Version) == true ? image.Bytes : null;
    }

    private static void Close(Stream stream)
    {
        try { stream.Dispose(); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private async Task RunTransport(Stream stream, ClipboardContentSynchronizer worker, CancellationToken parentToken)
    {
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        using var close = transport.Token.Register(() => Close(stream));
        var ct = transport.Token;
        var receiver = new ClipboardContentReceiver(_gate, worker.ReceivePrepared);
        bool heartbeat = _reattach is not null;
        var writer = new SemaphoreSlim(1, 1);
        long outgoingSequence = 0;
        Task responseWriter = Task.CompletedTask;
        (Guid Id, TaskCompletionSource<byte[]?> Answer)? pendingImage = null;
        var requestLock = new object();

        async Task Send(ClipboardContentUpdate? update, CancellationToken wait = default)
        {
            await writer.WaitAsync(wait.CanBeCanceled ? wait : ct);
            try
            {
                if (update is null)
                {
                    await ClipboardContentWire.WriteHeartbeat(stream, ct);
                    return;
                }
                if (update.ImageOperation == ClipboardImageOperation.Response &&
                    !_gate.Allows(SessionCapabilities.ClipboardImage))
                    update = update with { Content = new(Clear: true) };
                await ClipboardContentWire.Write(stream, update, ++outgoingSequence, ct);
            }
            finally { writer.Release(); }
        }

        async Task<byte[]?> RequestImage(Guid id)
        {
            if (!_gate.Allows(SessionCapabilities.ClipboardImage)) return null;
            var answer = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (requestLock)
            {
                if (pendingImage is not null || ct.IsCancellationRequested) return null;
                pendingImage = (id, answer);
            }
            try
            {
                // Windows waits on its clipboard owner. Bound the whole read,
                // including time spent waiting for the shared stream writer.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var request = new ClipboardContentUpdate(id.ToString("N"), 1, new(Clear: true), ClipboardImageOperation.Request);
                return await RequestAndRead(deadline.Token, request).WaitAsync(deadline.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
            { return null; }
            finally
            {
                lock (requestLock) pendingImage = null;
                answer.TrySetResult(null);
            }

            async Task<byte[]?> RequestAndRead(CancellationToken deadline, ClipboardContentUpdate request)
            {
                await Send(request, deadline);
                return await answer.Task.WaitAsync(deadline);
            }
        }

        async Task RespondToImage(Guid id, byte[]? image)
        {
            try
            {
                await Send(new(id.ToString("N"), 1, new(Png: image, Clear: image is null), ClipboardImageOperation.Response));
            }
            catch
            {
                await transport.CancelAsync();
                throw;
            }
        }

        bool AcceptsImageResponse(Guid id)
        {
            lock (requestLock)
                return pendingImage is { } request && request.Id == id && _gate.Allows(SessionCapabilities.ClipboardImage);
        }

        if (_delayedImages) Volatile.Write(ref _pullImage, RequestImage);
        var read = Task.Run(async () =>
        {
            long sequence = 0;
            Guid lastServed = Guid.Empty;
            int servedAttempts = 0;
            while (!ct.IsCancellationRequested)
            {
                var frame = await ClipboardContentWire.ReadFrame(stream, heartbeat, ct, delayedImages: _delayedImages, acceptsImageResponse: AcceptsImageResponse);
                ct.ThrowIfCancellationRequested();
                if (frame is null) continue;
                var (candidate, update) = frame.Value;
                if (candidate <= sequence) throw new InvalidDataException("Replayed clipboard frame");
                sequence = candidate;
                if (update.ImageOperation != ClipboardImageOperation.None)
                {
                    var id = Guid.ParseExact(update.Origin, "N");
                    if (update.ImageOperation == ClipboardImageOperation.Request)
                    {
                        await responseWriter;
                        var image = id == lastServed && servedAttempts >= 2 ? null : CurrentImage(id);
                        if (image is not null)
                        {
                            if (id != lastServed) servedAttempts = 0;
                            lastServed = id;
                            servedAttempts++;
                        }
                        responseWriter = RespondToImage(id, image);
                    }
                    else
                    {
                        lock (requestLock)
                            if (pendingImage is { } request && request.Id == id)
                                request.Answer.TrySetResult(_gate.Allows(SessionCapabilities.ClipboardImage) ? update.Content.Png : null);
                    }
                    continue;
                }
                if (update.Content.Files is not null && !_receiveFiles) throw new InvalidDataException("File intent direction rejected");
                if (update.Content.Files is not null && _filesInitiallyGranted && !ClipboardFormats.Granted(_gate).Files) continue;
                if (!receiver.TryAccept(sequence, update)) throw new InvalidDataException("Unauthorized/replayed clipboard frame");
            }
        });
        var write = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (heartbeat) idle.CancelAfter(HeartbeatInterval);
                try
                {
                    if (!await _updates.Reader.WaitToReadAsync(idle.Token)) break;
                }
                catch (OperationCanceledException) when (heartbeat && !ct.IsCancellationRequested)
                {
                    await Send(null);
                    continue;
                }
                if (!ct.IsCancellationRequested && _updates.Reader.TryRead(out var update) && ClipboardFormats.Granted(_gate).Allows(update.Content))
                    await Send(update);
            }
        });
        try { await await Task.WhenAny(read, write, worker.Completion); }
        finally
        {
            Volatile.Write(ref _pullImage, null);
            transport.Cancel();
            try
            {
                await Task.WhenAll(read, write).WaitAsync(TimeSpan.FromSeconds(2));
                await responseWriter.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        await Completion;
        _stop.Dispose();
    }
}
