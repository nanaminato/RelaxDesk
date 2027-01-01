#if WINDOWS
internal static class GuestDirectChecks
{
    public static Task Run() => RelaxDesk.Windows.Verification.GuestDirectChecks.Run();
}
#endif
