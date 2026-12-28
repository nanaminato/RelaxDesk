namespace RelaxDesk.Core.Rendezvous;

public static class RelayUdpProtocol
{
    public const string TicketPath = "/v1/relay/media/ticket";
    public const string ConfirmPath = "/v1/relay/media/confirm";
    public const string RevokePath = "/v1/relay/media/revoke";
    public const byte Register = 1, Challenge = 2;
    public const int RegistrationBytes = 17, MinimumData = 21, MaximumData = 1232;
    public static readonly TimeSpan RegistrationLimit = TimeSpan.FromSeconds(6);
    public static bool ValidId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitUpper);
}

public sealed record RelayUdpRequest(long Sequence, int Exchange);
public sealed record RelayUdpTicket(string Ticket, int Port, long BytesPerSecond)
{
    public override string ToString() => nameof(RelayUdpTicket);
}
public sealed record RelayUdpConfirm(long Sequence, string Ticket, string Challenge)
{
    public override string ToString() => nameof(RelayUdpConfirm);
}
public sealed record RelayUdpCancel(long Sequence);
