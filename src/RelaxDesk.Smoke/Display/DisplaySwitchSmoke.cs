using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Smoke.Display;

internal static class DisplaySwitchSmoke
{
    private sealed class DecoderWorker:IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(MediaFrame Frame,TaskCompletionSource<bool> Done)> _queue=new(1);
        private readonly Task _worker;
        public int Generation;
        public DecoderWorker()=>_worker=Task.Factory.StartNew(()=>
        {
            using var decoder=new MediaDecoder(()=>{},preferHardware:false);
            foreach(var item in _queue.GetConsumingEnumerable())try{bool decoded=decoder.Decode(item.Frame) is not null;Generation=decoder.Generation;item.Done.SetResult(decoded);}catch(Exception error){item.Done.SetException(error);}
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        public Task<bool> Decode(MediaFrame frame){var done=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);_queue.Add((frame,done));return done.Task;}
        public void Dispose(){_queue.CompleteAdding();_worker.GetAwaiter().GetResult();_queue.Dispose();}
    }
    public static async Task Run(string application, string? sessionDeadline = null, bool resolution = false)
    {
        foreach(bool restricted in resolution ? new[]{true} : sessionDeadline is null ? new[]{false,true} : new[]{false})
        {
            var reservation=new TcpListener(IPAddress.Loopback,0);reservation.Start();int port=((IPEndPoint)reservation.LocalEndpoint).Port;reservation.Stop();
            var arguments=restricted?new[]{"--display","test-primary","127.0.0.1",port.ToString(),"test-displays"}:new[]{"127.0.0.1",port.ToString(),"test-displays"};
            var start = ChildProcess.Create(application, arguments);
            if (resolution) start.Environment["RELAXDESK_TEST_INDEPENDENT_DISPLAYS"] = "host-resolution";
            if (sessionDeadline is not null) start.Environment["RELAXDESK_TEST_SESSION_DEADLINE"] = sessionDeadline;
            using var host=Process.Start(start)??throw new IOException("Display Host launch failed");using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client=new SessionClient();Task<string>? logs=null;
            try
            {
                string pin=(await host.StandardOutput.ReadLineAsync(timeout.Token)??"").Split(": ")[1];string token=(await host.StandardOutput.ReadLineAsync(timeout.Token)??"").Split(": ")[1];_=await host.StandardOutput.ReadLineAsync(timeout.Token);
                var connecting=client.Connect("127.0.0.1",port,pin,token,timeout.Token);string prompt=await host.StandardOutput.ReadLineAsync(timeout.Token)??"";
                if(!prompt.Contains("APPROVE"))throw new IOException("Consent missing");await host.StandardInput.WriteLineAsync("APPROVE");await host.StandardInput.FlushAsync();logs=host.StandardOutput.ReadToEndAsync(timeout.Token);await connecting;
                if(client.DisplayVersion!=DisplayProtocol.TopologyVersion||client.DisplayState is null)throw new IOException("Display negotiation missing");
                long sequence=0,generation=1;
                async Task Send(Packet packet)=>await Wire.Write(client.Control,packet,timeout.Token);
                await Send(InputProtocol.Encode(new("move"),++sequence,1)); // Must be ignored before the first ready.
                using var decoder=new DecoderWorker();
                async Task<MediaFrame> Pixels(long expected)
                {
                    while(true)
                    {
                        var frame=await client.Video.Read(timeout.Token);bool decoded=await decoder.Decode(frame);
                        if(frame.DisplayGeneration==expected&&decoded)return frame;
                    }
                }
                _=await Pixels(1);await Send(new("display-ready-v2",++sequence,DisplayGeneration:1));
                if (resolution)
                {
                    var menu = client.DisplayState.Resolution ?? throw new IOException("Resolution menu missing");
                    await Send(menu.Change(new(512, 320), generation, ++sequence));
                    var reply = await SessionControl.Read(client.Control, timeout.Token);
                    if (reply.Kind != "display-topology-v2" || reply.DisplayState?.Generation != ++generation ||
                        reply.DisplayState.Resolution?.Original != new DesktopSize(640, 360))
                        throw new IOException($"Missing resolution update or original size: {reply.Kind}");
                    await Send(new("display-configured-v2", ++sequence, DisplayGeneration: generation));
                    var resized = await Pixels(generation);
                    if (resized.Width != 512 || resized.Height != 320) throw new IOException("Wrong decoded dimensions");
                    await Send(new("display-ready-v2", ++sequence, DisplayGeneration: generation));
                    await Send(new("ping-v2", ++sequence));
                    if ((await SessionControl.Read(client.Control, timeout.Token)).Kind != "pong-v2")
                        throw new IOException("Control channel lost after resizing");
                    client.Dispose();
                    await host.WaitForExitAsync(timeout.Token);
                    string output = await logs;
                    if (host.ExitCode != 0 || !output.Contains("native_live_resources=0") || !output.Contains("test_resolution_restored"))
                        throw new IOException("Resolution restoration or Host cleanup failed");
                    Console.WriteLine("PASS TLS Host changed synthetic display, decoded 512x320, restored 640x360 on disconnect and released resources");
                    return;
                }
                if (sessionDeadline is not null)
                {
                    using var drainStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    async Task DrainVideo()
                    {
                        try { while (true) await client.Video.Read(drainStop.Token); }
                        catch (OperationCanceledException) when (drainStop.IsCancellationRequested) { }
                        catch (EndOfStreamException) { }
                        catch (IOException error) when (error.InnerException is SocketException
                                                            { SocketErrorCode: SocketError.ConnectionAborted or SocketError.ConnectionReset }) { }
                    }
                    var videoDrain = DrainVideo();
                    var expectedEnd = sessionDeadline == "maximum" ? SessionEndReason.MaximumDuration : SessionEndReason.InputIdleTimeout;
                    async Task Ping(CancellationToken cancellation)
                    {
                        long ping = ++sequence;
                        await Wire.Write(client.Control, new("ping-v2", ping), cancellation);
                        while (true)
                        {
                            var reply = await SessionControl.Read(client.Control, cancellation);
                            if (reply.Kind == "pong-v2" && reply.Sequence == ping) return;
                            if (ConnectionRecovery.IsExplicitEnd(reply))
                                throw new IOException("Session limit fired before the fixture finished its initial input");
                        }
                    }

                    for (int sample = 0; sample < 6; sample++)
                    {
                        await Send(InputProtocol.Encode(new("move"), ++sequence, 1));
                        await Ping(timeout.Token);
                        await Task.Delay(500, timeout.Token);
                    }

                    using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    bool maximum = sessionDeadline == "maximum";
                    async Task ContinueTraffic()
                    {
                        try
                        {
                            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                            while (await timer.WaitForNextTickAsync(expiry.Token))
                            {
                                if (maximum)
                                    await Wire.Write(client.Control, InputProtocol.Encode(new("move"), ++sequence, 1), expiry.Token);
                                await Wire.Write(client.Control, new("ping-v2", ++sequence), expiry.Token);
                            }
                        }
                        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
                    }
                    var traffic = ContinueTraffic();
                    try
                    {
                        Packet terminal;
                        do { terminal = await SessionControl.Read(client.Control, expiry.Token); }
                        while (!ConnectionRecovery.IsExplicitEnd(terminal));
                        if (terminal.EndReason != expectedEnd || ConnectionRecovery.IsTransient(new RemoteSessionEndedException(terminal.EndReason)))
                            throw new IOException($"Expected a terminal session limit reason of {expectedEnd}, received {terminal.EndReason}");
                    }
                    finally { await expiry.CancelAsync(); await traffic; }
                    await host.WaitForExitAsync(timeout.Token);
                    await drainStop.CancelAsync();
                    await videoDrain;
                    string deadlineLogs = await logs;
                    int accepted = deadlineLogs.Split("test_display_input generation=").Length - 1;
                    if (host.ExitCode != 0 || !deadlineLogs.Contains("native_live_resources=0") ||
                        (maximum ? accepted <= 6 : accepted != 6))
                        throw new IOException($"Session deadline fixture did not accept expected input or release its resources (events={accepted}, exit={host.ExitCode})\n{deadlineLogs}");
                    Console.WriteLine(maximum
                        ? $"PASS Host/TLS maximum duration: session closed during continuous accepted input ({accepted} events), native resources returned to zero"
                        : "PASS Host/TLS idle timeout: accepted input extends the session, heartbeats do not, and native resources return to zero");
                    continue;
                }
                if(restricted)
                {
                    if(client.DisplayState.Allowed is not ["test-primary"])throw new IOException("Selected Host screen scope expanded");
                    await Send(new("display-select-v2",++sequence,DisplayId:"test-left",DisplayGeneration:1));
                    try{_=await SessionControl.Read(client.Control,timeout.Token);throw new IOException("Out-of-scope display accepted");}catch(EndOfStreamException){}
                }
                else
                {
                    await Send(InputProtocol.Encode(new("move"),++sequence,1));
                    int decoderGeneration=decoder.Generation;
                    foreach(string id in new[]{"test-left","test-primary"})
                    {
                        await Send(new("display-select-v2",++sequence,DisplayId:id,DisplayGeneration:generation));
                        await Send(InputProtocol.Encode(new("move"),++sequence,generation));
                        var reply=await SessionControl.Read(client.Control,timeout.Token);
                        if(reply.Kind!="display-state-v2"||reply.DisplayState?.Generation!=generation+1||reply.DisplayState.Selected!=id)throw new IOException("Switch response mismatch");generation++;
                        await Send(InputProtocol.Encode(new("move"),++sequence,generation)); // New generation before ready must also be ignored.
                        await Send(new("display-configured-v2",++sequence,DisplayGeneration:generation));
                        var frame=await Pixels(generation);if(frame.Width!=640||frame.Height!=360||decoder.Generation<=decoderGeneration)throw new IOException("Decoder failed to reset on same-size switch");decoderGeneration=decoder.Generation;
                        await Send(new("display-ready-v2",++sequence,DisplayGeneration:generation));await Send(InputProtocol.Encode(new("move"),++sequence,generation));
                    }
                    await Send(new("ping-v2",++sequence));if((await SessionControl.Read(client.Control,timeout.Token)).Kind!="pong-v2")throw new IOException("Control channel lost after switching");
                }
                client.Dispose();await host.WaitForExitAsync(timeout.Token);string text=await logs;
                if(host.ExitCode!=0||!text.Contains("native_live_resources=0"))throw new IOException("Display Host cleanup failed");
                if(restricted?text.Contains("display_switch generation="):text.Split("test_display_input generation=").Length!=4||!text.Contains("display_input_ignored")||text.Split("display_switch generation=").Length!=3)throw new IOException("Display input/scope barrier failed");
                Console.WriteLine(restricted?"PASS production Host rejects Viewer switching outside the selected Host screen scope; no capture/input":"PASS production Host/TLS generation barrier: stale and unready input ignored, only three confirmed-generation callbacks accepted, same-size H264 switch resets decoder, control survives and resources release; synthetic video/non-injecting callbacks only");
            }
            finally{client.Dispose();if(!host.HasExited)host.Kill(true);await host.WaitForExitAsync();if(logs is not null)try{await logs;}catch(Exception){}}
        }
    }
}
