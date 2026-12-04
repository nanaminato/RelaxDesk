using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core;

internal static class AudioRecoverySmoke
{
    public static async Task Run(string hostPath)
    {
        var fixture = Directory.CreateTempSubdirectory("relaxdesk-audio-");
        string marker = Path.Combine(fixture.FullName, "cut-audio");
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        const string user = "audio-smoke";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var start = ChildProcess.Create(hostPath, "--shell", "--file-root", fixture.FullName, "127.0.0.1",
            port.ToString(), "test-audio");
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, secret));
        start.Environment["RELAXDESK_TEST_AUDIO_CUT_FILE"] = marker;
        using var host = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var viewer = new SessionClient
        {
            Network = NetworkMode.Tcp,
            RequestAudioRecovery = true,
            RequestFileResume = false,
            OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256)
        };
        try
        {
            var listening = await ReadEvent("listening");
            string pin = listening.GetProperty("serverFingerprint").GetString() ?? throw new IOException("Missing Host pin");
            var connecting = viewer.ConnectWithPassword("127.0.0.1", port, pin, user, secret,
                (_, _) => Task.FromResult(false), ct);
            var request = await ReadEvent("approval-request");
            if (string.IsNullOrEmpty(request.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Host did not verify the fixture device");
            await host.StandardInput.WriteLineAsync("APPROVE " + request.GetProperty("sessionId").GetString());
            await host.StandardInput.FlushAsync(ct);
            await connecting;
            if (!viewer.SupportsAudioRecovery || viewer.AudioData is not { } initialAudio)
                throw new IOException("Host did not approve a recoverable audio stream");

            var video = viewer.Video;
            var control = viewer.Control;
            if (viewer.DisplayState is { } display)
                await Wire.Write(control, new("display-ready-v2", 1, DisplayGeneration: display.Generation), ct);
            var firstVideo = await video.Read(ct);
            _ = await AudioProtocol.Read(initialAudio, ct);

            await File.WriteAllTextAsync(marker, "", ct);
            Packet offer;
            do { offer = await SessionControl.Read(control, ct); }
            while (offer.Kind != AudioRecoveryProtocol.OfferKind);
            using var replacement = await viewer.ReattachAudio(offer, ct);
            var recovered = await AudioProtocol.Read(replacement, ct);
            if (offer.Sequence != 1 || !recovered.Discontinuity || recovered.Data.Length == 0)
                throw new IOException("Recovered audio stream did not deliver a fresh discontinuity");

            try
            {
                using var duplicate = await viewer.ReattachAudio(offer, ct);
                throw new IOException("Audio recovery offer was accepted twice");
            }
            catch (AuthenticationException) { }

            await Wire.Write(control, new("ping-v2", 2), ct);
            Packet reply;
            do { reply = await SessionControl.Read(control, ct); }
            while (reply.Kind != "pong-v2" || reply.Sequence != 2);
            if ((await video.Read(ct)).Sequence <= firstVideo.Sequence)
                throw new IOException("Original video stream did not advance");
            Console.WriteLine("PASS Host audio transport reattached after an isolated fault with original video and control intact");
        }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            File.Delete(marker);
            fixture.Delete();
        }

        async Task<JsonElement> ReadEvent(string expected)
        {
            while (await host.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[9..]);
                if (document.RootElement.GetProperty("type").GetString() == expected)
                    return document.RootElement.Clone();
            }
            throw new IOException($"Host did not report {expected}");
        }
    }
}
