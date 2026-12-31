using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Display;

public sealed record DesktopSize(int Width, int Height)
{
    public override string ToString() => $"{Width} × {Height}";
    public bool Fits() => Width is >= 320 and <= 8192 && Height is >= 320 and <= 8192 &&
        (long)Width * Height <= DisplayTopology.MaximumFramePixels && Width % 2 == 0 && Height % 2 == 0;
}

public sealed record HostResolutionMenu(string DisplayId, DesktopSize[] Modes, DesktopSize? Original = null)
{
    public const string Request = "host-resolution-v1";
    public const string Failed = "host-resolution-failed-v1";
    public const int MaximumModes = 64;

    public static DisplayInfo? Target(DisplaySessionInfo state)
    {
        if (state.Unavailable) return null;
        var target = state.Displays.SingleOrDefault(d => state.Selected == "all" ? d.Primary : d.Id == state.Selected);
        return target?.Identity != null && state.Allowed.Contains(target.Id) &&
            state.Displays.Count(d => d.Identity == target.Identity) == 1 ? target : null;
    }

    public HostResolutionMenu Validate(DisplaySessionInfo state)
    {
        if (Target(state) is not { } target || target.Id != DisplayId || Modes is not { Length: > 0 and <= MaximumModes } ||
            Modes.Any(size => size is null || !size.Fits()) || Modes.Distinct().Count() != Modes.Length ||
            Original != null && !Modes.Contains(Original))
            throw new InvalidDataException("Invalid host resolution menu");
        return this with { Modes = Modes.ToArray() };
    }

    public static bool ValidRequest(Packet packet) =>
        packet.Kind == Request && packet.Sequence > 0 && packet.DisplayGeneration is >= 1 and < 1_000_000 &&
        packet.DisplayId is { Length: > 0 and <= 32 } and not "all" && !packet.DisplayId.Any(char.IsControl) &&
        new DesktopSize(packet.Width, packet.Height).Fits() &&
        packet == new Packet(Request, packet.Sequence, packet.Width, packet.Height,
            DisplayId: packet.DisplayId, DisplayGeneration: packet.DisplayGeneration);

    public Packet Change(DesktopSize size, long generation, long sequence = 0)
    {
        if (!Modes.Contains(size)) throw new ArgumentException("Mode was not offered");
        return new(Request, sequence, size.Width, size.Height, DisplayId: DisplayId, DisplayGeneration: generation);
    }
}
