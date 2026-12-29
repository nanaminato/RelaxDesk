using System.Collections.Concurrent;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

// Shared by the Windows test driver and the isolated Android probe APK.
internal static class RelayPathProbe
{
    internal static async Task<SessionPaths> Exercise(SessionClient client, MediaFrame frame, string name,
        SessionPath tcp, bool ice, bool expectControl, bool expectVideo, ConcurrentQueue<string> log, CancellationToken token)
    {
        if (client.SupportsQuicRecovery)
        {
            var data = client.Data;
            var audio = client.AudioData;
            var clipboard = client.ClipboardData;
            async Task<Packet> ReadOffer()
            {
                Packet packet;
                do { packet = await client.ReadControl(token); }
                while (packet.Kind is not (QuicRecoveryProtocol.OfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind));
                return packet;
            }
            var pending = ReadOffer();
            while (!pending.IsCompleted) frame = await client.Video.Read(token);
            var offer = await pending;
            if (offer.Kind != (ice ? QuicRecoveryProtocol.IceOfferKind : QuicRecoveryProtocol.OfferKind))
                throw new IOException("Unexpected recovery path");
            await using var files = new FileTransferClient(data!, token, maximumBytesPerSecond: 256 * 1024);
            using var payload = new MemoryStream(RandomNumberGenerator.GetBytes(256 * 1024));
            var upload = files.Upload(Guid.NewGuid().ToString("N") + ".bin", payload, false, token);
            var description = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = client.ProbeQuicRecovery(offer, token, description.SetResult);
            if (ice)
            {
                await Task.WhenAny(probe, description.Task);
                if (!description.Task.IsCompleted)
                {
                    await probe;
                    throw new IOException("ICE probe did not supply its description");
                }
                await client.WriteControl(await description.Task, token);
            }
            var result = await probe;
            if ((result.Width > 0) != expectVideo || (result.Code == 1) != expectControl || client.ControlUsesQuic)
                throw new IOException($"Unexpected probe {name} budget={result.Width} control={result.Code}: {string.Join(" | ", log)}");
            await client.WriteControl(result, token);
            do
            {
                frame = await client.Video.Read(token);
                client.ConfirmVideoPath(frame);
            } while (expectVideo && client.ReadConfirmedPaths()?.Video == tcp);
            if (client.TakeRecoveredControlReady() is { } ready) await client.WriteControl(ready, token);
            await upload;
            if (client.Data != data || client.AudioData != audio || client.ClipboardData != clipboard ||
                client.FileUsesQuic || client.AudioUsesQuic || client.ClipboardUsesQuic)
                throw new IOException("Recovery disturbed attachments or overlapped probes");
        }

        // Pump both directions through the existing commit handshake.
        async Task ReadPong(long id)
        {
            while (await client.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != id) { }
        }
        long sequence = 2;
        do
        {
            var reading = ReadPong(++sequence);
            await client.WriteControl(new("ping-v2", sequence), token);
            await reading;
        } while (expectControl && !client.ControlUsesQuic);
        await client.WriteControl(InputProtocol.Encode(new("move"), ++sequence, frame.DisplayGeneration), token);
        await client.WriteControl(new("ping-v2", ++sequence), token);
        while (await client.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != sequence) { }
        var final = client.ReadConfirmedPaths();
        if (final?.Control != (expectControl ? SessionPath.DirectQuic : tcp) ||
            final?.Video != (expectVideo ? ice ? SessionPath.PeerQuic : SessionPath.DirectQuic : tcp) ||
            expectControl != log.Any(s => s.Contains("quic_control_recovery result=committed")))
            throw new IOException($"Wrong path after recovery {name}: {final}");
        return final.Value;
    }
}
