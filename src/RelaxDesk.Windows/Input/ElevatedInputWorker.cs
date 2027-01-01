using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

public static class ElevatedInputWorker
{
    // Call only after the local IPC endpoint has authenticated its peer.
    public static async Task Run(Stream channel, Guid grant, Func<WindowsDisplaySelection> display,
        CancellationToken revocation, bool serviceInput = false)
    {
        if (serviceInput) WindowsInputPrivilege.EnsureSystemInputProcess();
        else WindowsInputPrivilege.EnsureElevatedProcess();
        WindowsSessionAccess.EnsureAllowed();
        var selection = display();
        using var inputThread = new InputDesktopThread();
        WindowsInputSession? input = null;
        inputThread.Invoke(() => input = new WindowsInputSession(() => selection, cachePointerGeometry: true));
        try
        {
            await WhileSessionAvailable(revocation, async lifetime =>
            {
                using (var readyDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
                {
                    readyDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Wire.Write(channel, new(AdminInputChannel.Ready, Origin: grant.ToString("N"),
                        Capabilities: [TextInjectionProtocol.Capability]), readyDeadline.Token);
                }
                await AdminInputChannel.Run(channel, grant,
                    command => inputThread.Invoke(() =>
                    {
                        if (command.Kind == "text") input!.TryInjectOrdinary(command);
                        else input!.Inject(command);
                    }),
                    () => inputThread.Invoke(() => input!.ReleaseAll()), lifetime,
                    device => inputThread.Invoke(() =>
                    {
                        var next = selection.Device == device
                            ? selection.RefreshInputGeometry(WindowsDisplays.Enumerate(false, true))
                            : selection.Select(device);
                        next.EnsureCurrent();
                        selection = next;
                    }));
            }, lifetime => WindowsSessionAccess.Watch(lifetime));
        }
        finally { inputThread.Invoke(() => input!.Dispose()); }
    }

    internal static async Task WhileSessionAvailable(CancellationToken revocation,
        Func<CancellationToken, Task> commands, Func<CancellationToken, Task> watch)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(revocation);
        Task eligibility = watch(lifetime.Token);
        if (eligibility.IsCompleted) { await eligibility; return; }
        Task input;
        try { input = commands(lifetime.Token); }
        catch
        {
            lifetime.Cancel();
            try { await eligibility; } catch (Exception) { }
            throw;
        }
        Task first = await Task.WhenAny(input, eligibility);
        try { await first; }
        finally
        {
            lifetime.Cancel();
            try { await (first == input ? eligibility : input); }
            catch (Exception) { /* The first completion determines the outcome. */ }
        }
    }
}
