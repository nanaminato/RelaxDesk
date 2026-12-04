using System.Net.Sockets;
using System.Threading.Channels;

namespace RelaxDesk.Core;

// Keep the clipboard provider and Lamport state for the authenticated session.
// Each replacement TLS stream starts with its own transport sequence.
public sealed class ClipboardContentSession : IAsyncDisposable
{
    static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    static readonly TimeSpan RecoveryLimit = TimeSpan.FromSeconds(30);
    readonly AccessGate gate;
    readonly CancellationTokenSource stop;
    readonly CancellationToken parent;
    readonly Action<string> diagnostic;
    readonly bool filesInitiallyGranted, receiveFiles;
    readonly Func<CancellationToken, Task<Stream?>>? reattach;
    readonly Channel<ClipboardContentUpdate> updates = Channel.CreateBounded<ClipboardContentUpdate>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    readonly TaskCompletionSource<bool> fileFallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly bool delayedImages;
    readonly object imageLock = new();
    (Guid Id, long Version, byte[] Bytes)? offeredImage;
    Func<long, bool>? sourceIsCurrent;
    Func<Guid, Task<byte[]?>>? pullImage;
    int disposed, recovering;
    public Task<bool> FileFallback => fileFallback.Task;
    public bool FileFallbackActive => Volatile.Read(ref recovering) != 0;
    public Task Completion { get; }

    public ClipboardContentSession(Stream stream, Func<IContentClipboard> create, AccessGate gate, CancellationToken ct,
        Action<string>? diagnostic = null, int pollMilliseconds = 250, bool receiveFiles = true,
        Func<CancellationToken, Task<Stream?>>? reattach = null, bool delayedImages = false)
    {
        if (pollMilliseconds is < 10 or > 1000) throw new ArgumentOutOfRangeException(nameof(pollMilliseconds));
        this.gate = gate;
        parent = ct;
        this.diagnostic = diagnostic ?? (_ => { });
        stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        filesInitiallyGranted = ClipboardFormats.Granted(gate).Files;
        this.receiveFiles = receiveFiles;
        this.reattach = reattach;
        this.delayedImages = delayedImages;
        Completion = Task.Run(() => Run(stream, create, pollMilliseconds));
    }

    public void Stop()
    {
        SessionCapabilities.RevokeClipboard(gate);
        stop.Cancel();
    }

    async Task Run(Stream initial, Func<IContentClipboard> create, int interval)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        IContentClipboard Create()
        {
            var provider = create();
            if (!delayedImages) return provider;
            try
            {
                provider.ConfigureImagePull(id => Volatile.Read(ref pullImage)?.Invoke(id) ?? Task.FromResult<byte[]?>(null));
                sourceIsCurrent = provider.IsCurrentImageSource;
                return provider;
            }
            catch
            {
                provider.Dispose();
                throw;
            }
        }

        await using var worker = new ClipboardContentSynchronizer(Create, gate,
            update => updates.Writer.TryWrite(update), lifetime.Token, diagnostic, interval,
            () =>
            {
                updates.Reader.TryRead(out _);
                if (delayedImages) lock (imageLock) offeredImage = null;
            },
            delayedImages ? PrepareImageOffer : null);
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
                    diagnostic($"clipboard_rich_disabled stage=transport error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                }

                var formats = ClipboardFormats.Granted(gate);
                if (!formats.Any || (reattach is null && !formats.Files)) break;

                Volatile.Write(ref recovering, 1);
                if (formats.Files) fileFallback.TrySetResult(true);
                if (reattach is null)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                }

