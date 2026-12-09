namespace RelaxDesk.Core.Input;

public sealed class PressedInputs
{
    private readonly List<int> _held = [];
    public bool Contains(int code) => _held.Contains(code);
    public void Update(int code, bool up)
    {
        if (code is <= 0 or >= 258) return;
        if (up) _held.Remove(code); else if (!_held.Contains(code)) _held.Add(code);
    }
    public int[] ReleaseAll()
    {
        int[] result = _held.AsEnumerable().Reverse().ToArray(); _held.Clear(); return result;
    }
    public int[] ReleaseButtons()
    {
        int[] result = _held.Where(code => code is 256 or 257).Reverse().ToArray();
        foreach (int code in result) _held.Remove(code); return result;
    }
}
