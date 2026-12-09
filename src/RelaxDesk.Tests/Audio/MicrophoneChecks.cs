using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Cryptography;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Session;
using RelaxDesk.Rendezvous;

namespace RelaxDesk.Tests.Audio;

internal static class MicrophoneChecks
{
    private sealed class TestClock : TimeProvider
    {
        public long Timestamp;
        public TimeSpan WallClockOffset;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Timestamp) + WallClockOffset;
    }

    private sealed class StalledFrame(byte[] prefix) : MemoryStream(prefix)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    public static async Task<int> Run()
    {
        int checks = 0;
        void Check(bool matched)
        {
            if (!matched) throw new InvalidOperationException($"Microphone check {checks + 1} failed");
            checks++;
        }
        var gate = new AccessGate();
        gate.Approve();
        Check(!gate.Accept(new("input", 1, MicrophoneFormat: MicrophoneProtocol.Format)));
        Check(!gate.Accept(new("input", 1, MicrophoneUnavailable: "driver-missing")));
        Check(!gate.AcceptControl(new("ping-v2", 1, MicrophoneFormat: MicrophoneProtocol.Format)));
        Check(!gate.AcceptControl(new("ping-v2", 1, MicrophoneUnavailable: "driver-missing")));
        Check(gate.AcceptControl(new("ping-v2", 1)));
        var bitrate = new MicrophoneBitrate();
        Check(bitrate.Observe(250) == MicrophoneProtocol.DefaultBitrate);
        Check(bitrate.Observe(250) == MicrophoneProtocol.DefaultBitrate);
        Check(bitrate.Observe(250) == 20_000);
        for (int i = 0; i < 7; i++) Check(bitrate.Observe(110) == 20_000);
        Check(bitrate.Observe(double.NaN) == 20_000);
        Check(bitrate.Observe(110) == MicrophoneProtocol.DefaultBitrate);
        Check(bitrate.Observe(100, senderBacklog: true) == MicrophoneProtocol.DefaultBitrate);
        Check(bitrate.Observe(100, senderBacklog: true) == MicrophoneProtocol.DefaultBitrate);
        Check(bitrate.Observe(100, senderBacklog: true) == 20_000);
        for (int i = 0; i < 7; i++) Check(bitrate.Observe(100) == 20_000);
        Check(bitrate.Observe(100, senderBacklog: true) == 20_000);
        for (int i = 0; i < 7; i++) Check(bitrate.Observe(100) == 20_000);
        Check(bitrate.Observe(100) == MicrophoneProtocol.DefaultBitrate);
        for (int i = 0; i < 2; i++) Check(bitrate.Observe(double.NaN, senderBacklog: true) == 32_000);
        for (int i = 0; i < 3; i++) Check(bitrate.Observe(100, senderBacklog: true) == 20_000);
        Check(bitrate.Observe(100, senderBacklog: true) == 16_000);
        for (int step = 0; step < 2; step++)
        {
            int before = bitrate.Current;
            for (int i = 0; i < 7; i++) Check(bitrate.Observe(100) == before);
            Check(bitrate.Observe(100) == (step == 0 ? 20_000 : 32_000));
        }
        Check(MicrophoneControl.IsRequest(new(MicrophoneControl.Start, 2), 1, 0));
        Check(!MicrophoneControl.IsRequest(new(MicrophoneControl.Start, 2), 2, 0));
        Check(!MicrophoneControl.IsRequest(new(MicrophoneControl.Start, 3), 2, 2));
        Check(MicrophoneControl.IsRequest(new(MicrophoneControl.Stop, 2), 2, 2));
        Check(!MicrophoneControl.IsRequest(new(MicrophoneControl.Stop, 1), 2, 2));
        Check(!MicrophoneControl.IsRequest(new(MicrophoneControl.Start, 2, Text: "sid"), 1, 0));
        string attachmentTicket = new('A', 64);
        Check(MicrophoneControl.IsOffer(new(MicrophoneControl.Offer, 2, Text: attachmentTicket), 2));
        Check(!MicrophoneControl.IsOffer(new(MicrophoneControl.Offer, 1, Text: attachmentTicket), 2));
        Check(!MicrophoneControl.IsOffer(new(MicrophoneControl.Offer, 2, Text: new string('Z', 64)), 2));
        Check(MicrophoneControl.IsStatus(new(MicrophoneControl.Status, 2, Text: "driver-missing"), 2));
        Check(MicrophoneControl.IsReply(new(MicrophoneControl.Status, 2, Text: "timed-out"), 2, true, false));
        Check(MicrophoneControl.IsReply(new(MicrophoneControl.Status, 2, Text: "driver-conflict"), 2, false, true));
        Check(MicrophoneControl.IsReply(new(MicrophoneControl.Status, 2, Text: "driver-status-unavailable"), 2, false, true));
        Check(MicrophoneControl.IsUnavailableReason("host-platform-unsupported"));
        Check(MicrophoneControl.IsReply(new(MicrophoneControl.Status, 2, Text: "host-platform-unsupported"), 2, false, true));
        Check(!MicrophoneControl.IsStatus(new(MicrophoneControl.Status, 2, Text: "arbitrary remote text"), 2));
        var diagnosis = new Packet(MicrophoneControl.Status, 2, Text: "driver-missing");
        var captureOffer = new Packet(MicrophoneControl.Offer, 2, Text: attachmentTicket);
        Check(MicrophoneControl.IsReply(diagnosis, 2, false, true));
        Check(MicrophoneControl.IsUnavailableReason("isolation-unavailable"));
        Check(MicrophoneControl.IsReply(diagnosis with { Text = "host-desktop-unavailable" }, 2, false, true));
        Check(MicrophoneControl.IsReply(diagnosis with { Text = "isolation-unavailable" }, 2, false, true));
        Check(!MicrophoneControl.IsReply(diagnosis, 1, false, true));
        Check(!MicrophoneControl.IsReply(diagnosis, 2, false, false));
        Check(!MicrophoneControl.IsReply(captureOffer, 2, false, true));
        Check(MicrophoneControl.IsReply(captureOffer, 2, true, false));
        var statusQuery = new Packet(MicrophoneControl.QueryStatus, 3);
        Check(MicrophoneControl.IsStatusQuery(statusQuery, 2));
        Check(!MicrophoneControl.IsStatusQuery(statusQuery, 3));
        Check(!MicrophoneControl.IsStatusQuery(statusQuery with { Text = "unexpected" }, 2));
        Check(!MicrophoneControl.IsRequest(statusQuery, 2, 0));
        Check(!MicrophoneControl.IsStatusQuery(new(MicrophoneControl.Start, 3), 2));
        Check(!MicrophoneProtocol.AcceptFormat(MicrophoneProtocol.Format, null));
        Check(MicrophoneProtocol.AcceptFormat(MicrophoneProtocol.Format, MicrophoneProtocol.Format));
        try { MicrophoneProtocol.AcceptFormat(null, MicrophoneProtocol.Format); Check(false); }
        catch (InvalidDataException) { Check(true); }
        try { MicrophoneProtocol.AcceptFormat(MicrophoneProtocol.Format, "pcm"); Check(false); }
        catch (InvalidDataException) { Check(true); }
        using var viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var relay = new RelayBroker(new TestClock(), new(65536, 65536,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(8), 1, 1, 1, 8));
        var host = relay.Join(relay.Authorize("test-host")!)!;
        var group = relay.StartSession(host.Id, DeviceIdentity.Export(viewerKey))!;
        RelayBroker.Tunnel? Open(SessionStreamKind kind, long sequence) =>
            relay.StartTunnel(group, kind, sequence, DeviceRelayProtocol.SignViewer(viewerKey, group, kind, sequence), out _);
        Check(Open(SessionStreamKind.Microphone, 1) is null);
        var control = Open(SessionStreamKind.Control, 1)!;
        var microphone = Open(SessionStreamKind.Microphone, 2)!;
        Check(relay.ClaimTunnel(microphone.Ticket, SessionStreamKind.Audio) is null);
        Check(ReferenceEquals(relay.ClaimTunnel(microphone.Ticket, SessionStreamKind.Microphone), microphone));
        Check(Open(SessionStreamKind.Microphone, 3) is null);
        relay.FinishTunnel(group, microphone);
        Check(Open(SessionStreamKind.Microphone, 2) is null);
        Check(Open(SessionStreamKind.Microphone, 3) is not null);
        relay.FinishTunnel(group, control);
        Check(Open(SessionStreamKind.Microphone, 4) is null);

        var attachmentAdmission = new MicrophoneAdmission();
        var attachmentTarget = new MicrophoneScope(Guid.NewGuid(), 2, "S-1-5-21-1-2-3-1001", 1234);
        var router = new AttachmentRouter();
        Task Receive(Stream stream, Func<bool> authorized, CancellationToken lifetime) =>
            throw new InvalidOperationException("Rejected attachment reached the audio receiver");

        using (var cancel = new CancellationTokenSource())
        {
            var offer = attachmentAdmission.Offer(attachmentTarget, true, true)!;
            try
            {
                await HostMicrophoneAttachment.Run(router, attachmentAdmission, offer, () => attachmentTarget,
                    (_, _) => cancel.CancelAsync(), Receive, cancel.Token);
                Check(false);
            }
            catch (OperationCanceledException) { Check(true); }
            using var cancelledStream = new SslStream(new MemoryStream());
            Check(!router.Route(new(null, cancelledStream, new(MicrophoneAttachment.BindKind, Text: offer.Ticket))));
        }

        var attachClock = new TestClock();
        var timeoutAdmission = new MicrophoneAdmission(attachClock);
        var timeoutOffer = timeoutAdmission.Offer(attachmentTarget, true, true)!;
        attachClock.Timestamp = 7950;
        try
        {
            await HostMicrophoneAttachment.Run(router, timeoutAdmission, timeoutOffer, () => attachmentTarget,
                (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct), Receive, CancellationToken.None);
            Check(false);
        }
        catch (TimeoutException) { Check(timeoutAdmission.Offer(attachmentTarget, true, true) is not null); }

        var changedOffer = attachmentAdmission.Offer(attachmentTarget, true, true)!;
        MicrophoneScope current = attachmentTarget;
        try
        {
            await HostMicrophoneAttachment.Run(router, attachmentAdmission, changedOffer, () => current,
                (ticket, _) =>
                {
                    using var unrelated = new SslStream(new MemoryStream());
                    Check(!router.Route(new(null, unrelated, new(MicrophoneAttachment.BindKind, Sequence: 1, Text: ticket))));
                    var stream = new SslStream(new MemoryStream());
                    var incoming = new IncomingConnection(null, stream, new(MicrophoneAttachment.BindKind, Text: ticket));
                    if (!router.Route(incoming))
                    {
                        incoming.Dispose();
                        throw new IOException("Microphone ticket was published before its route was registered");
                    }
                    current = attachmentTarget with { LogonId = attachmentTarget.LogonId + 1 };
                    return Task.CompletedTask;
                }, Receive, CancellationToken.None);
            Check(false);
        }
        catch (UnauthorizedAccessException) { Check(true); }
        Check(attachmentAdmission.Offer(attachmentTarget, true, true) is not null);

        var admissionClock = new TestClock();
        var failedConfirmAdmission = new MicrophoneAdmission(admissionClock);
        var failedConfirmOffer = failedConfirmAdmission.Offer(attachmentTarget, true, true)!;
        using (var canceledStream = new MemoryStream())
        {
            var canceled = new CancellationToken(canceled: true);
            try
            {
                await MicrophoneAttachment.Confirm(canceledStream, new(MicrophoneAttachment.BindKind, Text: failedConfirmOffer.Ticket),
                    failedConfirmAdmission, failedConfirmOffer, attachmentTarget, canceled);
                Check(false);
            }
            catch (OperationCanceledException error) when (error.CancellationToken == canceled) { Check(true); }
            Check(canceledStream.Length == 0 && failedConfirmAdmission.CanPublish(failedConfirmOffer, attachmentTarget));
        }
        using (var closedStream = new MemoryStream())
        {
            closedStream.Dispose();
            try
            {
                await MicrophoneAttachment.Confirm(closedStream, new(MicrophoneAttachment.BindKind, Text: failedConfirmOffer.Ticket),
                    failedConfirmAdmission, failedConfirmOffer, attachmentTarget, CancellationToken.None);
                Check(false);
            }
            catch (ObjectDisposedException) { Check(true); }
            Check(!failedConfirmAdmission.CanWrite(failedConfirmOffer, attachmentTarget));
            Check(failedConfirmAdmission.Offer(attachmentTarget, true, true) is null);
            Check(failedConfirmAdmission.Release(failedConfirmOffer));
        }
        var admission = new MicrophoneAdmission(admissionClock);
        var scope = new MicrophoneScope(Guid.NewGuid(), 2, "S-1-5-21-1-2-3-1001", 1234);
        Check(admission.Offer(scope, hostApproved: false, viewerStarted: true) is null);
        Check(admission.Offer(scope, hostApproved: true, viewerStarted: false) is null);
        var grant = admission.Offer(scope, hostApproved: true, viewerStarted: true)!;
        Check(admission.CanPublish(grant, scope));
        Check(!admission.CanWrite(grant, scope));
        Check(!admission.TryAttach(grant, scope with { ControlSession = Guid.NewGuid() }, grant.Ticket));
        Check(!admission.TryAttach(grant, scope with { WindowsSession = 3 }, grant.Ticket));
        Check(!admission.TryAttach(grant, scope with { LogonId = 1235 }, grant.Ticket));
        Check(!admission.TryAttach(grant, scope with { UserSid = "S-1-5-21-1-2-3-1002" }, grant.Ticket));
        Check(admission.TryAttach(grant, scope, grant.Ticket) && !admission.TryAttach(grant, scope, grant.Ticket));
        Check(!admission.CanPublish(grant, scope));
        Check(admission.CanWrite(grant, scope));
        Check(!admission.Release(grant));
        Check(!admission.CanWrite(grant, scope with { LogonId = 1235 }));
        Check(!admission.CanWrite(grant, scope) && !admission.TryAttach(grant, scope, grant.Ticket));
        Check(!admission.CanWrite(grant, scope) && admission.Offer(scope, true, true) is null);
        Check(admission.Release(grant));
        var replacement = admission.Offer(scope, true, true)!;
        Check(grant.Epoch != replacement.Epoch && !admission.TryAttach(grant, scope, grant.Ticket));
        admission.Revoke(grant);
        Check(!admission.Release(grant) && admission.CanPublish(replacement, scope));
        Check(!admission.TryAttach(replacement, scope, grant.Ticket));
        admissionClock.Timestamp += 8000;
        admissionClock.WallClockOffset = TimeSpan.FromHours(-1);
        Check(!admission.TryAttach(replacement, scope, replacement.Ticket));
        Check(!admission.CanPublish(replacement, scope));
        Check(admission.Release(replacement));
        var rollback = admission.Offer(scope, true, true)!;
        admissionClock.Timestamp--;
        Check(!admission.CanPublish(rollback, scope));
        admissionClock.Timestamp++;
        Check(!admission.TryAttach(rollback, scope, rollback.Ticket) && admission.Release(rollback));

        var first = new MicrophoneFrame(7, 120_000, [1, 2, 3]);
        using var stream = new MemoryStream();
        await MicrophoneProtocol.Write(stream, first with { Discontinuity = true });
        stream.Position = 0;
        var parsed = await MicrophoneProtocol.Read(stream);
        byte[] complete = stream.ToArray();
        using var reusedWrite = new MemoryStream();
        var writeBuffer = new byte[MicrophoneProtocol.HeaderBytes + MicrophoneProtocol.MaximumPacketBytes];
        Array.Fill(writeBuffer, (byte)0xCC);
        await MicrophoneProtocol.Write(reusedWrite, first with { Discontinuity = true }, writeBuffer, default);
        Check(reusedWrite.ToArray().SequenceEqual(complete) && writeBuffer[complete.Length] == 0xCC);
        reusedWrite.Position = 0;
        byte[] headerBuffer = new byte[MicrophoneProtocol.HeaderBytes + 1];
        headerBuffer[^1] = 0xCC;
        var reusedRead = await MicrophoneProtocol.Read(reusedWrite, headerBuffer, default);
        Array.Clear(headerBuffer, 0, MicrophoneProtocol.HeaderBytes);
        Check(reusedRead.Sequence == first.Sequence && reusedRead.Discontinuity &&
              reusedRead.Opus.SequenceEqual(first.Opus) && headerBuffer[^1] == 0xCC);
        var ownedBuffer = new MicrophoneJitterBuffer(prefill: 1);
        Check(ownedBuffer.PushOwned(reusedRead));
        Check(ownedBuffer.Take(out var owned) == MicrophonePlayout.Decode && ReferenceEquals(owned, reusedRead));
        var borrowedBuffer = new MicrophoneJitterBuffer(prefill: 1);
        var borrowed = first with { Opus = first.Opus.ToArray() };
        Check(borrowedBuffer.Push(borrowed));
        borrowed.Opus[0] ^= 0xff;
        Check(borrowedBuffer.Take(out var copied) == MicrophonePlayout.Decode &&
              copied!.Opus.SequenceEqual(first.Opus));
        using (var stalledFrame = new StalledFrame(complete[..3]))
        using (var safety = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
        {
            try { await MicrophoneProtocol.Read(stalledFrame, safety.Token); Check(false); }
            catch (IOException error) when (error.InnerException is OperationCanceledException)
            { Check(!safety.IsCancellationRequested); }
        }
        try { await MicrophoneProtocol.Read(new MemoryStream()); Check(false); }
        catch (EndOfStreamException) { Check(true); }
        foreach (int length in new[] { 3, MicrophoneProtocol.HeaderBytes, complete.Length - 1 })
        {
            try { await MicrophoneProtocol.Read(new MemoryStream(complete, 0, length)); Check(false); }
            catch (InvalidDataException) { Check(true); }
        }
        Check(parsed.Sequence == first.Sequence && parsed.Timestamp100Ns == first.Timestamp100Ns &&
              parsed.Opus.SequenceEqual(first.Opus) && parsed.Discontinuity);

        byte[] badHeader = stream.ToArray()[..MicrophoneProtocol.HeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(20), int.MaxValue);
        try { await MicrophoneProtocol.Read(new MemoryStream(badHeader)); Check(false); }
        catch (InvalidDataException) { checks++; }

        var buffer = new MicrophoneJitterBuffer();
        Check(buffer.Push(first) && !buffer.Push(first));
        Check(buffer.Take(out _) == MicrophonePlayout.Silence);
        Check(buffer.Push(first with { Sequence = 9 }));
        Check(buffer.Take(out var frame) == MicrophonePlayout.Decode && frame?.Sequence == 7);
        Check(buffer.Take(out _) == MicrophonePlayout.Conceal);
        Check(!buffer.Push(first with { Sequence = 8 }));
        Check(buffer.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 9);
        for (int index = 0; index < 3; index++) Check(buffer.Take(out _) == MicrophonePlayout.Conceal);
        Check(buffer.Take(out _) == MicrophonePlayout.Silence);
        Check(buffer.Push(first with { Sequence = 10 }));
        Check(buffer.Push(first with { Sequence = 11 }));
        Check(buffer.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 10);
        for (int sequence = 12; sequence < 50; sequence++) buffer.Push(first with { Sequence = sequence });
        Check(buffer.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 44);
        buffer.Flush();
        Check(buffer.Take(out _) == MicrophonePlayout.Silence && !buffer.Push(first with { Sequence = 49 }));

        var switched = new MicrophoneJitterBuffer();
        Check(switched.Push(first) && switched.Push(first with { Sequence = 8 }));
        Check(switched.Push(first with { Sequence = 9, Discontinuity = true }));
        Check(switched.Take(out _) == MicrophonePlayout.Silence && !switched.Push(first));
        Check(switched.Push(first with { Sequence = 10 }));
        Check(switched.Take(out frame) == MicrophonePlayout.Decode && frame is { Sequence: 9, Discontinuity: true });
        Check(switched.Take(out _) == MicrophonePlayout.Decode);
        Check(switched.Take(out _) == MicrophonePlayout.Conceal);
        Check(switched.Push(first with { Sequence = 11, Discontinuity = true }));

        var clock = new TestClock();
        var stalled = new MicrophoneJitterBuffer(clock: clock);
        stalled.Push(first);
        stalled.Push(first with { Sequence = 8 });
        clock.Timestamp += 121;
        Check(stalled.Take(out _) == MicrophonePlayout.Silence && !stalled.Push(first));
        stalled.Push(first with { Sequence = 9 });
        stalled.Push(first with { Sequence = 10 });
        Check(stalled.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 9);
        clock.Timestamp--;
        Check(stalled.Take(out _) == MicrophonePlayout.Silence);
        clock.Timestamp++;
        Check(!stalled.Push(first with { Sequence = 10 }) && stalled.Take(out _) == MicrophonePlayout.Silence);
        Check(stalled.Push(first with { Sequence = 11 }) && stalled.Push(first with { Sequence = 12 }));
        Check(stalled.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 11);

        var burst = new MicrophoneJitterBuffer(clock: clock);
        Check(burst.Push(first with { Timestamp100Ns = 0 }));
        Check(burst.Push(first with { Sequence = 8, Timestamp100Ns = 2_000_000 }));
        Check(burst.Push(first with { Sequence = 9, Timestamp100Ns = 2_200_000 }));
        Check(burst.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 8);
        Check(burst.Push(first with { Sequence = 10, Timestamp100Ns = 0, Discontinuity = true }));
        Check(burst.Push(first with { Sequence = 11, Timestamp100Ns = 200_000 }));
        Check(burst.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 10);

        var cleanupBuffer = new MicrophoneJitterBuffer(capacity: 2);
        var firstOwned = first with { Opus = [1, 2] };
        var duplicateOwned = first with { Opus = [3, 4] };
        Check(cleanupBuffer.PushOwned(firstOwned));
        Check(!cleanupBuffer.PushOwned(duplicateOwned) && !duplicateOwned.Opus.AsSpan().ContainsAnyExcept((byte)0));
        var replacementOwned = first with { Sequence = 10, Opus = [5, 6] };
        Check(cleanupBuffer.PushOwned(replacementOwned) && !firstOwned.Opus.AsSpan().ContainsAnyExcept((byte)0));
        cleanupBuffer.Flush();
        Check(!replacementOwned.Opus.AsSpan().ContainsAnyExcept((byte)0));

        var framer = new MicrophonePcmFramer();
        var pcm = Enumerable.Repeat((short)16000, 480).ToArray();
        var samples = new List<(short[] Slices, long Timestamp)>();
        void Collect(ReadOnlySpan<short> chunk, long timestamp) => samples.Add((chunk.ToArray(), timestamp));
        double peak = framer.Append(pcm, 1000, false, .5, false, Collect);
        Check(samples.Count == 0 && Math.Abs(peak - 8000 / 32768d) < 1e-8);
        framer.Append(pcm, 101_000, false, .5, false, Collect);
        Check(samples is [{ Timestamp: 1000 }] && samples[0].Slices.All(value => value == 8000));
        framer.Append(pcm, 201_000, false, 1, false, Collect);
        framer.Append(pcm, 301_000, false, 1, true, Collect);
        framer.Append(pcm, 401_000, false, 1, true, Collect);
        Check(samples.Count == 2 && samples[1].Timestamp == 301_000 && samples[1].Slices.All(value => value == 0));
        framer.Append(pcm, 501_000, false, 1, false, Collect);
        framer.Append(pcm, 601_000, false, 0, false, Collect);
        Check(samples.Count == 2);
        framer.Append(pcm, 701_000, false, 0, false, Collect);
        Check(samples.Count == 3 && samples[2].Timestamp == 601_000 && samples[2].Slices.All(value => value == 0));
        framer.Append(pcm, 801_000, false, 1, false, Collect);
        Array.Fill(pcm, (short)2000);
        framer.Append(pcm, 1_201_000, false, 1, false, Collect);
        Check(samples.Count == 3);
        framer.Append(pcm, 1_302_000, false, 1, false, Collect);
        Check(samples.Count == 4 && samples[3].Timestamp == 1_201_000 && samples[3].Slices.All(value => value == 2000));
        Console.WriteLine($"PASS {checks} microphone authorization, framing, gain, mute, bounded reorder and loss checks");
        return checks;
    }
}