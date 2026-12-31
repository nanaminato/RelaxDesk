using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.Smoke.Display;

internal static class HostResolutionSmoke
{
    private static void Require(bool ok, string operation)
    {
        if (!ok) throw new InvalidOperationException("Resolution test failed: " + operation);
    }

    private sealed class FakeModes : IResolutionModes
    {
        internal DisplayInfo Monitor = new("left", new(-1920, 0, 1920, 1080), 0, 144, 144, false, true, new string('B', 64));
        internal bool Fail;
        internal int Writes;
        public DisplayInfo[] ReadTopology() =>
            [new("main", new(0, 0, 1920, 1080), 0, 96, 96, true, false, new string('A', 64)), Monitor];
        public DesktopSize[] Available(DisplayInfo display) => [new(1920, 1080), new(1600, 900), new(1280, 720)];
        public bool Apply(DisplayInfo display, DesktopSize size, bool restoring)
        {
            if (Fail) return false;
            Writes++;
            Monitor = Monitor with { Bounds = Monitor.Bounds with { Width = size.Width, Height = size.Height } };
            return true;
        }
    }

    internal static async Task Contracts()
    {
        var system = new FakeModes();
        var lease = new HostResolutionLease(system);
        DisplaySessionInfo State(long generation) => new(system.ReadTopology(), ["left"], "left", generation);
        var initial = lease.Advertise(State(1));
        var menu = initial.Resolution!;
        var small = new DesktopSize(1280, 720);
        var request = menu.Change(small, 1, 1);
        using var wire = new MemoryStream();
        await Wire.Write(wire, new("display-topology-v2", DisplayState: initial));
        await Wire.Write(wire, request);
        wire.Position = 0;
        var received = DisplayProtocol.Validate((await Wire.Read(wire)).DisplayState!);
        Require(received.Resolution!.Modes.SequenceEqual(menu.Modes) && await Wire.Read(wire) == request, "wire round trip");
        var gate = new AccessGate();
        Require(!gate.AcceptControl(request), "unauthorized");
        gate.Approve(inputVersion: 2, displayVersion: 2, allowInput: false);
        Require(!gate.AcceptControl(request), "input denied");
        gate.Approve(inputVersion: 2, displayVersion: 2);
        Require(!gate.AcceptControl(request with { Text = "extra" }) &&
            !gate.AcceptControl(request with { Width = 9000 }) && !gate.AcceptControl(request with { DisplayId = "all" }) &&
            gate.AcceptControl(request) && !gate.AcceptControl(request), "shape, sequence and replay");
        gate.RevokeInput();
        Require(!gate.AcceptControl(request with { Sequence = 2 }), "revoked");
        int suspended = 0;
        bool Apply(Packet packet) => lease.TryChange(initial, packet, () => true, () => suspended++);
        Require(!Apply(request with { DisplayId = "main" }) && !Apply(request with { DisplayGeneration = 2 }) &&
            !Apply(request with { Width = 1400 }) && suspended == 0, "scope, stale generation and unadvertised mode");
        Require(Apply(request) && suspended == 1 && system.Monitor.Bounds.Width == 1280, "change");
        Require(!Apply(request), "one change per generation");
        var next = lease.Advertise(State(2));
        Require(next.Resolution?.Original == new DesktopSize(1920, 1080), "original advertised");
        await Task.Delay(1050);
        Require(lease.TryChange(next, next.Resolution!.Change(new(1600, 900), 2, 2), () => true, () => suspended++), "second change");
        Require(lease.Restore() && lease.Restore() && system.Writes == 3 && system.Monitor == initial.Displays[1],
            "restore first mode exactly once with negative coordinates, DPI and HDR");
        foreach (string scenario in new[] { "replacement", "renamed", "local", "driver", "revoked", "release" })
        {
            system = new FakeModes();
            lease = new HostResolutionLease(system);
            initial = lease.Advertise(State(1));
            if (scenario == "release")
            {
                try
                {
                    lease.TryChange(initial, request, () => true, () => throw new IOException("input release"));
                    throw new InvalidOperationException("Input release error suppressed");
                }
                catch (IOException error) when (error.Message == "input release") { }
                Require(lease.Restore() && system.Writes == 0, scenario);
                continue;
            }
            if (scenario == "revoked")
            {
                bool authorized = true;
                Require(!lease.TryChange(initial, request, () => authorized, () => authorized = false) &&
                    lease.Restore() && system.Writes == 0, scenario);
                continue;
            }
            Require(Apply(request), scenario);
            switch (scenario)
            {
                case "replacement": system.Monitor = system.Monitor with { Identity = new string('C', 64) }; break;
                case "renamed": system.Monitor = system.Monitor with { Id = "new-name" }; break;
                case "local": system.Monitor = system.Monitor with { Bounds = new(-1600, 0, 1600, 900) }; break;
                case "driver": system.Fail = true; break;
            }
            bool renamed = scenario == "renamed";
            Require(lease.Restore() == renamed && system.Writes == (renamed ? 2 : 1), scenario + " restore");
        }
        Console.WriteLine("PASS resolution protocol, authorization, repeat changes, restore, hot-plug and local override");
    }

    internal static void Probe(bool apply)
    {
        var system = new WindowsResolutionModes();
        var screens = system.ReadTopology();
        var primary = screens.Single(d => d.Primary);
        var initial = new DisplaySessionInfo(screens, [primary.Id], primary.Id, 1);
        var lease = new HostResolutionLease(system);
        var menu = lease.Advertise(initial).Resolution;
        Console.WriteLine($"console={WindowsResolutionModes.InteractiveConsole()} screens={screens.Length} primary={primary.Bounds.Width}x{primary.Bounds.Height} modes={string.Join(", ", menu?.Modes.Select(m => m.ToString()) ?? [])}");
        if (!apply) return;
        Require(screens.Length == 1 && WindowsResolutionModes.InteractiveConsole(), "requires one unlocked console screen");
        var size = menu!.Modes.First(m => m.Width < primary.Bounds.Width && m.Height < primary.Bounds.Height &&
            m.Width >= 1024 && m.Width * primary.Bounds.Height == primary.Bounds.Width * m.Height);
        try
        {
            Require(lease.TryChange(initial, menu.Change(size, 1, 1), WindowsResolutionModes.InteractiveConsole, () => { }), "native change");
            Thread.Sleep(1200);
            var current = system.ReadTopology().Single();
            Require(current.Identity == primary.Identity && current.Bounds.Width == size.Width && current.Bounds.Height == size.Height, "readback");
            Console.WriteLine($"PASS native change to {size}");
        }
        finally { Require(lease.Restore(), "native restoration"); }
        Require(DisplayTopologyAuthorization.Same(screens, system.ReadTopology()), "original layout");
        Console.WriteLine("PASS original resolution and layout restored");
    }
}
