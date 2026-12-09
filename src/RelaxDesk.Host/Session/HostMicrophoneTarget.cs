using System.ComponentModel;
using System.Security;
using System.Security.Principal;
using RelaxDesk.Core.Audio;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Host.Session;

internal static class HostMicrophoneTarget
{
    public static MicrophoneScope? Resolve(Guid controlSession, WindowsSessionSnapshot original)
    {
        if (controlSession == Guid.Empty) return null;
        try
        {
            var current = WindowsSessionAccess.Read();
            if (!AllowsCapture(original, current) || current.SessionId is not { } session)
                return null;
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (identity.ImpersonationLevel != TokenImpersonationLevel.None ||
                identity.IsSystem || identity.User is not { } user)
                return null;
            var token = identity.AccessToken;
            if (LocalAgentPipe.ReadTokenSessionId(token) != session) return null;
            var scope = new MicrophoneScope(controlSession, session, user.Value,
                LocalAgentPipe.ReadAuthenticationId(token));
            return scope.LogonId != 0 ? scope : null;
        }
        catch (Exception error) when (error is SecurityException or Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool AllowsCapture(WindowsSessionSnapshot original, WindowsSessionSnapshot current) =>
        original.Denial is null && current.Denial is null &&
        current.SessionChangeFrom(original) is null &&
        current.SessionId is > 0 and < uint.MaxValue &&
        original is { Locked: false, ThreadDesktop: "Default", InputDesktop: "Default" } &&
        current is { Locked: false, ThreadDesktop: "Default", InputDesktop: "Default" };
}