                current = null;
                int delaySeconds = 1;
                using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recoveryDeadline.CancelAfter(RecoveryLimit);
                var recovery = recoveryDeadline.Token;
                while (!recovery.IsCancellationRequested && ClipboardFormats.Granted(gate).Any)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), recovery);
                        current = await reattach(recovery);
                        if (current is null) break;
                        if (recovery.IsCancellationRequested || !ClipboardFormats.Granted(gate).Any)
                        {
                            Close(current);
                            current = null;
                            break;
                        }
                        Volatile.Write(ref recovering, 0);
                        diagnostic("clipboard_rich_recovered");
                        break;
                    }
                    catch (OperationCanceledException) when (recovery.IsCancellationRequested) { break; }
                    catch (Exception error) when (!recovery.IsCancellationRequested &&
                        error is IOException or SocketException or OperationCanceledException)
                    {
                        diagnostic($"clipboard_rich_recovery_retry error_type={error.GetType().Name}");
                        delaySeconds = Math.Min(delaySeconds * 2, 15);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested)
                diagnostic($"clipboard_rich_disabled stage=transport error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
        }
        finally
        {
            Volatile.Write(ref recovering, 0);
            fileFallback.TrySetResult(false);
            updates.Writer.TryComplete();
            if (!parent.IsCancellationRequested) SessionCapabilities.RevokeClipboard(gate);
        }
    }

    ClipboardContentUpdate PrepareImageOffer(ClipboardContentUpdate update, long version)
    {
        lock (imageLock)
        {
            if (update.Content.Png is not { } png)
            {
                offeredImage = null;
                return update;
            }
            Guid id = Guid.NewGuid();
            offeredImage = (id, version, png);
            return update with { Content = update.Content with { Png = null, ImageOffer = id } };
        }
    }

    byte[]? CurrentImage(Guid id)
    {
        if (!gate.Allows(SessionCapabilities.ClipboardImage)) return null;
        lock (imageLock)
            return offeredImage is { } image && image.Id == id && sourceIsCurrent?.Invoke(image.Version) == true ? image.Bytes : null;
    }

    static void Close(Stream stream)
    {
        try { stream.Dispose(); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    async Task RunTransport(Stream stream, ClipboardContentSynchronizer worker, CancellationToken parentToken)
    {
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        using var close = transport.Token.Register(() => Close(stream));
        var ct = transport.Token;
        var receiver = new ClipboardContentReceiver(gate, worker.ReceivePrepared);
        bool heartbeat = reattach is not null;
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
                    !gate.Allows(SessionCapabilities.ClipboardImage))
                    update = update with { Content = new(Clear: true) };
                await ClipboardContentWire.Write(stream, update, ++outgoingSequence, ct);
            }
            finally { writer.Release(); }
        }

        async Task<byte[]?> RequestImage(Guid id)
        {
            if (!gate.Allows(SessionCapabilities.ClipboardImage)) return null;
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
                return pendingImage is { } request && request.Id == id && gate.Allows(SessionCapabilities.ClipboardImage);
        }

        if (delayedImages) Volatile.Write(ref pullImage, RequestImage);
        var read = Task.Run(async () =>
        {
            long sequence = 0;
            Guid lastServed = Guid.Empty;
            int servedAttempts = 0;
            while (!ct.IsCancellationRequested)
            {
                var frame = await ClipboardContentWire.ReadFrame(stream, heartbeat, ct, delayedImages: delayedImages, acceptsImageResponse: AcceptsImageResponse);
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
                                request.Answer.TrySetResult(gate.Allows(SessionCapabilities.ClipboardImage) ? update.Content.Png : null);
                    }
                    continue;
                }
                if (update.Content.Files is not null && !receiveFiles) throw new InvalidDataException("File intent direction rejected");
                if (update.Content.Files is not null && filesInitiallyGranted && !ClipboardFormats.Granted(gate).Files) continue;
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
                    if (!await updates.Reader.WaitToReadAsync(idle.Token)) break;
                }
                catch (OperationCanceledException) when (heartbeat && !ct.IsCancellationRequested)
                {
                    await Send(null);
                    continue;
                }
                if (!ct.IsCancellationRequested && updates.Reader.TryRead(out var update) && ClipboardFormats.Granted(gate).Allows(update.Content))
                    await Send(update);
            }
        });
        try { await await Task.WhenAny(read, write, worker.Completion); }
        finally
        {
            Volatile.Write(ref pullImage, null);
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
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Stop();
        await Completion;
        stop.Dispose();
    }
}
