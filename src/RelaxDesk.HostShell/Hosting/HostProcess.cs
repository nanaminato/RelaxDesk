using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.HostShell.Hosting;

internal sealed record HostEvent(string Kind, string? Address = null, string? SessionId = null, string[]? Features = null,int? ExitCode=null,int Generation=0,bool FullControl=false,string? DeviceFingerprint=null,string? RequestId=null,string? DesktopReason=null, string? ServerFingerprint=null, bool PasswordLogin=false, bool ReconnectOnly=false, string? ClientPlatform=null, string? FileName=null, long Bytes=0, long TotalBytes=0, double BytesPerSecond=0, string? Phase=null);

internal sealed class HostProcess
{
    private Process? _process;
    private Task? _completion;
    private StreamWriter? _commandInput;
    private bool _stopping;
    private readonly SemaphoreSlim _commands = new(1);
    public string? SessionId { get; private set; }
    internal int ProcessId => _process?.Id ?? 0;
    public bool Running => _process is not null;
    public IPEndPoint? ListeningEndpoint { get; private set; }
    public int Generation{get;private set;}
    internal void TerminateForVerification(){var child=_process??throw new InvalidOperationException("No owned child");child.Kill(true);}
    public bool Pending { get; private set; }
    private bool _fileRootConfigured;
    public event Action<HostEvent>? Changed;
    public event Action<string>? Diagnostic;
    public readonly List<string> Lines = [];
    private readonly List<string> _lifecycleLines = [];
    public string[] Snapshot(){lock(Lines)return Lines.ToArray();}
    internal string[] LifecycleSnapshot(){lock(_lifecycleLines)return _lifecycleLines.ToArray();}
    public Task Finished => _completion ?? Task.CompletedTask;

