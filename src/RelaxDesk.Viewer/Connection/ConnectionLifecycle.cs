using RelaxDesk.SharedUI;
using System.Diagnostics;
using System.IO;
using System.Net;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private CancellationTokenSource? _connectionRun;
    private ConnectionPhase _connectionPhase;
    private int _connectionGeneration;

    private sealed record ConnectionTarget(string Host, int Port, bool Strict, string Pin, string Token, string[] Features, bool FullScreen = false,int DisplayVersion=DisplayProtocol.TopologyVersion,NetworkMode Network=NetworkMode.Auto,bool FullControl=false,string? UserName=null,DeviceRelayTarget? Relay=null, bool RgbLossless=false, bool H264444=false, IReadOnlyList<ConnectionEndpoint>? AdditionalDirectEndpoints=null, Guid DeviceProfileId=default, ConnectionPathPreference PathPreference=ConnectionPathPreference.Automatic, ConnectionEndpoint? RequiredDirectEndpoint=null, bool RecoverUdpAfterTcpReconnect=false, IReadOnlyList<DeviceRelayTarget>? DirectoryAliases=null, bool Hevc444=false, bool HybridTextRefinement=false, ChromaBackendPreference ChromaBackend=ChromaBackendPreference.InProcess, AddressFamilyPreference AddressPreference=default)
    {
        public Guid? ResumeSignInGrant { get; init; }
        public override string ToString() => "ConnectionTarget [credentials redacted]";
    }

    private sealed record SignInHandoff(Guid Grant, ConnectionEndpoint? Endpoint, DeviceRelayTarget? Relay);

    private sealed record AttemptResult(Exception? Error, bool Established, string Pin, string[] Features, bool FullScreen, bool Stable,
        bool RequiresTcpRecovery, bool RouteChanged = false, SignInHandoff? Handoff = null, bool EndAfterSignIn = false);

    private void StopConnection()
    {
        _reconnectCover?.ClearFrame();
        _connectionRun?.Cancel();
        _session?.Cancel();
    }

    private void SetConnectionPhase(ConnectionPhase phase)
    {
        bool changed = _connectionPhase != phase;
        _connectionPhase = phase;
        ManagedPhaseChanged?.Invoke(phase);
        if (phase == ConnectionPhase.Connected) ClearConnectionError();
        LocalizedText.Bind(status,"Text",()=>phase switch
        {
            ConnectionPhase.Connecting => Strings.Get("Ui.ConnectionLifecycle.Text367"),
            ConnectionPhase.Authenticating => Strings.Get("Ui.ConnectionLifecycle.Text369"),
            ConnectionPhase.AwaitingApproval => Strings.Get("Ui.ConnectionLifecycle.Text508"),
            ConnectionPhase.Negotiating => Strings.Get("Ui.ConnectionLifecycle.Text356"),
            ConnectionPhase.Connected => Strings.Get("Viewer.StatusAuthorized"),
            ConnectionPhase.Disconnected => Strings.Get("Ui.App.Text223"),
            _ => status.Text
        });
        bool busy = phase is ConnectionPhase.Connecting or ConnectionPhase.Authenticating
            or ConnectionPhase.AwaitingApproval or ConnectionPhase.Negotiating or ConnectionPhase.Reconnecting;
        UpdateConnectionMotion(busy, animateStatus: changed);
    }

    private async Task ConnectVideo(bool fullControl = false,
        Func<ConnectionTarget, string?, CancellationToken, Action, Task<AttemptResult>>? attemptForVerification = null)
    {
        if (_connectionRun is not null) return;
        ClearConnectionError();
        var relay = _relayTarget;
        ConnectionEndpoint? endpoint;
        int number;
        if (relay is not null) { number = 48200; endpoint = new(relay.DeviceId, number); }
        else if (!int.TryParse(port.Text, out number) || !ConnectionHistory.TryEndpoint(host.Text.Trim(), number, out endpoint))
        { LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text461"); ShowConnectionError(new FormatException("Invalid endpoint"), "configuration"); return; }
        var target = new ConnectionTarget(endpoint.Address, number, pinnedConnection.IsChecked == true, fingerprint.Text, token.Password, RequestedFeatures(), _fullScreen || startFullScreen.IsChecked == true,DisplayProtocol.TopologyVersion,networkMode.SelectedIndex switch { 1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto }, fullControl);
        if (relay is not null || !App.VerificationMode || !(IPAddress.TryParse(endpoint.Address, out var address) && IPAddress.IsLoopback(address)) || loginName.Text.Length != 0)
        {
            string name = loginName.Text.Trim();
            if (!PasswordVerifier.ValidUserName(name) || !PasswordVerifier.ValidPasswordLength(target.Token.Length))
            {
                LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text462",PasswordVerifier.MinimumPasswordLength,PasswordVerifier.MaximumPasswordLength);
                return;
            }
            string pin = _smoke?.SavedUserName is not null ? _smoke.Fingerprint :
                PasswordLoginSettings.ReadServerPin(relay is null ? endpoint.ToString() : RelayStorageKey(relay)) ?? "";
            target = target with { UserName = name, Pin = pin,
                FullControl = true, Relay = relay, Network = relay is not null && target.Network != NetworkMode.Tcp ? NetworkMode.Auto : target.Network };
            token.Clear();
        }
        switch (pictureMode.SelectedIndex)
        {
            case 4:
                target = target with { RgbLossless = true };
                break;
            case 5:
                target = target with { H264444 = true };
                break;
            case 6:
                target = target with { Hevc444 = true };
                break;
            case 7:
                target = target with { HybridTextRefinement = true };
                break;
        }
        target = target with { ChromaBackend = _preferences.ChromaBackend };

        if (_smoke?.RequireUdp == true) target = target with { Network = NetworkMode.Udp };
        await RunConnection(target, attemptForVerification);
    }

    private async Task RunConnection(ConnectionTarget target,
        Func<ConnectionTarget, string?, CancellationToken, Action, Task<AttemptResult>>? attemptForVerification = null)
    {
        bool remember = rememberCredentials.IsChecked == true, credentialSaved = false;
        ViewerPreferences connectionPreferences = _preferences;
        var connectAttempt = attemptForVerification ?? ((attemptTarget, pin, token, connected) =>
            ConnectVideoAttempt(attemptTarget, pin, token, connected, connectionPreferences));
        var originalTarget = target;
        using var lifetime = new CancellationTokenSource(); _connectionRun = lifetime;
        _connectionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connect.IsEnabled = connectionCard.IsEnabled = false; disconnect.IsEnabled = true;
        string? approvedPin = null; int retry = 0, pendingAdmissions = 0;
        bool recoveringDesktop = false, recoveringNetwork = false;
        Stopwatch? outage = null;
        using var recoveryBudget = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try
        {
            while (true)
            {
                var result = await connectAttempt(target, approvedPin,
                    retry > 0 ? recoveryBudget.Token : lifetime.Token, () =>
                    {
                        recoveryBudget.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (_smoke?.BitmapProbeCodec is not null || _smoke?.GatewayProbe == true) return;
                        if (!_managedComputer && target.Relay is null) QueueConnectionHistory(target.Host, target.Port);
                        if (!credentialSaved)
                        {
                            if (_managedComputer) ManagedConnected?.Invoke(_managedSessionFingerprint);
                            else SaveConnectedCredential(target, remember);
                            credentialSaved = true;
                        }
                    });
                if (result.Established)
                {
                    // After the desktop has authenticated, ordinary recovery can
                    // use the saved routing preferences again.
                    if (target.ResumeSignInGrant.HasValue) target = originalTarget;
                    approvedPin = result.Pin;
                    target = target with { Token = target.UserName is null ? "" : target.Token, Pin = approvedPin, Features = result.Features, FullScreen = result.FullScreen };
                    // Briefly successful handshakes must not permit endless reconnect loops.
                    if (result.Stable) { retry = 0; outage = null; recoveringDesktop = false; recoveringNetwork = false; }
                }
                if (lifetime.IsCancellationRequested) { SetConnectionPhase(ConnectionPhase.Disconnected); break; }
                if (recoveryBudget.IsCancellationRequested)
                { SetConnectionPhase(ConnectionPhase.Failed); LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text433"); break; }
                if (result.Error is null || result.EndAfterSignIn) { SetConnectionPhase(ConnectionPhase.Disconnected); break; }
                if (result is { Established: true, Handoff: { } handoff } && target.UserName is not null &&
                    ConnectionRecovery.IsTransient(result.Error))
                {
                    // Freeze the authenticated route for the entire handoff. The old
                    // worker may disappear before sending any terminal packet.
                    target = target with
                    {
                        ResumeSignInGrant = handoff.Grant, Relay = handoff.Relay, AdditionalDirectEndpoints = null,
                        DirectoryAliases = null, RequiredDirectEndpoint = handoff.Endpoint,
                        PathPreference = handoff.Relay is null ? ConnectionPathPreference.SpecifiedDirect : ConnectionPathPreference.RelayOnly
                    };
                    ViewerSessionLog.Record("signin-desktop-wait");
                }
                bool signingIn = target.ResumeSignInGrant.HasValue;
                var transportRecovery = ConnectionRecovery.EvaluateTransportFailure(result.Error, approvedPin is not null,
                    result.RequiresTcpRecovery, recoveringNetwork, result.RouteChanged, target.Relay is not null);
                recoveringNetwork = transportRecovery.RecoveringNetwork;
                if (transportRecovery.ForceTcp && target.Network != NetworkMode.Udp)
                    target = target with { RecoverUdpAfterTcpReconnect = target.RecoverUdpAfterTcpReconnect ||
                        target.Network == NetworkMode.Auto, Network = NetworkMode.Tcp };
                bool retryDesktop = target.UserName is not null && ConnectionRecovery.CanRetryDesktop(result.Error, recoveringDesktop);
                bool retryAllowed = signingIn ? ConnectionRecovery.CanRetrySignIn(result.Error) : retryDesktop || transportRecovery.Retry;
                bool probeRetry = _smoke is { GatewayProbe: true, RequireUdp: true } && retry == 0 && transportRecovery.Retry;
                if (approvedPin is null || !PipelineAllowsReconnect || !retryAllowed || (_smoke is not null && !_smoke.ReconnectTest && !probeRetry))
                {
                    SetConnectionPhase(result.Error is RemoteSessionEndedException ? ConnectionPhase.Disconnected : ConnectionPhase.Failed);
                    LocalizedText.Bind(status,"Text",()=>result.Error switch
                    {
                        HostAdmissionException { Reason: "admission-busy-v5" } => Strings.Get("Admission.Busy"),
                        HostAdmissionException { Reason: "admission-pending-v5" } => Strings.Get("Admission.Pending"),
                        HostAdmissionException { Reason: "admission-rate-limited-v5" } => Strings.Get("Admission.RateLimited"),
                        HostAdmissionException { Reason: "admission-stale-v5" } => Strings.Get("Admission.Stale"),
                        HostAdmissionException { Reason: "admission-desktop-unavailable-v5" } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
                        HostAdmissionException { Reason: "admission-rdp-taken-over-v1" } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
                        HostAdmissionException { Reason: FullControlProtocol.LockedConsoleUnsupported } => Strings.Get("Host.ConsoleAttachUnsupported"),
                        HostAdmissionException { Reason: FullControlProtocol.LockedConsoleOccupied } => Strings.Get("Host.ConsoleOccupied"),
                        HostAdmissionException { Reason: "takeover-cancel-v5" } => Strings.Get("Admission.Cancelled"),
                        HostAdmissionException { Reason: TotpExchange.Cancelled } => Strings.Get("Admission.Cancelled"),
                        HostAdmissionException { Reason: TotpExchange.Rejected } => Strings.Get("Admission.TotpRejected"),
                        HostAdmissionException { Reason: FullControlProtocol.InvalidAddressPolicy } => Strings.Get("Devices.FamilyInvalid"),
                        HostAdmissionException { Reason: FullControlProtocol.UpdateRequired } => Strings.Get("Admission.UpdateRequired"),
                        HostAdmissionException { Reason: VideoSettingsProtocol.PolicyUnavailableKind } => Strings.Get("Admission.VideoPolicyUnavailable"),
                        RemoteSessionEndedException { Reason: SessionEndReason.ReplacedByViewer } => Strings.Get("Admission.Replaced"),
                        HostConsentRejectedException => Strings.Get("Ui.ConnectionLifecycle.Text028"),
                        PasswordLoginRejectedException => Strings.Get("Ui.ConnectionLifecycle.Text150"),
                        FullControlInputUnavailableException => Strings.Get("Ui.ConnectionLifecycle.Text036"),
                        DirectAddressFamilyUnavailableException => Strings.Get("Devices.FamilyUnavailable"),
                        RequiredConnectionPathUnavailableException => Strings.Get("Devices.RequiredPathUnavailable"),
                        UdpMediaUnavailableException { Reason: UdpMediaFailure.LocalUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text333"),
                        UdpMediaUnavailableException { Reason: UdpMediaFailure.HostUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text034"),
                        UdpMediaUnavailableException => Strings.Get("Ui.ConnectionLifecycle.Text286"),
                        RemoteSessionEndedException { Reason: SessionEndReason.WindowsLocked } => Strings.Get("Ui.ConnectionLifecycle.Text031"),
                        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionChanged } => Strings.Get("Ui.ConnectionLifecycle.Text027"),
                        RemoteSessionEndedException { Reason: SessionEndReason.WindowsDesktopUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text038"),
                        RemoteSessionEndedException { Reason: SessionEndReason.InputWorkerUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text037"),
                        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text035"),
                        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionDisconnected } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
                        RemoteSessionEndedException { Reason: SessionEndReason.ExternalRdpTookOver } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
                        RemoteSessionEndedException { Reason: SessionEndReason.MaximumDuration } => Strings.Get("Session.MaximumDurationReached"),
                        RemoteSessionEndedException { Reason: SessionEndReason.InputIdleTimeout } => Strings.Get("Session.InputIdleTimeoutReached"),
                        RemoteSessionEndedException => Strings.Get("Ui.ConnectionLifecycle.Text029"),
                        System.Security.Authentication.AuthenticationException => Strings.Get("Ui.ConnectionLifecycle.Text296"),
                        InvalidDataException => Strings.Get("Ui.ConnectionLifecycle.Text088"),
                        _ => Strings.Get("Ui.ConnectionLifecycle.Text485") + result.Error.Message
                    });
                    if (result.Error is not RemoteSessionEndedException && PipelineFailureText is { } pipelineText) status.Text = pipelineText;
                    break;
                }
                if (outage is null) outage = Stopwatch.StartNew();
                recoveringDesktop |= retryDesktop;
                retry++;
                if (signingIn && result.Error is HostAdmissionException) pendingAdmissions++;
                var delay = signingIn ? ConnectionRecovery.SignInDelay(retry, outage.Elapsed, pendingAdmissions)
                    : ConnectionRecovery.Delay(retry, outage.Elapsed, Random.Shared.NextDouble());
                if (delay is null || recoveryBudget.IsCancellationRequested)
                { SetConnectionPhase(ConnectionPhase.Failed); LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text434"); break; }
                var remaining = ConnectionRecovery.RecoveryWindow - outage.Elapsed;
                if (remaining <= TimeSpan.Zero)
                { SetConnectionPhase(ConnectionPhase.Failed); LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text433"); break; }
                recoveryBudget.CancelAfter(remaining);
                SetConnectionPhase(ConnectionPhase.Reconnecting);
                LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text486",delay.Value.TotalSeconds,retry,signingIn ? ConnectionRecovery.SignInRetries : ConnectionRecovery.MaximumRetries);
                ViewerSessionLog.Record("reconnect-wait");
                await Task.Delay(delay.Value, recoveryBudget.Token);
            }
        }
        catch (OperationCanceledException)
        { SetConnectionPhase(lifetime.IsCancellationRequested ? ConnectionPhase.Disconnected : ConnectionPhase.Failed); if (!lifetime.IsCancellationRequested) LocalizedText.Bind(status,"Text","Ui.ConnectionLifecycle.Text433"); }
        finally
        {
            lifetime.Cancel();
            FinishReconnectView(resumed: false);
            _reconnectDisplays.Clear();
            await DiscardInterruptedFiles();
            _connectionRun = null;
            connect.IsEnabled = connectionCard.IsEnabled = true; disconnect.IsEnabled = false;
            if (!_managedComputer) LoadSavedCredential(endpointChanged: false);
            _connectionEnded.TrySetResult();
        }
    }
}
