using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Host.Session;

internal sealed record IncomingConnection(TcpClient? Socket, SslStream Stream, Packet First) : IDisposable
{
    public void Dispose()
    {
        try { Socket?.Dispose(); }
        finally { Stream.Dispose(); }
    }
}

// Only the exact channel kind + unguessable ticket from the current session can
// enter its attachment slot. A new control connection never consumes a slot.
internal sealed class AttachmentRouter
{
    private readonly object _sync = new();
    private readonly Dictionary<(string Kind, string Ticket), Slot> _slots = new();

    internal sealed class Slot(AttachmentRouter owner, string kind, string ticket,
        Packet? expected = null, SessionTicket? oneUse = null) : IDisposable
    {
        internal readonly TaskCompletionSource<IncomingConnection> Connection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool TryRoute(IncomingConnection connection) =>
            (expected is null || connection.First == expected) &&
            (oneUse is null || oneUse.Consume(connection.First.Text, DateTimeOffset.UtcNow)) &&
            Connection.TrySetResult(connection);

        private bool _closed, _detached;
        public void Detach()
        {
            lock (owner._sync)
            {
                if (_closed || _detached || !Connection.Task.IsCompletedSuccessfully)
                    throw new InvalidOperationException("No attachment to detach");
                _detached = true;
                owner._slots.Remove((kind, ticket));
            }
        }
        public Task<IncomingConnection> Read(CancellationToken ct) => Connection.Task.WaitAsync(ct);
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_closed) return;
                _closed = true;
                owner._slots.Remove((kind, ticket));
            }
            if (_detached) return;
            if (Connection.Task.IsCompletedSuccessfully) Connection.Task.Result.Dispose();
            else Connection.TrySetCanceled();
        }
    }

    public Slot Register(string kind, SessionTicket ticket) => Register(kind, ticket.Value);

    public Slot RegisterMicrophone(MicrophoneOffer offer) => Register(MicrophoneAttachment.BindKind, offer.Ticket);

    public Slot RegisterDisplayVideo(SessionTicket ticket, DisplaySessionInfo layout, string displayId)
    {
        if (!DisplayWindowLayout.CalculateIndependent(layout).Any(region => region.DisplayId == displayId))
            throw new InvalidDataException("Display video attachment is outside the session grant");
        var expected = DisplayVideoChannel.AttachmentBinding(ticket.Value, displayId, layout.Generation);
        return Register(expected.Kind, ticket.Value, expected, ticket);
    }

    private Slot Register(string kind, string ticket, Packet? expected = null, SessionTicket? oneUse = null)
    {
        lock (_sync)
        {
            Slot slot = new(this, kind, ticket, expected, oneUse);
            _slots.Add((kind, ticket), slot);
            return slot;
        }
    }

    public bool Route(IncomingConnection connection)
    {
        switch (connection.First.Kind)
        {
            case MicrophoneAttachment.BindKind when !MicrophoneAttachment.IsBinding(connection.First):
            case DirectControlMigration.BindKind when
                !DirectControlMigration.IsTicket(connection.First, DirectControlMigration.BindKind):
                return false;
        }

        if (connection.First.Text is not { Length: 64 } ticket) return false;
        lock (_sync)
            return _slots.TryGetValue((connection.First.Kind, ticket), out var slot)
                && slot.TryRoute(connection);
    }

    internal static bool IsAttachment(Packet packet) =>
        packet.Data is null && packet.Kind is ("media-v2" or TcpVideoFallbackProtocol.Bind or "data-v2" or "clipboard-v2" or "audio-v2" or
            "clipboard-pull-v1" or ClipboardRecoveryProtocol.BindKind or AudioRecoveryProtocol.BindKind or
            FileRecoveryProtocol.BindKind or DirectControlMigration.BindKind or MicrophoneAttachment.BindKind or
            DisplayVideoChannel.AttachmentKind);

    // The caller has already authorized the outer carrier for this session.
    // Preserve the inner Host TLS and attachment-ticket protocol on that carrier.
    public async Task<bool> RouteStream(Stream carrier, string expectedKind, X509Certificate2 certificate, CancellationToken cancellation)
    {
        var tls = new SslStream(carrier);
        bool routed = false;
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, cancellation);
            var binding = await Wire.Read(tls, cancellation, 8192);
            routed = IsAttachment(binding) && binding.Kind == expectedKind && Route(new(null, tls, binding));
            return routed;
        }
        finally
        {
            if (!routed) await tls.DisposeAsync();
        }
    }
}
