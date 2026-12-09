using System.Runtime.CompilerServices;

namespace RelaxDesk.Core.Protocol;

// Keep key/button/control ordering. Only adjacent absolute pointer moves may
// be replaced. Never evict a move preceding a click: it establishes its position.
public sealed class OutgoingControlQueue(int capacity = 256, TimeProvider? clock = null)
{
    private readonly record struct Entry(Packet Packet, long Timestamp);

    private readonly Entry[] _packets = new Entry[capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity))];
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _available = new(0);
    private int _head, _count;
    private long _coalescedMoves;
    public OutgoingControlQueue Writer => this;
    public OutgoingControlQueue Reader => this;
    public int Depth { get { lock (_sync) return _count; } }
    public long CoalescedMoves => Interlocked.Read(ref _coalescedMoves);
    private static bool IsMove(Packet packet) => packet.Kind == "input" && packet.Code == 0||packet.Kind=="input-v2"&&packet.Input?.Kind=="move";
    public bool TryWrite(Packet packet)
    {
        lock (_sync)
        {
            int tail = (_head + _count) % _packets.Length;
            if (_count != 0 && IsMove(packet))
            {
                int previousIndex = tail == 0 ? _packets.Length - 1 : tail - 1;
                var previous = _packets[previousIndex].Packet;
                if (IsMove(previous) && previous.Kind == packet.Kind && previous.DisplayGeneration == packet.DisplayGeneration &&
                    previous.DisplayId == packet.DisplayId)
                {
                    _packets[previousIndex] = new(packet, _time.GetTimestamp());
                    Interlocked.Increment(ref _coalescedMoves);
                    return true;
                }
            }
            if (_count == _packets.Length) return false;
            _packets[tail] = new(packet, _time.GetTimestamp());
            _count++;
            _available.Release();
            return true;
        }
    }
    public bool TryRead(out Packet? packet)
    {
        lock (_sync)
        {
            if (!_available.Wait(0)) { packet = null; return false; }
            packet = Take().Packet; return true;
        }
    }
    public async IAsyncEnumerable<Packet> ReadAllAsync([EnumeratorCancellation] CancellationToken ct, Action<Packet, double>? sample = null)
    {
        while (true)
        {
            await _available.WaitAsync(ct);
            Entry entry;
            lock (_sync) entry = Take();
            sample?.Invoke(entry.Packet, _time.GetElapsedTime(entry.Timestamp).TotalMilliseconds);
            yield return entry.Packet;
        }
    }

    private Entry Take()
    {
        Entry packet = _packets[_head];
        _packets[_head] = default;
        _head = (_head + 1) % _packets.Length;
        _count--;
        return packet;
    }
}
