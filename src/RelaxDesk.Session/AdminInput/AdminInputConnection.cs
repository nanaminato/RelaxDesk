using System.IO.Pipes;
using System.Security;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Broker;

namespace RelaxDesk.Session.AdminInput;

public sealed class AdminInputConsentDeniedException() : IOException("Local connection consent was declined");

// The caller creates the single-instance server before launching the installed
// worker. It supplies the PID from the launched process, never from the peer.
public sealed class AdminInputConnection : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly string _binding;
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationTokenSource _stoppingHeartbeat = new();
    private readonly SemaphoreSlim _writer = new(1);
    private readonly Task _heartbeat;
    private SessionAgentClient? _serviceLease;
    private Task? _serviceWatch;
    private long _sequence;
    private string? _selectedDisplay;
    private int _closing;

    private AdminInputConnection(NamedPipeServerStream pipe, Guid grant, bool supportsTextInjectionPolicy)
    {
        _pipe = pipe;
        _binding = grant.ToString("N");
        SupportsTextInjectionPolicy = supportsTextInjectionPolicy;
        _heartbeat = RunHeartbeat();
    }

    public Task Completion => _heartbeat;
    public ServiceDesktopConnection? Desktop { get; internal set; }
    public bool LockedConsole { get; internal set; }
    public bool SupportsTextInjectionPolicy { get; }
    internal void FailDesktop() => Close();

    public bool RequestSecureAttention(long desktopEpoch)
    {
        if (!LockedConsole || _serviceLease is null || Desktop is not { } desktop ||
            desktopEpoch <= 0 || desktop.InputEpoch != desktopEpoch || desktop.Epoch != desktopEpoch)
            return false;
        _serviceLease.RequestSecureAttention();
        return true;
    }

    public static async Task<AdminInputConnection> Accept(NamedPipeServerStream server, Guid grant,
        int? workerPid, CancellationToken cancellation, string? workerImage = null, string? elevatedOwner = null, bool systemWorker = false, uint? signInSession = null)
    {
        try
        {
            if (grant == Guid.Empty) throw new ArgumentException("Administrator grant required", nameof(grant));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(elevatedOwner is null ? 15 : 45));
            await server.WaitForConnectionAsync(deadline.Token);
            var ready = await Wire.Read(server, deadline.Token, 2048);
            LocalAgentPipe.AuthenticateAdminWorker(server, workerPid, workerImage, elevatedOwner, systemWorker, signInSession);
            string binding = grant.ToString("N");
            if (elevatedOwner is not null && ready == new Packet("admin-input-consent-denied", Origin: binding))
                throw new AdminInputConsentDeniedException();
            bool supportsTextPolicy = ready.Capabilities is [TextInjectionProtocol.Capability];
            if ((ready.Capabilities is not null && !supportsTextPolicy) ||
                ready with { Capabilities = null } != new Packet(AdminInputChannel.Ready, Origin: binding))
                throw new SecurityException("Administrator worker readiness rejected");
            deadline.Token.ThrowIfCancellationRequested();
            return new(server, grant, supportsTextPolicy);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    internal void BindServiceLease(SessionAgentClient lease)
    {
        _serviceLease = lease;
        _serviceWatch = Watch();
        async Task Watch()
        {
            try { await lease.Completion.WaitAsync(_closed.Token); }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
            catch (Exception) { }
            Close();
        }
    }

    public Task<bool> Send(RemoteInput input, CancellationToken cancellation, long desktopEpoch = 0,
        string? display = null, Func<bool>? stillAuthorized = null)
    {
        if (!InputProtocol.Valid(input)) throw new InvalidDataException("Invalid administrator input command");
        if (display is not null && !AdminInputChannel.ValidDisplay(display))
            throw new InvalidDataException("Invalid administrator input display");
        return Write("admin-input", input, cancellation, desktopEpoch: desktopEpoch, display: display, stillAuthorized: stillAuthorized);
    }

    public Task SelectDisplay(string display, CancellationToken cancellation)
    {
        if (!AdminInputChannel.ValidDisplay(display)) throw new InvalidDataException("Invalid administrator input display");
        return Write("admin-input-display", null, cancellation, display);
    }

    public Task Release(CancellationToken cancellation) => Write("admin-input-release", null, cancellation);

    public async Task End(CancellationToken cancellation)
    {
        _stoppingHeartbeat.Cancel();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await _heartbeat.WaitAsync(deadline.Token);
            await _writer.WaitAsync(deadline.Token);
            try
            {
                await Wire.Write(_pipe, new("admin-input-end", checked(++_sequence), Origin: _binding), deadline.Token);
                if (await Wire.Read(_pipe, deadline.Token, 2048) != new Packet("admin-input-ended", _sequence, Origin: _binding))
                    throw new IOException("Administrator worker did not acknowledge input release");
            }
            finally { _writer.Release(); }
        }
        catch (OperationCanceledException error) when (!_closed.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new IOException("Administrator worker release acknowledgement timed out", error);
        }
        finally { Close(); }
    }

    private async Task<bool> Write(string kind, RemoteInput? input, CancellationToken cancellation, string? text = null,
        long desktopEpoch = 0, string? display = null, Func<bool>? stillAuthorized = null)
    {
        _stoppingHeartbeat.Token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        await _writer.WaitAsync(deadline.Token);
        try
        {
            _stoppingHeartbeat.Token.ThrowIfCancellationRequested();
            deadline.Token.ThrowIfCancellationRequested();
            if (!CanSend()) return false;
            try
            {
                // Reserve the writer once, so a topology release cannot overtake
                // an admitted input between display selection and its write.
                if (display is not null && _selectedDisplay != display)
                {
                    await Wire.Write(_pipe, new("admin-input-display", checked(++_sequence), Text: display, Origin: _binding), deadline.Token);
                    _selectedDisplay = display;
                    if (!CanSend()) return false;
                }
                await Wire.Write(_pipe, new(kind, checked(++_sequence), Text: text, Origin: _binding, Input: input,
                    Revision: input is not null && Desktop is not null ? desktopEpoch : 0), deadline.Token);
                if (kind == "admin-input-display") _selectedDisplay = text;
                return true;
            }
            catch
            {
                // A partial record cannot safely be followed by another record.
                Close();
                throw;
            }
        }
        finally { _writer.Release(); }

        bool CanSend() => (stillAuthorized?.Invoke() ?? true) &&
            (input is null || Desktop is not { } desktop ||
             desktopEpoch > 0 && desktop.InputEpoch == desktopEpoch && desktop.Epoch == desktopEpoch);
    }

    private async Task RunHeartbeat()
    {
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, _stoppingHeartbeat.Token);
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), delay.Token);
                await Write("admin-input-heartbeat", null, _closed.Token);
            }
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch { Close(); throw; }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _closed.Cancel();
        Desktop?.Dispose();
        _pipe.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        try { await _heartbeat; }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        if (_serviceWatch is not null) await _serviceWatch;
        if (_serviceLease is not null) await _serviceLease.DisposeAsync();
    }
}
