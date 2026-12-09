using RelaxDesk.HostShell.Connection;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.HostShell.Services;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.HostShell.Verification;

internal static class ServiceVerification
{
    public static void Run(Application app,string host,string service)
    {
        var window=new HostWindow(Path.GetFullPath(host)){ShowActivated=false};
        var previousPolicy=SessionRdpAttach.PolicyEnabled;
        // This contract drives a synthetic session id; never let a machine
        // install with unattended access enabled start a real RDP client.
        SessionRdpAttach.PolicyEnabled=static()=>false;
        window.Loaded+=async(_,_)=>
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));int checks=0;
            void Check(bool condition){if(!condition)throw new IOException($"WPF service check {checks+1} failed");checks++;}
            async Task Until(Func<bool> predicate){using var timeout=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);timeout.CancelAfter(TimeSpan.FromSeconds(12));while(!predicate())await Task.Delay(20,timeout.Token);}
            int Port(){var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();return port;}
            try
            {
                Check(!window.ServiceRequired&&!window.ServiceReady&&!window.Host.Running);
                foreach(bool abrupt in new[]{false,true})
                {
                    string name="RelaxDesk.Test."+Guid.NewGuid().ToString("N");using var identity=WindowsIdentity.GetCurrent();
                    string servicePath=Path.GetFullPath(service);var startInfo=new ProcessStartInfo(servicePath.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?servicePath:"dotnet"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
                    if(!servicePath.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))startInfo.ArgumentList.Add(servicePath);
                    foreach(string argument in new[]{"--pipe-contract-server",name,"--owner-sid",identity.User!.Value})startInfo.ArgumentList.Add(argument);
                    using var broker=Process.Start(startInfo)??throw new IOException("Broker launch failed");Task<string>? output=null;
                    try
                    {
                        Check(await broker.StandardOutput.ReadLineAsync(deadline.Token)=="BROKER_READY");output=broker.StandardOutput.ReadToEndAsync(deadline.Token);
                        window.ServiceRequired=true;int port=Port();await window.StartSharing("127.0.0.1",port,"test-hardware");Check(!window.Host.Running);
                        var desktop = new WindowsSessionSnapshot(10, 0, true, "Default", "Default");
                        var currentDesktop = desktop;
                        window.ReadServiceDesktop = () => currentDesktop;
                        int brokerPid = broker.Id;
                        await window.ConnectService(ct=>SessionAgentClient.ConnectTest(name,brokerPid,ct));Check(window.ServiceReady&&!window.Host.Running);
                        await window.StartSharing("127.0.0.1",port,"test-hardware");await Until(()=>window.Status=="等待连接");
                        int generation = window.Host.Generation;
                        using(var viewer=new SessionClient())
                        {
                            var connecting=viewer.ConnectByApproval("127.0.0.1",port,deadline.Token);await Until(()=>window.RequestVisible);Check(!connecting.IsCompleted);
                            await window.Decide(true);await connecting;Check((await viewer.Video.Read(deadline.Token)).Data.Length>0);
                            if (abrupt) broker.Kill(true);
                            else currentDesktop = desktop with { ConnectionState = 4 };
                            Packet ended;
                            do { ended = await SessionControl.Read(viewer.Control, deadline.Token); }
                            while (!ConnectionRecovery.IsExplicitEnd(ended));
                            if (!abrupt) Check(ended.EndReason == SessionEndReason.WindowsSessionDisconnected);
                            await Until(()=>!window.ServiceReady && window.Status=="等待连接");
                            Check(window.ServiceRequired && window.Host.Running && window.Host.ListeningEndpoint?.Port == port);
                            using var socket = new TcpClient();
                            await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                        }
                        if (!abrupt)
                        {
                            currentDesktop = desktop;
                            await Until(() => window.ServiceReady);
                            Check(window.Host.Generation == generation && window.Host.ListeningEndpoint?.Port == port);
                            await broker.StandardInput.WriteLineAsync("STOP");
                            await broker.StandardInput.FlushAsync(deadline.Token);
                            await Until(() => !window.ServiceReady);
                            Check(window.Host.Running && window.Host.ListeningEndpoint?.Port == port);
                        }
                        await broker.WaitForExitAsync(deadline.Token);string tail=await output;
                        if(!abrupt)Check(broker.ExitCode==0&&tail.Contains("broker_stopped active_agents=0",StringComparison.Ordinal));
                        await Until(()=>Enumerable.Any<string>(window.Host.Snapshot(), line=>line.Contains("session_cleanup",StringComparison.Ordinal) &&
                                                                                                         line.Contains("input_release_attempted=True",StringComparison.Ordinal)));
                        if (abrupt)
                        {
                            using var replacement = Process.Start(startInfo) ?? throw new IOException("Replacement broker launch failed");
                            try
                            {
                                Check(await replacement.StandardOutput.ReadLineAsync(deadline.Token) == "BROKER_READY");
                                currentDesktop = desktop with { ConnectionState = 4 };
                                brokerPid = replacement.Id;
                                await Task.Delay(TimeSpan.FromSeconds(3), deadline.Token);
                                Check(!window.ServiceReady && window.Host.Running && window.Host.Generation == generation);
                                currentDesktop = desktop;
                                await Until(() => window.ServiceReady);
                                Check(window.Host.Generation == generation);
                                using var freshViewer = new SessionClient();
                                var freshConnection = freshViewer.ConnectByApproval("127.0.0.1", port, deadline.Token);
                                await Until(() => window.RequestVisible);
                                Check(!freshConnection.IsCompleted);
                                await window.Decide(true);
                                await freshConnection;
                                Check((await freshViewer.Video.Read(deadline.Token)).Data.Length > 0);
                                await window.StopSharing();
                                await window.Host.Finished;
                                await window.DisconnectService();
                                await replacement.StandardInput.WriteLineAsync("STOP");
                                await replacement.StandardInput.FlushAsync(deadline.Token);
                                await replacement.WaitForExitAsync(deadline.Token);
                                Check(replacement.ExitCode == 0);
                            }
                            finally
                            {
                                if (!replacement.HasExited) replacement.Kill(true);
                                await replacement.WaitForExitAsync();
                            }
                            Console.WriteLine("PASS replacement Broker acquired a fresh lease after the same desktop returned, preserving Host generation and requiring new Viewer consent");
                        }
                        await window.StopSharing();
                        await Until(() => window.Status == "已停止共享");
                        Check(window.Host.ListeningEndpoint is null);
                        await window.DisconnectService();window.ServiceRequired=false;
                        await window.StartSharing("127.0.0.1",Port(),"test-hardware");await Until(()=>window.Status=="等待连接");Check(window.Host.Running);
                        await window.StopSharing();await window.Host.Finished;
                    }
                    finally
                    {
                        await window.DisconnectService();await window.StopSharing();if(!broker.HasExited)broker.Kill(true);await broker.WaitForExitAsync();if(output is not null)try{await output;}catch(Exception){}
                    }
                }
                Console.WriteLine($"PASS {checks} WPF service-agent/Host/TLS checks: opt-in, fresh Viewer consent, listener survives lease loss and recovers on the same desktop, explicit stop clears listener; console broker and simulated WTS only");
            }
            catch(Exception error){Console.Error.WriteLine(error);foreach(var line in window.Host.Snapshot())Console.Error.WriteLine((string?)line);Environment.ExitCode=1;}
            finally{await window.DisconnectService();await window.StopSharing();SessionRdpAttach.PolicyEnabled=previousPolicy;window.Close();}
        };
        app.Run(window);
    }
}
