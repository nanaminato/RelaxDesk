using RelaxDesk.Core.Display;

namespace RelaxDesk.Core.Transport;

// Owns the reliable streams for one authenticated session layout. Replace the
// scope when the layout changes so no old stream can be published afterward.
public sealed class DisplayVideoSession(DisplaySessionInfo layout, int? maximumVideoHeight = null) : IDisposable
{
    private readonly DisplaySessionInfo _layout = DisplayProtocol.Validate(layout, allowUnavailable: true);
    private readonly object _sync = new();
    private readonly Dictionary<Stream, string?> _streams = new(ReferenceEqualityComparer.Instance);
    private bool _closed;

    public Task<Attachment> Open(Stream stream, string displayId, CancellationToken cancellation) =>
        Attach(stream, displayId, () => DisplayVideoChannel.Open(stream, _layout, displayId, maximumVideoHeight, cancellation));

    public Task<Attachment> Accept(Stream stream, CancellationToken cancellation) =>
        Attach(stream, null, () => DisplayVideoChannel.Accept(stream, _layout, maximumVideoHeight, cancellation));

    private async Task<Attachment> Attach(Stream stream, string? displayId, Func<Task<DisplayVideoChannel>> bind)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (displayId is not null && _streams.ContainsValue(displayId))
                throw new InvalidDataException("A video stream is already bound to this display");
            if (_streams.Count >= DisplayTopology.MaximumDisplays || !_streams.TryAdd(stream, displayId))
                throw new InvalidOperationException("No independent display attachment slot");
        }
        try
        {
            var channel = await bind().ConfigureAwait(false);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (displayId is null && _streams.ContainsValue(channel.DisplayId))
                    throw new InvalidDataException("A video stream is already bound to this display");
                _streams[stream] = channel.DisplayId;
                return new(this, stream, channel);
            }
        }
        catch
        {
            Remove(stream);
            throw;
        }
    }

    private void Remove(Stream stream)
    {
        lock (_sync)
            if (!_streams.Remove(stream)) return;
        stream.Dispose();
    }

    public void Dispose()
    {
        Stream[] detached;
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            detached = _streams.Keys.ToArray();
            _streams.Clear();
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
        private readonly DisplayVideoSession _owner;
        private readonly Stream _stream;
        public DisplayVideoChannel Channel { get; }

        internal Attachment(DisplayVideoSession owner, Stream stream, DisplayVideoChannel channel)
        {
            this._owner = owner;
            this._stream = stream;
            Channel = channel;
        }

        public void Dispose() => _owner.Remove(_stream);
    }
}
