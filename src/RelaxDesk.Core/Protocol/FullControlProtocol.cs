using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Protocol;

public static class FullControlProtocol
{
    public const string SignInDeflate = "signin-deflate-v1";
    public const string PasswordRequest = "password-login-v6";
    public const string InvalidAddressPolicy = "admission-address-policy-invalid-v6";
    public const string UpdateRequired = "admission-update-required-v6";
    public const string PasswordRejected = "password-rejected-v5";
    public const string Request = "full-control-request-v5";
    public const string PinnedRequest = "full-control-hello-v5";
    public const string Approved = "full-control-approved-v5";
    public const string InputUnavailable = "full-control-input-unavailable-v5";
    public const string DeviceChallenge = "device-challenge-v5";
    public const string DeviceProof = "device-proof-v5";
    public const string LockedConsoleChallenge = "locked-console-challenge-v1";
    public const string LockedConsoleProof = "locked-console-proof-v1";
    public const string LockedConsoleUnsupported = "locked-console-attach-unsupported-v1";
    public const string LockedConsoleOccupied = "locked-console-occupied-v1";

    public static void RequireCurrent(Packet packet, bool lockedConsole = false)
    {
        if (IsRequest(packet.Kind) || packet.Kind == PasswordRequest)
            _ = Connection.AddressPreference.Parse(packet.AddressFamilyPreference);
        else if (packet.AddressFamilyPreference is not null)
            throw new InvalidDataException("Unexpected address preference");
        if (packet.EndAfterSignIn && (packet.Kind != Approved || !lockedConsole || packet.SignInGrant is null))
            throw new InvalidDataException("Invalid sign-in termination");
        if (packet.SignInGrant is { } grant && (grant == Guid.Empty ||
            packet.Kind != Approved && (packet.Kind != PasswordRequest || !packet.ReconnectOnly || packet.RdpTakeover)))
            throw new InvalidDataException("Invalid sign-in grant binding");
        if (lockedConsole)
        {
            if (SessionCapabilities.Validate(packet.Features).Length != 0)
                throw new InvalidDataException("Locked console session cannot grant additional features");
        }
        else SessionCapabilities.RequireAll(packet.Features);
        if(packet.InputVersion!=InputProtocol.Version||packet.DisplayVersion!=DisplayProtocol.TopologyVersion||packet.VideoVersion!=VideoSettingsProtocol.Version)
            throw new InvalidDataException("Unsupported session profile; update both endpoints");
    }
    public static bool IsRequest(string kind) => kind is Request or PinnedRequest;
}
