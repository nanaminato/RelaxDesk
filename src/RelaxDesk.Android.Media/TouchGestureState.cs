namespace RelaxDesk.Mobile.Media;

/// <summary>Tracks button ownership across single/multiple pointer transitions.</summary>
public sealed class TouchGestureState
{
    public const int LongPressMilliseconds = 420;
    public const int PairTapMilliseconds = 400;
    public const float LongPressSlopMultiplier = 1.25f;
    public const float PairTapSlopMultiplier = 1.75f;

    (float X, float Y) firstStart, secondStart;
    long? secondTapStart;

    public bool DirectPending { get; private set; }
    public bool DirectButtonDown { get; private set; }
    public bool LongPressFired { get; private set; }
    public bool MultiplePointers { get; private set; }
    public bool Pinching { get; private set; }

    public void BeginDirectPending()
    {
        DirectPending = true;
        DirectButtonDown = false;
        LongPressFired = false;
    }

    public bool CommitDirectDrag()
    {
        if (!DirectPending || DirectButtonDown || LongPressFired || MultiplePointers)
            return false;
        DirectPending = false;
        DirectButtonDown = true;
        return true;
    }

    public bool ConsumeDirectTap()
    {
        if (!DirectPending || DirectButtonDown || LongPressFired || MultiplePointers)
            return false;
        DirectPending = false;
        return true;
    }

    public bool TryFireLongPress()
    {
        if (MultiplePointers || DirectButtonDown || LongPressFired)
            return false;
        DirectPending = false;
        LongPressFired = true;
        return true;
    }

    public void BeginDirect()
    {
        DirectPending = false;
        DirectButtonDown = true;
    }

    public bool EnterMultiplePointers()
    {
        MultiplePointers = true;
        DirectPending = false;
        return ReleaseDirect();
    }

    public void BeginPair(bool rightTapEligible, long eventTime,
        (float X, float Y) first, (float X, float Y) second)
    {
        firstStart = first;
        secondStart = second;
        secondTapStart = rightTapEligible ? eventTime : null;
        Pinching = !rightTapEligible;
    }

    public bool MovePair((float X, float Y) first, (float X, float Y) second, float slop)
    {
        float pairSlop = slop * PairTapSlopMultiplier;
        if (secondTapStart.HasValue && PairMoved(first, second, pairSlop))
        {
            secondTapStart = null;
            Pinching = true;
        }
        return Pinching;
    }

    public bool EndPair(long eventTime, (float X, float Y) first, (float X, float Y) second, float slop)
    {
        float pairSlop = slop * PairTapSlopMultiplier;
        bool rightClick = secondTapStart is long start &&
            eventTime - start <= PairTapMilliseconds && !PairMoved(first, second, pairSlop);
        CancelPair();
        return rightClick;
    }

    public void CancelPair()
    {
        secondTapStart = null;
        Pinching = false;
    }

    bool PairMoved((float X, float Y) first, (float X, float Y) second, float slop) =>
        Moved(firstStart, first, slop) || Moved(secondStart, second, slop);

    public static bool Moved((float X, float Y) start, (float X, float Y) end, float slop)
    {
        float dx = end.X - start.X, dy = end.Y - start.Y;
        return dx * dx + dy * dy > slop * slop;
    }

    public bool ReleaseDirect()
    {
        bool release = DirectButtonDown;
        DirectButtonDown = false;
        return release;
    }

    public void Reset()
    {
        DirectPending = false;
        DirectButtonDown = false;
        LongPressFired = false;
        MultiplePointers = false;
        CancelPair();
    }
}
