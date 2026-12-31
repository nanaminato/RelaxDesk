using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

// Current whole-session profile. Partial permissions and pre-v5 approvals are rejected.
namespace RelaxDesk.Tests.Connection;

internal static class UnifiedSessionChecks
{
    public static async Task<int> Run(bool clipboardRecoveryOnly=false, bool audioRecoveryOnly=false)
    {
        int count=0;
        void Check(bool value){if(!value)throw new IOException("Unified session contract");count++;}
        var profile=new Packet(FullControlProtocol.Request, AddressFamilyPreference: "preferIPv6",Features:SessionCapabilities.All,
            InputVersion:InputProtocol.Version,DisplayVersion:DisplayProtocol.TopologyVersion,VideoVersion:VideoSettingsProtocol.Version);
        FullControlProtocol.RequireCurrent(profile);count++;
        foreach(var bad in new[]{profile with{AddressFamilyPreference=null},profile with{AddressFamilyPreference="PreferIPv6"},profile with{SignInGrant=Guid.NewGuid()},profile with{Kind=FullControlProtocol.PasswordRequest,ReconnectOnly=true,SignInGrant=Guid.Empty},profile with{Features=[]},profile with{Features=SessionCapabilities.All[..^1]},profile with{InputVersion=0},profile with{DisplayVersion=0},profile with{VideoVersion=0},profile with{VideoVersion=VideoSettingsProtocol.Version-1}})
        {try{FullControlProtocol.RequireCurrent(bad);throw new Exception("Old/partial profile accepted");}catch(InvalidDataException){count++;}}
        Check(!FullControlProtocol.IsRequest("full-control-request-v3"));
        foreach(string mode in audioRecoveryOnly ? new[]{"audio-recovery","audio-recovery-wrong-cert"} :
                clipboardRecoveryOnly?new[]{"clipboard-recovery","clipboard-recovery-wrong-cert","clipboard-legacy"}:new[]{"all","unsolicited-signin","alternate-transport","partial","old","input","display","video","video-over-cap","video-missing-reason","missing-file","missing-clipboard","missing-audio","reused-audio","bad-media-cert","bad-file-cert","bad-clipboard-cert","bad-audio-cert","bad-audio-ack","denied"})
        {
            bool alternate = mode == "alternate-transport" || clipboardRecoveryOnly || audioRecoveryOnly;
            var transport = new RecordingTransport();
            using var certificate=SessionCertificate.Create();
            using var other=SessionCertificate.Create();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8));var ct=deadline.Token;
            using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            int hostPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var relay = alternate ? LoopbackTcpRelay.Start(hostPort) : null;
            var state=new DisplaySessionInfo([new("one",new(0,0,640,360),0,96,96,true,false,new string('A',64))],["one","all"],"one",1);
            VideoSettings? offeredVideo = mode is "video-over-cap" or "video-missing-reason" ? new(24, 4_000_000, 1) : null;
            var response=new Packet(FullControlProtocol.Approved,Text:new string('A',64),
                Capabilities: audioRecoveryOnly ? ["deflate", AudioRecoveryProtocol.Capability] : ["deflate"], Features:SessionCapabilities.All,
                InputVersion:InputProtocol.Version,DisplayVersion:DisplayProtocol.TopologyVersion,DisplayState:state,
                VideoVersion:VideoSettingsProtocol.Version,VideoSettings:VideoSettingsProtocol.Default,
                DataTicket:new string('B',64),ClipboardTicket:new string('C',64),AudioTicket:new string('D',64),
                ClipboardRecovery:clipboardRecoveryOnly&&mode!="clipboard-legacy"?true:null,
                ClipboardPull:alternate ? new string('E', 64) : null);
            response=mode switch
            {
                "clipboard-recovery" => response with { Capabilities = ["deflate", TextInjectionProtocol.Capability,
                    TextInjectionProtocol.ResultCapability, ClipboardContentWire.TextWriteCapability] },
                "clipboard-recovery-wrong-cert" => response with { Capabilities = ["deflate", TextInjectionProtocol.Capability] },
                "unsolicited-signin"=>response with{SignInGrant=Guid.NewGuid()},
                "partial"=>response with{Features=[SessionCapabilities.ClipboardText]},
                "old"=>response with{Kind="full-control-approved-v3"},
                "input"=>response with{InputVersion=0},"display"=>response with{DisplayVersion=0},
                "video"=>response with{VideoVersion=VideoSettingsProtocol.Version - 1},
                "video-over-cap" => response with { VideoSettings = offeredVideo! with { Bitrate = 5_000_000 } },
                "video-missing-reason" => response with { VideoSettings = offeredVideo! with { Bitrate = 3_000_000 } },
                "missing-file"=>response with{DataTicket=null},"missing-clipboard"=>response with{ClipboardTicket=null},"missing-audio"=>response with{AudioTicket=null},
                "reused-audio"=>response with{AudioTicket=response.Text},"denied"=>new("denied-v2"),_=>response
            };
            var server=Task.Run(async()=>
            {
                async Task<SslStream> Accept(bool different=false)
                {
                    var socket=await listener.AcceptTcpClientAsync(ct);var tls=new SslStream(socket.GetStream());
                    try{await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=different?other:certificate},ct);return tls;}
                    catch{tls.Dispose();socket.Dispose();throw;}
                }
                using var control=await Accept();var hello=await Wire.Read(control,ct);FullControlProtocol.RequireCurrent(hello);
                if (hello.VideoSettings != offeredVideo)
                    throw new InvalidDataException("Viewer did not send the expected initial video request");
                if (hello.Kind != (audioRecoveryOnly ? FullControlProtocol.PasswordRequest : FullControlProtocol.Request))
                    throw new IOException("Wrong approval mode");
                // Only the password flow here negotiates the media clock.
                if (!hello.Capabilities!.SequenceEqual(audioRecoveryOnly
                    ? ["h264", "deflate", AudioRecoveryProtocol.Capability, MediaLatency.Capability]
                    : clipboardRecoveryOnly ? ["h264", "deflate", TextInjectionProtocol.Capability,
                        TextInjectionProtocol.ResultCapability, ClipboardContentWire.TextWriteCapability]
                    : ["h264", "deflate"]))
                    throw new InvalidOperationException("Unexpected codec or recovery capability offer");
                if(alternate && (hello.Network is not null || hello.QuicRecovery is not null || hello.ClipboardPull != "v1"))
                    throw new InvalidDataException("Alternate transport did not negotiate the expected capabilities");
                if (audioRecoveryOnly)
                {
                    byte[] nonce = RandomNumberGenerator.GetBytes(32);
                    await Wire.Write(control, new(FullControlProtocol.DeviceChallenge, Data: nonce), ct);
                    var proof = await Wire.Read(control, ct);
                    using var key = DeviceIdentity.Import(hello.DeviceKey!);
                    if (proof.Kind != FullControlProtocol.DeviceProof || !DeviceIdentity.Verify(key, nonce,
                            certificate.GetCertHashString(HashAlgorithmName.SHA256), proof.Data!))
                        throw new AuthenticationException("Audio recovery fixture did not receive a valid device proof");
                }
                await Wire.Write(control,response,ct);
                if(!clipboardRecoveryOnly&&!audioRecoveryOnly&&mode is not ("all" or "alternate-transport" or "bad-media-cert" or "bad-file-cert" or "bad-clipboard-cert" or "bad-audio-cert" or "bad-audio-ack"))return;
                var channels=new List<SslStream>();
                try
                {
                    foreach(var (name,ticket) in new[]{("media",response.Text),("data",response.DataTicket),("clipboard",response.ClipboardTicket),("audio",response.AudioTicket)})
                    {
                        bool different=mode=="bad-"+(name=="data"?"file":name)+"-cert";
                        var tls=await Accept(different);channels.Add(tls);
                        var bind=await Wire.Read(tls,ct);
                        if(bind!=new Packet(name+"-v2",Text:ticket))throw new IOException("Wrong/split binding ticket");
                        await Wire.Write(tls,new(name+"-approved-v2",Text:mode=="bad-audio-ack"&&name=="audio"?"invalid":null),ct);
                        if (name == "clipboard" && response.ClipboardPull is { } reverseTicket)
                        {
                            var reverse = await Accept();
                            channels.Add(reverse);
                            if (await Wire.Read(reverse, ct) != new Packet("clipboard-pull-v1", Text: reverseTicket))
                                throw new InvalidDataException("Clipboard pull did not bind to its own ticket");
                            await Wire.Write(reverse, new("clipboard-pull-approved-v1"), ct);
                        }
                    }
                    if(clipboardRecoveryOnly && response.ClipboardRecovery==true)
                    {
                        if(hello.ClipboardRecovery!=true)throw new InvalidDataException("Viewer did not negotiate recovery");
                        var fresh=new SessionTicket(DateTimeOffset.UtcNow+ClipboardRecoveryProtocol.AttachTimeout);
                        await Wire.Write(control,new(ClipboardRecoveryProtocol.OfferKind,1,Text:fresh.Value),ct);
                        using var recovered=await Accept(mode=="clipboard-recovery-wrong-cert");
                        var binding=await Wire.Read(recovered,ct);
                        if(!ClipboardRecoveryProtocol.IsBinding(binding,1)||!fresh.Consume(binding.Text,DateTimeOffset.UtcNow))
                            throw new InvalidDataException("Recovery binding did not use the fresh ticket");
                        await Wire.Write(recovered,new(ClipboardRecoveryProtocol.ApprovedKind,1),ct);
                        var copy=await ClipboardContentWire.Read(recovered,ct);
                        if(copy.Update.Content.Text!="copy after recovery")throw new InvalidDataException("Recovered TLS link did not carry clipboard content");
                        if(await Wire.Read(control,ct)!=new Packet("ping-v2",1))
                            throw new InvalidDataException("Control channel did not survive clipboard recovery");
                        await Wire.Write(control,new Packet("pong-v2",1),ct);
                    }
                    if (audioRecoveryOnly)
                    {
                        channels[^1].Dispose();
                        var fresh = new SessionTicket(DateTimeOffset.UtcNow + AudioRecoveryProtocol.AttachTimeout);
                        await Wire.Write(control, new(AudioRecoveryProtocol.OfferKind, 1, Text: fresh.Value), ct);
                        using var recovered = await Accept(mode == "audio-recovery-wrong-cert");
                        var binding = await Wire.Read(recovered, ct);
                        if (!AudioRecoveryProtocol.IsBinding(binding, 1) || !fresh.Consume(binding.Text, DateTimeOffset.UtcNow))
                            throw new InvalidDataException("Audio binding did not use the fresh ticket");
                        await Wire.Write(recovered, new(AudioRecoveryProtocol.ApprovedKind, 1), ct);
                        await AudioProtocol.Write(recovered, new AudioFrame(1, 1, true, [1, 2, 3, 4]), ct);
                        if (await Wire.Read(control, ct) != new Packet("ping-v2", 1))
                            throw new InvalidDataException("Control channel did not survive audio recovery");
                        await Wire.Write(control, new("pong-v2", 1), ct);
                    }
                    await Wire.Read(control,ct);
                }
                catch(Exception e)when(e is IOException or AuthenticationException){ }
                finally{foreach(var channel in channels)channel.Dispose();}
            });
            using(var client=alternate ? new SessionClient
                  {
                      Transport = transport,
                      RequestClipboardPull = true,
                      RequestClipboardRecovery = clipboardRecoveryOnly,
                      RequestTextInjectionPolicy = clipboardRecoveryOnly,
                      RequestClipboardTextWrite = clipboardRecoveryOnly,
                      RequestAudioRecovery = audioRecoveryOnly,
                      OpenDeviceKey = audioRecoveryOnly ? () => ECDsa.Create(ECCurve.NamedCurves.nistP256) : null,
                      RequestQuicRecovery = true,
                      ConnectQuic = (_, _) => throw new InvalidOperationException("UDP on a relayed peer")
                  } : new SessionClient { RequestedInitialVideoSettings = offeredVideo })
            {
                bool rejected=false;
                try
                {
                    if (audioRecoveryOnly)
                        await client.ConnectWithPassword("127.0.0.1", relay!.ListenPort,
                            certificate.GetCertHashString(HashAlgorithmName.SHA256), "audio-fixture", "fixture-only-password",
                            (_, _) => Task.FromResult(false), ct);
                    else await client.ConnectByApproval("127.0.0.1", relay?.ListenPort ?? hostPort, ct);
                }
                catch (EndOfStreamException) when (server.IsFaulted)
                {
                    await server; // Surface a failed offer assertion rather than the resulting client EOF.
                    throw;
                }
                catch (HostAdmissionException error) when (mode == "video" && error.Message == FullControlProtocol.UpdateRequired)
                {
                    Check(client.Data is null && client.ClipboardData is null && client.AudioData is null);
                    rejected = true;
                }
                catch (AuthenticationException error) when (offeredVideo is not null &&
                                                            error.Message.Contains("inconsistent policy limits", StringComparison.Ordinal))
                {
                    Check(client.Data is null && client.ClipboardData is null && client.AudioData is null);
                    rejected = true;
                }
                catch(Exception e)when(e is AuthenticationException or InvalidDataException or HostConsentRejectedException){if(clipboardRecoveryOnly||audioRecoveryOnly||mode=="video"||offeredVideo is not null)throw;rejected=true;}
                bool audioFailure=mode is "bad-audio-cert" or "bad-audio-ack";
                Check(rejected==!(alternate||mode=="all"||audioFailure));
                if(!rejected)
                {
                    Check(client.Features.SequenceEqual(SessionCapabilities.All)&&client.Data is not null&&client.ClipboardData is not null);
                    Check(audioFailure?client.AudioData is null&&client.AudioFailure is not null:client.AudioData is not null);
                    if (audioRecoveryOnly)
                    {
                        Check(client.SupportsAudioRecovery);
                        var offer = await Wire.Read(client.Control, ct);
                        try
                        {
                            using var recovered = await client.ReattachAudio(offer, ct) ?? throw new IOException("Missing reliable audio attachment");
                            Check(mode == "audio-recovery");
                            var restored = await AudioProtocol.Read(recovered, ct);
                            Check(restored.Sequence == 1 && restored.Discontinuity && restored.Data.SequenceEqual(new byte[] { 1, 2, 3, 4 }));
                            bool replayRejected = false;
                            try { using var replay = await client.ReattachAudio(offer, ct); }
                            catch (AuthenticationException) { replayRejected = true; }
                            Check(replayRejected);
                            await Wire.Write(client.Control, new("ping-v2", 1), ct);
                            Check(await Wire.Read(client.Control, ct) == new Packet("pong-v2", 1));
                        }
                        catch (AuthenticationException) when (mode == "audio-recovery-wrong-cert") { count++; }
                    }
                    if(clipboardRecoveryOnly)
                    {
                        Check(client.SupportsTextInjectionPolicy == (mode != "clipboard-legacy"));
                        Check(client.SupportsTextInjectionResults == (mode == "clipboard-recovery"));
                        Check(client.SupportsClipboardTextWrite == (mode == "clipboard-recovery"));
                        Check(client.SupportsClipboardRecovery==(response.ClipboardRecovery==true));
                        if(client.SupportsClipboardRecovery)
                        {
                            var offer=await Wire.Read(client.Control,ct);
                            Check(client.AcceptClipboardRecoveryOffer(offer)&&!client.AcceptClipboardRecoveryOffer(offer));
                            try
                            {
                                using var recovered=await client.ReattachClipboard(offer,ct);
                                Check(mode=="clipboard-recovery");
                                bool replayRejected = false;
                                try { using var replay = await client.ReattachClipboard(offer, ct); }
                                catch (AuthenticationException) { replayRejected = true; }
                                Check(replayRejected);
                                await ClipboardContentWire.Write(recovered,new(Guid.NewGuid().ToString("N"),1,new(Text:"copy after recovery")),1,ct);
                                await Wire.Write(client.Control,new("ping-v2",1),ct);
                                Check(await Wire.Read(client.Control,ct)==new Packet("pong-v2",1));
                            }
                            catch(AuthenticationException) when(mode=="clipboard-recovery-wrong-cert"){count++;}
                        }
                    }
                }
            }
            await server;
            if (alternate)
            {
                List<SessionStreamKind> expected = [SessionStreamKind.Control, SessionStreamKind.Video, SessionStreamKind.File,
                    SessionStreamKind.Clipboard, SessionStreamKind.ClipboardPull, SessionStreamKind.Audio];
                if (response.ClipboardRecovery == true) expected.Add(SessionStreamKind.ClipboardRecovery);
                if (audioRecoveryOnly) expected.Add(SessionStreamKind.AudioRecovery);
                Check(transport.Opened.SequenceEqual(expected));
                Check(relay!.Accepted == expected.Count);
            }
        }
        if (!clipboardRecoveryOnly)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var transport = new PendingTransport();
            using var client = new SessionClient { Transport = transport };
            var connect = client.ConnectByApproval("unused", 48200, deadline.Token);
            await transport.Opening.Task.WaitAsync(deadline.Token);
            Check(await ThrowsDuplicateConnection(client, deadline.Token));
            client.Dispose();
            try
            {
                await connect;
                throw new InvalidOperationException("Disposed session completed an outstanding connection");
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { count++; }
        }
        return count;
    }

    private static async Task<bool> ThrowsDuplicateConnection(SessionClient client, CancellationToken cancellation)
    {
        try { await client.ConnectByApproval("unused", 48200, cancellation); }
        catch (InvalidOperationException error) when (error.Message == "A session client can open only one control connection")
        {
            return true;
        }
        return false;
    }

    private sealed class PendingTransport : ISessionTransport
    {
        public TaskCompletionSource Opening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
        {
            Opening.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            throw new InvalidOperationException("Pending transport was not cancelled");
        }
    }

    private sealed class RecordingTransport : ISessionTransport
    {
        public List<SessionStreamKind> Opened { get; } = [];

        public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
        {
            Opened.Add(kind);
            var connection = await DirectTcpSessionTransport.Instance.OpenAsync(host, port, kind, cancellation);
            return connection with { DirectPeerAddress = null };
        }
    }
}