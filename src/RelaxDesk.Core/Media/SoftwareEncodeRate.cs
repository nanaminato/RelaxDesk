namespace RelaxDesk.Core;

// Leave headroom for capture, control and audio when CPU encoding is saturated.
public sealed class SoftwareEncodeRate
{
    const int WindowFrames = 8;
    int samples;
    double milliseconds;
    public int Limit { get; private set; } = 144;

    public bool Observe(double elapsedMilliseconds)
    {
        if (!double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds <= 0) return false;
        milliseconds += elapsedMilliseconds;
        if (++samples < WindowFrames) return false;

        int capacity = (int)Math.Clamp(Math.Floor(850d * samples / milliseconds), 5, 144);
        samples = 0;
        milliseconds = 0;
        int next = Limit;
        if (capacity < Limit * .9) next = capacity;
        else if (capacity > Limit * 1.1) next = Math.Min(capacity, Limit + Math.Max(1, Limit / 4));
        bool changed = next != Limit;
        Limit = next;
        return changed;
    }

    public void Reset()
    {
        samples = 0;
        milliseconds = 0;
        Limit = 144;
    }
}
