using RelaxDesk.Core.Input;

namespace RelaxDesk.Windows.Capture;

// Only managed metadata is handed to the pointer worker. The capture backend
// owns its native textures and never mutates a published shape byte array.
public readonly record struct PointerObservation(
    CaptureMetadata? Metadata, long Generation, long Epoch, string Source, bool? SyntheticVisible = null);

public sealed class PointerObservationReader
{
    private readonly Func<bool> _query;
    private readonly PointerSyncTracker _tracker;
    private Task<bool>? _pending;
    private long _epoch = -1, _queryEpoch;
    private bool _visible = true;

    public PointerObservationReader(Func<bool>? query = null)
    {
        _query = query ?? PointerSyncTracker.QueryGlobalCursorShowing;
        _tracker = new PointerSyncTracker(() => _visible);
    }

    // Single reader. Never queue multiple native queries behind a blocked one.
    public async ValueTask<RemotePointerUpdate?> Read(PointerObservation item, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_epoch != item.Epoch)
        {
            _epoch = item.Epoch;
            _visible = true;
            _tracker.Invalidate();
        }
        if (item.Source == "wgc-win32") return _tracker.ObserveWgc(item.Metadata, item.Generation);
        if (item.Metadata is not { } metadata) return _tracker.ResetToDefault(item.Generation);
        if (item.SyntheticVisible is bool visible) _visible = visible;
        else if (item.Source == "dxgi" && metadata.PointerType != CaptureMetadata.HostManagedPointer &&
                 (!metadata.PointerVisible || metadata.PointerShape.Length == 0))
        {
            if (_pending is null)
            {
                _queryEpoch = item.Epoch;
                _pending = Task.Run(_query, CancellationToken.None);
            }
            try
            {
                bool value = await _pending.WaitAsync(TimeSpan.FromMilliseconds(50), cancellation).ConfigureAwait(false);
                if (_queryEpoch == item.Epoch) _visible = value;
                _pending = null;
            }
            catch (TimeoutException) { /* keep last visibility, video continues independently */ }
        }
        return _tracker.Observe(metadata, item.Generation, item.Source is "dxgi" or "synthetic");
    }
}
