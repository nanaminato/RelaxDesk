using System.IO.Pipes;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

public sealed class SessionAgentClient:IAsyncDisposable
{
    readonly NamedPipeClientStream pipe;
    readonly string nonce,lease;
    readonly CancellationTokenSource stop=new();
    readonly Task running;
    int healthy=1;
    int disposed;
    int secureAttentionPending;
    bool lockedConsole;
    SessionAgentClient(NamedPipeClientStream pipe,string nonce,string lease){this.pipe=pipe;this.nonce=nonce;this.lease=lease;running=Run();}
    public bool Healthy=>Volatile.Read(ref healthy)!=0;
    public Task Completion=>running;
    public int? InputWorkerPid { get; private init; }
    internal void RequestSecureAttention()
    {
        if (!lockedConsole || !Healthy) throw new IOException("Locked console service lease unavailable");
        Interlocked.Exchange(ref secureAttentionPending, 1);
    }
    public static async Task<SessionAgentClient> ConnectLockedConsoleInput(Guid grant, string deviceKey, string tlsFingerprint,
        Func<byte[], CancellationToken, Task<byte[]>> prove, Func<CancellationToken, Task<string>> selectDisplay, CancellationToken ct, string? userName = null, byte[]? password = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(16));
        var token = deadline.Token;
        var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, token);
        try
        {
            string nonce = grant.ToString("N");
            await ProveLockedConsoleDevice(pipe, nonce, deviceKey, tlsFingerprint, prove, token, userName, password);
            return await RequestInput(pipe, nonce, await selectDisplay(token), token, lockedConsole: true);
        }
        catch { pipe.Dispose(); throw; }
    }

    static async Task ProveLockedConsoleDevice(NamedPipeClientStream pipe, string registrationNonce, string deviceKey,
        string tlsFingerprint, Func<byte[], CancellationToken, Task<byte[]>> prove, CancellationToken token, string? userName, byte[]? password,
        bool direct = false)
    {
        LocalAgentPipe.AuthenticateServer(pipe);
        await SessionAgentProtocol.Write(pipe, new(direct ? SessionAgentProtocol.RdpDirectRequest : "locked-console-prove", registrationNonce), token);
        await Wire.Write(pipe, new("locked-console-profile-v1", Text: tlsFingerprint, DeviceKey: deviceKey, Origin: userName, Data: password), token);
        var challenge = await Wire.Read(pipe, token, 2048);
        if (challenge.Data is not { Length: 32 } nonce || challenge != new Packet(FullControlProtocol.LockedConsoleChallenge, Data: nonce))
            throw new InvalidDataException("Invalid broker locked console challenge");
        var proof = await prove(nonce, token);
        if (proof.Length != 64) throw new InvalidDataException("Invalid locked console proof");
        await Wire.Write(pipe, new(FullControlProtocol.LockedConsoleProof, Data: proof), token);
        if (direct) return;
        var result = await Wire.Read(pipe, token, 2048);
        if (result == new Packet(FullControlProtocol.LockedConsoleUnsupported))
            throw new HostAdmissionException(FullControlProtocol.LockedConsoleUnsupported);
        if (result == new Packet(FullControlProtocol.LockedConsoleOccupied))
            throw new HostAdmissionException(FullControlProtocol.LockedConsoleOccupied);
        if (result != new Packet("locked-console-device-verified-v1"))
            throw new IOException("Broker rejected locked console device");
    }

    public static async Task<bool> RequestDirectRdp(string deviceKey, string pin,
        Func<byte[], CancellationToken, Task<byte[]>> prove, Action<string> notifyShell,
        CancellationToken ct, string? userName, byte[]? password)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        string id = Guid.NewGuid().ToString("N");
        using var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        await ProveLockedConsoleDevice(pipe, id, deviceKey, pin, prove, deadline.Token, userName, password, direct: true);
        var grant = await SessionAgentProtocol.Read(pipe, deadline.Token);
        if (!UseDirectGrant(grant, id, deadline)) return false;
        notifyShell(id);
        return await SessionAgentProtocol.Read(pipe, deadline.Token) == new SessionAgentPacket(SessionAgentProtocol.RdpDirectReady, id);
    }

    public static async Task<bool> ConsumeDirectRdp(string id, Func<CancellationToken, Task<bool>> attach, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
        using var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        LocalAgentPipe.AuthenticateServer(pipe);
        await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.RdpDirectConsume, id), deadline.Token);
        var grant = await SessionAgentProtocol.Read(pipe, deadline.Token);
        if (!UseDirectGrant(grant, id, deadline)) return false;
        var finished = SessionAgentProtocol.Read(pipe, deadline.Token);
        var attaching = attach(deadline.Token);
        if (await Task.WhenAny(finished, attaching) == finished)
        {
            await deadline.CancelAsync();
            try { await attaching; } catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            return false;
        }
        bool success = await attaching;
        await SessionAgentProtocol.Write(pipe, new(success ? SessionAgentProtocol.RdpDirectReady : SessionAgentProtocol.RdpDirectFailed, id), deadline.Token);
        return success && await finished == new SessionAgentPacket(SessionAgentProtocol.RdpDirectReady, id);
    }

    static bool UseDirectGrant(SessionAgentPacket packet, string id, CancellationTokenSource deadline)
    {
        long remaining = packet.Sequence - Environment.TickCount64;
        if (packet != new SessionAgentPacket(SessionAgentProtocol.RdpDirectGrant, id, packet.Sequence) ||
            remaining is <= 0 or > RdpDirectAttempt.WindowMilliseconds) return false;
        deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        return true;
    }
    public static async Task<SessionAgentClient> ConnectInput(AdminInputLaunchRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        try
        {
            LocalAgentPipe.AuthenticateServer(pipe);
            string nonce = request.Grant.ToString("N");
            await SessionAgentProtocol.Write(pipe, new("input-register", nonce), deadline.Token);
            return await RequestInput(pipe, nonce, request.Display, deadline.Token);
        }
        catch { pipe.Dispose(); throw; }
    }
    static async Task<SessionAgentClient> RequestInput(NamedPipeClientStream pipe, string nonce, string display, CancellationToken ct, bool lockedConsole = false)
    {
        await Wire.Write(pipe, new("service-input-display-v1", Text: display), ct);
        var response = await SessionAgentProtocol.Read(pipe, ct);
        if (!SessionAgentProtocol.Identifier(response.Lease) || response.Sequence is <= 0 or > int.MaxValue ||
            response != new SessionAgentPacket("input-started", nonce, response.Sequence, response.Lease))
            throw new IOException("Service input launch rejected; update/repair the system service.");
        return new(pipe, nonce, response.Lease!) { InputWorkerPid = (int)response.Sequence, lockedConsole = lockedConsole };
    }
    /// <summary>
    /// Asks the installed broker whether this Windows session may be attached
    /// through the loopback RDP path. The broker checks its machine policy and
    /// the authenticated pipe identity; the shell only attaches on approval.
    /// </summary>
    public static async Task<bool> AuthorizeRdpAttach(uint session, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var pipe = await LocalAgentPipe.Connect(LocalAgentPipe.Name, deadline.Token);
        try
        {
            LocalAgentPipe.AuthenticateServer(pipe);
            string nonce = Guid.NewGuid().ToString("N");
            await SessionAgentProtocol.Write(pipe, new("rdp-attach-authorize", nonce, session), deadline.Token);
            var response = await SessionAgentProtocol.Read(pipe, deadline.Token);
            if (response == new SessionAgentPacket("rdp-attach-authorized-v1", nonce, session)) return true;
            if (response == new SessionAgentPacket("rdp-attach-denied-v1", nonce, session)) return false;
            throw new IOException("Broker rejected RDP attach authorization request");
        }
        finally { pipe.Dispose(); }
    }

    public static Task<SessionAgentClient> Connect(CancellationToken ct)=>ConnectInternal(LocalAgentPipe.Name,null,ct);
    public static Task<SessionAgentClient> ConnectTest(string name,int expectedPid,CancellationToken ct)
    {
        if(name==LocalAgentPipe.Name||expectedPid<=0)throw new ArgumentException("Explicit test endpoint required");
        return ConnectInternal(name,expectedPid,ct);
    }
    static async Task<SessionAgentClient> ConnectInternal(string name,int? expectedPid,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
        var pipe=await LocalAgentPipe.Connect(name,deadline.Token);
        try
        {
            LocalAgentPipe.AuthenticateServer(pipe,expectedPid);
            string nonce=Guid.NewGuid().ToString("N");await SessionAgentProtocol.Write(pipe,new("register",nonce),deadline.Token);
            var response=await SessionAgentProtocol.Read(pipe,deadline.Token);
            if(!SessionAgentProtocol.Identifier(response.Lease)||response!=new SessionAgentPacket("registered",nonce,Lease:response.Lease))throw new IOException("Broker registration rejected");
            return new(pipe,nonce,response.Lease!);
        }
        catch{pipe.Dispose();throw;}
    }
    async Task Run()
    {
        try
        {
            long sequence=0;
            while(true)
            {
                await Task.Delay(SessionAgentProtocol.HeartbeatInterval,stop.Token);
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
                if(sequence==long.MaxValue)throw new IOException("Agent sequence exhausted");
                string kind = Interlocked.Exchange(ref secureAttentionPending, 0) == 0 ? "heartbeat" : "locked-console-sas";
                await SessionAgentProtocol.Write(pipe,new(kind,nonce,++sequence,lease),deadline.Token);
                var response=await SessionAgentProtocol.Read(pipe,deadline.Token);
                if(response==new SessionAgentPacket("stopped",nonce,Lease:lease))throw new IOException("Broker ended the agent lease");
                if(response!=new SessionAgentPacket("alive",nonce,sequence,lease))throw new IOException("Invalid broker heartbeat acknowledgement");
            }
        }
        finally{Interlocked.Exchange(ref healthy,0);pipe.Dispose();}
    }
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        await stop.CancelAsync();pipe.Dispose();try{await running;}catch(Exception){/* Completion retains the causal worker failure for its observer. */}finally{stop.Dispose();}
    }
}
