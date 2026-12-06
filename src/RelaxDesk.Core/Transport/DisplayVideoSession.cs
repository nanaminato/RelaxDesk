namespace RelaxDesk.Core;

// Owns the reliable streams for one authenticated session layout. Replace the
// scope when the layout changes so no old stream can be published afterward.
public sealed class DisplayVideoSession(DisplaySessionInfo layout, int? maximumVideoHeight = null) : IDisposable
{
    readonly DisplaySessionInfo layout = DisplayProtocol.Validate(layout, allowUnavailable: true);
    readonly object sync = new();
    readonly Dictionary<Stream, string?> streams = new(ReferenceEqualityComparer.Instance);
    bool closed;

    public Task<Attachment> Open(Stream stream, string displayId, CancellationToken cancellation) =>
        Attach(stream, displayId, () => DisplayVideoChannel.Open(stream, layout, displayId, maximumVideoHeight, cancellation));

    public Task<Attachment> Accept(Stream stream, CancellationToken cancellation) =>
        Attach(stream, null, () => DisplayVideoChannel.Accept(stream, layout, maximumVideoHeight, cancellation));

    async Task<Attachment> Attach(Stream stream, string? displayId, Func<Task<DisplayVideoChannel>> bind)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (displayId is not null && streams.ContainsValue(displayId))
                throw new InvalidDataException("A video stream is already bound to this display");
            if (streams.Count >= DisplayTopology.MaximumDisplays || !streams.TryAdd(stream, displayId))
                throw new InvalidOperationException("No independent display attachment slot");
        }
        try
        {
            var channel = await bind().ConfigureAwait(false);
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (displayId is null && streams.ContainsValue(channel.DisplayId))
                    throw new InvalidDataException("A video stream is already bound to this display");
                streams[stream] = channel.DisplayId;
                return new(this, stream, channel);
            }
        }
        catch
        {
            Remove(stream);
            throw;
        }
    }

    void Remove(Stream stream)
    {
        lock (sync)
            if (!streams.Remove(stream)) return;
        stream.Dispose();
    }

    public void Dispose()
    {
        Stream[] detached;
        lock (sync)
        {
            if (closed) return;
            closed = true;
            detached = streams.Keys.ToArray();
            streams.Clear();
        }
        List<Exception>? errors = null;
        foreach (var stream in detached)
        {
            try { stream.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException("Failed to close display video streams", errors);
    }

    public sealed class Attachment : IDisposable
    {
        readonly DisplayVideoSession owner;
        readonly Stream stream;
        public DisplayVideoChannel Channel { get; }

        internal Attachment(DisplayVideoSession owner, Stream stream, DisplayVideoChannel channel)
        {
            this.owner = owner;
            this.stream = stream;
            Channel = channel;
        }

        public void Dispose() => owner.Remove(stream);
    }
}