    private readonly Lazy<DiagnosticFileLog> _lifecycle = new(() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "logs", "host-shell.log")));
    internal void RecordLifecycle(string message)
    {
        if (DiagnosticLogSetting.Host.Enabled)
            _lifecycle.Value.TryWrite($"shell_pid={Environment.ProcessId} generation={Generation} {message}");
        lock (_lifecycleLines)
        {
            if (_lifecycleLines.Count >= 400) _lifecycleLines.RemoveAt(0);
            _lifecycleLines.Add(message);
        }
    }
    internal ValueTask CloseLog() => _lifecycle.IsValueCreated ? _lifecycle.Value.DisposeAsync() : ValueTask.CompletedTask;
    public async Task Start(string application,string ip,int port,string backend="auto",string? fileRoot=null,string? display=null,PasswordVerifier? testVerifier=null,bool serviceInput=false, string? displayIdentity=null, string? browseScope=null)
    {
        if(Running) throw new InvalidOperationException(Strings.Get("Ui.HostProcess.Text122"));
        if(!HostListenAddress.TryParseSelection(ip,out var address,out _)||port is <1 or >65535)throw new ArgumentException(Strings.Get("Ui.HostProcess.Text464"));
        if(backend is not ("auto" or "dxgi")&&!((backend is "test-hardware" or "test-displays" or "test-clipboard" or "test-clipboard-rich" or "test-clipboard-files" or "test-session-unavailable" or "test-session-locked" or "test-session-switched" or "test-session-desktop" or "test-audio" or "test-audio-failure")&&IPAddress.IsLoopback(address)))throw new ArgumentException(Strings.Get("Ui.HostProcess.Text375"));
        var start=new ProcessStartInfo(Path.GetExtension(application).Equals(".exe",StringComparison.OrdinalIgnoreCase)?application:"dotnet") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        if(!application.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))start.ArgumentList.Add(application);
        start.ArgumentList.Add("--shell");
        if (serviceInput && !backend.StartsWith("test-", StringComparison.Ordinal)) start.Environment["RELAXDESK_SERVICE_INPUT"] = "1";
        else start.Environment.Remove("RELAXDESK_SERVICE_INPUT");
        if (testVerifier is not null && backend.StartsWith("test-", StringComparison.Ordinal))
            start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(testVerifier);
        _fileRootConfigured=!string.IsNullOrWhiteSpace(fileRoot);
        if(_fileRootConfigured){start.ArgumentList.Add("--file-root");start.ArgumentList.Add(Path.GetFullPath(fileRoot!));}
        if (browseScope != null) { start.ArgumentList.Add("--browse-scope"); start.ArgumentList.Add(browseScope); }
        if(display is not null){start.ArgumentList.Add("--display");start.ArgumentList.Add(display);}
        if(displayIdentity is not null){start.ArgumentList.Add("--display-identity");start.ArgumentList.Add(displayIdentity);}
        foreach(string value in new[]{ip,port.ToString(),backend})start.ArgumentList.Add(value);
        _stopping=false;Pending=false;SessionId=null;Lines.Clear();
        RestrictedHostLaunch.Child child;
        if (!backend.StartsWith("test-",StringComparison.Ordinal) && RestrictedHostLaunch.Required())
            child=RestrictedHostLaunch.Start(start);
        else
        {
            var ordinary=new Process { StartInfo=start };
            try
            {
                if(!ordinary.Start())throw new IOException(Strings.Get("Ui.HostProcess.Text285"));
                child=new(ordinary,ordinary.StandardInput,ordinary.StandardOutput,ordinary.StandardError);
            }
            catch {ordinary.Dispose();throw;}
        }
        _process=child.Process;
        _commandInput=child.Input;
        ++Generation;
        RecordLifecycle($"host_started pid={child.Process.Id}");
        _completion=Run(child,Generation);
        await Task.Yield();
    }

    private async Task Run(RestrictedHostLaunch.Child launch,int generation)
    {
        using var input=launch.Input;
        using var output=launch.Output;
        using var error=launch.Error;
        var child=launch.Process;
        void Emit(HostEvent value)=>Changed?.Invoke(value with{Generation=generation});
        async Task Read(StreamReader reader)
        {
            while(await reader.ReadLineAsync() is {} line)
            {
                if(line.StartsWith("SHA256 fingerprint:")||line.StartsWith("One-session pairing token:")||line.StartsWith("Connection code:"))continue;
                if(line.StartsWith("RD_EVENT "))
                {
                    using var data=JsonDocument.Parse(line[9..]);string type=data.RootElement.GetProperty("type").GetString()!;
                    string? address=data.RootElement.TryGetProperty("address",out var endpoint)?endpoint.GetString():null;
                    string? id=data.RootElement.TryGetProperty("sessionId",out var identity)?identity.GetString():null;
                    string[] features=data.RootElement.TryGetProperty("features",out var offered)&&offered.ValueKind==JsonValueKind.Array?offered.EnumerateArray().Select(feature=>feature.GetString()!).ToArray():[];
                    if(type is "approval-request" or "native-approval-request" or "locked-console-approved" or "approved")
                    {
                        if(id is not {Length:32}||!id.All(char.IsAsciiHexDigit))throw new IOException("Host request identity missing");
                        SessionId=id;
                    }
                    if (type is "approval-request" or "native-approval-request" or "locked-console-approved" or "approved")
                        Pending = type == "approval-request";
                    switch (type)
                    {
                        case "approval-request" when generation == Generation:
                            RecordLifecycle("admission_step=approval-request-received");
                            break;
                        case "listening":
                        case "session-ended" when id == SessionId:
                            SessionId = null; Pending = false;
                            break;
                    }

                    if (type == "listening" && IPAddress.TryParse(address, out var ip) &&
                        data.RootElement.GetProperty("port").TryGetInt32(out int port) && port is > 0 and <= 65535)
                        ListeningEndpoint = new(ip, port);
                    if(type!="ended")Emit(new(type,address,id,features,FullControl:data.RootElement.TryGetProperty("fullControl",out var fullControl)&&fullControl.ValueKind==JsonValueKind.True,DeviceFingerprint:data.RootElement.TryGetProperty("deviceFingerprint",out var device)?device.GetString():null,RequestId:data.RootElement.TryGetProperty("requestId",out var request)?request.GetString():null,DesktopReason:data.RootElement.TryGetProperty("desktopReason",out var desktop)?desktop.GetString():null,
                        ServerFingerprint:data.RootElement.TryGetProperty("serverFingerprint",out var server)?server.GetString():null,
                        PasswordLogin:data.RootElement.TryGetProperty("passwordLogin",out var login)&&login.ValueKind==JsonValueKind.True,
                        ReconnectOnly:data.RootElement.TryGetProperty("reconnectOnly",out var reconnect)&&reconnect.ValueKind==JsonValueKind.True, ClientPlatform:data.RootElement.TryGetProperty("clientPlatform",out var platform)?platform.GetString():null, FileName:data.RootElement.TryGetProperty("fileName",out var fileName)?fileName.GetString():null,
                        Bytes:data.RootElement.TryGetProperty("bytes",out var bytes)&&bytes.TryGetInt64(out long bytesValue)?bytesValue:0,
                        TotalBytes:data.RootElement.TryGetProperty("totalBytes",out var totalBytes)&&totalBytes.TryGetInt64(out long totalBytesValue)?totalBytesValue:0,
                        BytesPerSecond:data.RootElement.TryGetProperty("bytesPerSecond",out var speed)&&speed.TryGetDouble(out double speedValue)?speedValue:0,
                        Phase:data.RootElement.TryGetProperty("phase",out var phase)?phase.GetString():null));continue;
                }
                lock(Lines){if(Lines.Count>=200)Lines.RemoveAt(0);Lines.Add(line);}
                Diagnostic?.Invoke(line);
                if(line.StartsWith("backend="))Emit(new("streaming",SessionId:SessionId));
                if(line.StartsWith("capture_color "))Emit(new("color",line[14..],SessionId));
            }
        }
        var exited = child.WaitForExitAsync();
        var readers = new List<Task> { Read(output), Read(error) };
        try
        {
            while (readers.Count != 0)
            {
                var completed = await Task.WhenAny(readers);
                await completed;
                readers.Remove(completed);
            }
            await exited;
        }
        catch (Exception e)
        {
            RecordLifecycle($"host_bridge_failed error_type={e.GetType().Name} hresult=0x{e.HResult:X8}");
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                RecordLifecycle($"host_bridge_terminate_failed error_type={failure.GetType().Name} hresult=0x{failure.HResult:X8}");
            }
            await exited;
            try { await Task.WhenAll(readers); }
            catch { } // The bridge failure is already recorded.
            Diagnostic?.Invoke(e.Message);
        }
        finally
        {
            int? exit = child.HasExited ? child.ExitCode : null;
            RecordLifecycle($"host_exited pid={child.Id} exit_code={exit} stop_requested={_stopping}");
            if (exit is not null and not 0) Diagnostic?.Invoke($"Host exit_code={exit}");
            ListeningEndpoint = null;
            Pending = false;
            SessionId = null;
            _process = null;
            _commandInput = null;
            child.Dispose();
            Emit(new(_stopping ? "stopped" : "ended", ExitCode: exit));
        }
    }

    internal Core.Rendezvous.RelayHostProcess? RelayProcess() => _process is { } child
        ? new(child.Id, command => Send(child, command)) : null;

    private async Task Send(Process child,string command)
    {
        await _commands.WaitAsync();
        try
        {
            if(ReferenceEquals(_process,child)&&_commandInput is {} input)
            {
                await input.WriteLineAsync(command);
                await input.FlushAsync();
            }
        }
        catch(Exception e) when(e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally {_commands.Release();}
    }
    public Task Decide(bool allow,string? expectedSessionId=null,bool newDevice=false,bool remember=false)
    {
        var child=_process;string? id=expectedSessionId??SessionId;
        if(child is null||!Pending||id is null||id!=SessionId)return Task.CompletedTask;
        Pending = false;
        string decision = !allow ? "DENY" : remember ? "APPROVE_REMEMBER" : newDevice ? "APPROVE_NEW" : "APPROVE";
        RecordLifecycle($"admission_step=approval-decision command={decision}");
        return Send(child, decision + " " + id);
    }
    public Task DecideUploadConflict(string sessionId, string requestId, string action)
    {
        var child = _process;
        if (child is null || string.IsNullOrEmpty(sessionId) || sessionId != SessionId || string.IsNullOrEmpty(requestId))
            return Task.CompletedTask;
        return Send(child, $"FILE_CONFLICT {sessionId} {requestId} {action}");
    }
    public Task CancelUpload(string sessionId, string requestId)
    {
        var child = _process;
        if (child is null || string.IsNullOrEmpty(sessionId) || sessionId != SessionId || string.IsNullOrEmpty(requestId))
            return Task.CompletedTask;
        return Send(child, $"FILE_UPLOAD_CANCEL {sessionId} {requestId}");
    }
    public Task RevokeDevice(string fingerprint) =>
        _process is { } child ? Send(child, "REVOKE " + fingerprint) : Task.CompletedTask;
    public Task Disconnect(string? expectedSessionId=null)=>SessionCommand("DISCONNECT",expectedSessionId);
    public Task DisconnectForWindowsSessionChange() => SessionCommand("WINDOWS_SESSION_DISCONNECTED", null);
    public Task DisconnectForExternalRdpTakeover() => SessionCommand("EXTERNAL_RDP_TAKEOVER", null);

    private Task SessionCommand(string command,string? expectedSessionId)
    {
        var child=_process;string? id=expectedSessionId??SessionId;
        return child is null||id is null||id!=SessionId?Task.CompletedTask:Send(child,command+" "+id);
    }
    public async Task Stop()
    {
        var child=_process;if(child is null)return;_stopping=true;Pending=false;
        RecordLifecycle("host_stop_requested source=host_shell");
        try {await Send(child,"STOP");}
        catch(Exception e) when(e is IOException or ObjectDisposedException or InvalidOperationException){}
        try {await Finished.WaitAsync(TimeSpan.FromSeconds(5));}
        catch(TimeoutException){try{child.Kill(true);}catch(InvalidOperationException){}await Finished.WaitAsync(TimeSpan.FromSeconds(5));Diagnostic?.Invoke("Host graceful stop timed out; launched child tree terminated");}
    }
}
