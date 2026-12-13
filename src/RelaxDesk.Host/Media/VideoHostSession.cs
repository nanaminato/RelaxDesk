using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Threading.Channels;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Host.Verification;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Rdp;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Host.Media;

internal static class VideoHostSession
{
    private sealed record DesktopBinding(long Epoch, long DisplayGeneration);

    private sealed record QueuedFrame(MediaFrame Frame, long EnqueuedAt, byte[]? Rgb = null, long PauseRevision = 0);

    private readonly record struct RetiringBitrateEncoder(H264Encoder Encoder, int Target, int Ceiling, int PreviousStatus, double InitMs) : IDisposable
    {
        public void Dispose()
        {
            long started = Stopwatch.GetTimestamp();
            Encoder.Dispose();
            double disposeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            HostSessionLog.Write(FormattableString.Invariant(
                $"adaptive_bitrate target={Target} ceiling={Ceiling} applied=True method=recreate previous_hresult=0x{PreviousStatus:X8} mft_init_ms={InitMs:F2} previous_dispose_ms={disposeMs:F2}"));
        }
    }

    private sealed class IceAttemptNetworkWatch : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _lifetime;
        private bool _disposed;

        public IceAttemptNetworkWatch(CancellationToken session)
        {
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
            NetworkChange.NetworkAddressChanged += AddressChanged;
            NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
        }

        public CancellationToken Token => _lifetime.Token;

        private void AddressChanged(object? sender, EventArgs args) => Cancel();
        private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => Cancel();

        public void Cancel()
        {
            lock (_sync)
                if (!_disposed) _lifetime.Cancel();
        }

        public void Dispose()
        {
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _lifetime.Dispose();
            }
        }
    }

    private sealed record RecoveredPath(WindowsQuicDatagrams Datagrams, DatagramVideoChannel Video, int Budget)
    {
        public QuicBitrateController Adaptation { get; } = new();
    }

    private sealed record RecoveryProbe(long Attempt)
    {
        public TaskCompletionSource<Packet> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> IceDescription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public static async Task Run(TcpListener listener, TcpClient controlSocket, SslStream control, HostMediaIdentity identity,
        Packet hello, string backend, CancellationToken stop, string[]? grantedFeatures = null, string? selectedFileRoot = null, FileTransferResumeStore? fileResumes=null,string? selectedDisplay=null,AdminInputConnection? elevated=null,string? shellSessionId=null, AttachmentRouter? attachments=null,
        SingleSessionAdmission.Lease? lease=null, SingleSessionAdmission? admission=null,
        WindowsDisplaySelection? testDisplay=null, WindowsDisplaySelection? lockedDisplay=null, ShellBridge.Session? shellSession=null,
        Func<string?>? commitAdmission=null, HostMicrophoneDriver? microphoneDriver = null, bool splitStack = false,
        string? deviceFingerprint = null, HostSessionDeadline? sessionDeadline = null, bool chromaShortGopFixture = false,
        string? expectedDisplayIdentity = null)
    {
        var recordInputActivity = sessionDeadline?.RecordInput;
        var certificate = identity.Certificate;
        string[] capabilities = (hello.Capabilities ?? []).Intersect(["h264", "deflate"]).ToArray();
        if (capabilities.Length == 0) throw new InvalidDataException("No common media codec");
        bool synthetic = backend.StartsWith("test-", StringComparison.Ordinal);
        bool microphoneFixture = backend == "test-microphone" &&
            hello.MicrophoneFormat == MicrophoneProtocol.Format && File.Exists(Path.Combine(AppContext.BaseDirectory, "opus.dll"));
        if (synthetic && (!IsLoopback(controlSocket.Client.LocalEndPoint) || !IsLoopback(controlSocket.Client.RemoteEndPoint)))
            throw new AuthenticationException("Synthetic video testing is loopback-only");
        if (testDisplay is not null && !synthetic) throw new InvalidOperationException("Fixture display requires synthetic capture");
        VideoPolicy videoPolicy;
        try
        {
            videoPolicy = synthetic ? backend switch
            {
                "test-video-policy" => new(15, 2_000_000, 720),
                "test-video-codec-policy" => new(ForceSoftwareEncoder: true, AllowH264444: false, AllowRgbLossless: false),
                _ => new()
            } : HostVideoPolicyStore.CurrentUser().Load();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            HostSessionLog.Write($"video_policy_invalid type={error.GetType().Name}");
            await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
            return;
        }
        if (!videoPolicy.AllowRgbLossless)
            capabilities = capabilities.Where(codec => codec != "deflate").ToArray();
        if (capabilities.Length == 0)
        {
            await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
            return;
        }
        var originalDesktop = synthetic ? null : WindowsSessionAccess.Read();
        bool lockedConsole = elevated?.LockedConsole == true;
        if (!lockedConsole && capabilities is ["deflate"] &&
            hello.Capabilities?.Contains(LosslessRgbTiles.Capability) == true)
            {
            capabilities = [.. capabilities, LosslessRgbTiles.Capability];
            if (hello.Network is null && hello.Capabilities.Contains(LosslessRgbDelta.Capability))
                capabilities = [.. capabilities, LosslessRgbDelta.Capability];
        }
        void CheckServiceDesktop(WindowsSessionSnapshot snapshot)
        {
            if (lockedConsole && snapshot.IsActiveLockedConsole)
            {
                if (snapshot.SessionChangeFrom(originalDesktop!) is { } change)
                    throw new WindowsSessionUnavailableException(change);
                return;
            }
            snapshot.EnsureBrokerLeaseAllowedFrom(originalDesktop!);
        }
        if (lockedConsole && !synthetic)
        {
            if (originalDesktop is null || originalDesktop.SessionId != originalDesktop.ConsoleSessionId)
                throw new WindowsSessionUnavailableException("physical-console-session-changed");
            CheckServiceDesktop(originalDesktop);
            if (elevated?.Desktop?.ConsoleTopology is null) lockedDisplay?.EnsureCurrent();
        }
        else originalDesktop?.EnsureAllowed();
        bool independentOnly = false;
        var displaySelection=synthetic?testDisplay:lockedDisplay??WindowsDisplaySelection.ForSharing(selectedDisplay, out independentOnly, expectedDisplayIdentity);
        string? fixtureDisplayMode = synthetic && backend == "test-displays"
            ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_INDEPENDENT_DISPLAYS") : null;
        bool fixtureSustainedDisplay = fixtureDisplayMode == "4k-bitmap-sustained";
        bool fixtureOversizedDisplays = fixtureSustainedDisplay || fixtureDisplayMode is "4k" or "4k-capped" or "4k-recovery" or "4k-first-frame-stall";
        bool fixtureDisplays = fixtureDisplayMode == "1" || fixtureOversizedDisplays;
        int fixtureDisplayDrops = 0;
        bool fixtureOversizedQualityFallback = backend == "test-quality-budget" &&
            Environment.GetEnvironmentVariable("RELAXDESK_TEST_CBR_INIT_FAILURE") == "oversized";
        if (fixtureDisplayMode == "4k-capped") videoPolicy = videoPolicy with { MaximumBitrate = 6_000_000 };
        // Oversized UDP fixtures must negotiate the geometry they actually send.
        // The Viewer must continue rejecting frames outside its authorized display.
        DisplayInfo[]? syntheticTopology = fixtureOversizedDisplays
            ? [new("test-primary", new(0, 0, 3840, 2160), 0, 96, 96, true, false, new string('A', 64)),
               new("test-left", new(-3840, 0, 3840, 2160), 0, 96, 96, false, false, new string('B', 64))]
            : fixtureOversizedQualityFallback || backend is "test-oversized-udp" or "test-video-policy" or "test-window-resolution" or "test-software-resolution-pressure"
            ? [new("test-primary",new(0,0,2560,1440),0,96,96,true,false,new string('A',64))] : null;
        independentOnly |= fixtureOversizedDisplays;
        const int maximumIndependentDisplays = 2;
        int encoderSlots = maximumIndependentDisplays + 1; // Include the primary preview.
        bool sharedVideoBudget = independentOnly && (attachments is not null || fixtureDisplays) && elevated is null &&
            videoPolicy.MaximumBitrate is int cap && cap / encoderSlots >= VideoSettingsProtocol.MinimumBitrate;
        if (sharedVideoBudget)
            videoPolicy = videoPolicy with { MaximumBitrate = videoPolicy.MaximumBitrate!.Value / encoderSlots };
        var displays=new HostDisplaySession(displaySelection,fixtureOversizedDisplays ? "test-primary" : synthetic?selectedDisplay:null,hello.DisplayVersion,backend=="test-topology",syntheticTopology,
            fixedTopology:testDisplay is not null, independentOnly: independentOnly);
        int displayVersion=displays?.Version??0;
        var features = lockedConsole ? Array.Empty<string>() : SessionCapabilities.RequireAll(grantedFeatures);
        var fileRoot = features.Contains(SessionCapabilities.FileTransfer) && selectedFileRoot is not null ? new WindowsFileRoot(selectedFileRoot) : null;
        // A directly launched Host is already in the interactive user session;
        // clipboard file exposure must not depend on the optional shell bridge.
        var clipboardSources = !synthetic && features.Contains(SessionCapabilities.ClipboardFiles) ? new ClipboardFileSources() : null;
        if(!lockedConsole && fileRoot is null)throw new InvalidDataException("Current session requires file staging");
        bool resumeFiles=hello.FileResume&&fileRoot is not null&&fileResumes is not null&&clipboardSources is null;
        bool fileRecovery = resumeFiles && (attachments is not null || synthetic) &&
            hello.Capabilities?.Contains(FileRecoveryProtocol.Capability) == true;
        string? fileScope=resumeFiles?await fileResumes!.Scope():null;
        bool iceAfterTcpReconnect = hello.Kind == FullControlProtocol.PasswordRequest && hello.ReconnectOnly &&
            hello.Network is null && hello.IceVideo is null &&
            hello.Capabilities?.Contains(QuicRecoveryProtocol.IceAfterTcpReconnectCapability) == true;
        bool directAfterTcpReconnect = !iceAfterTcpReconnect && !lockedConsole && backend != "test-udp-unavailable" &&
            hello.Kind == FullControlProtocol.PasswordRequest && hello.ReconnectOnly &&
            hello.Network is null && hello.IceVideo is null &&
            hello.Capabilities?.Contains(QuicRecoveryProtocol.DirectAfterTcpReconnectCapability) == true;
        bool iceRecovery = !lockedConsole && backend != "test-udp-unavailable" &&
            Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_BACKGROUND_ICE") != "1" &&
            (iceAfterTcpReconnect || hello.IceVideo == true &&
                hello.Capabilities?.Contains(QuicRecoveryProtocol.IceCapability) == true) && LibjuiceIceVideoPath.Available;
        using var datagrams = iceRecovery || directAfterTcpReconnect ? null : OpenDatagrams();
        using var iceVideo = hello.IceVideo == true && datagrams is not null
            ? LibjuiceIceVideoPath.TryOpen(new IPEndPoint(IPAddress.Loopback, datagrams.Port), diagnostic: HostSessionLog.Write) : null;
        WindowsQuicDatagrams? OpenDatagrams()
        {
            if (backend == "test-udp-unavailable" ||
                !(iceRecovery && iceAfterTcpReconnect) && !directAfterTcpReconnect &&
                    hello.Network is not (NetworkMode.Auto or NetworkMode.Udp)) return null;
            if (hello.IceVideo is not null && (hello.IceVideo != true || hello.Network != NetworkMode.Auto))
                return null;
            if (hello.IceVideo == true && !LibjuiceIceVideoPath.Available)
            {
                HostSessionLog.Write("ice_agent result=native-unavailable");
                return null;
            }
            try { return identity.Listen(hello.IceVideo == true ? IPAddress.Loopback : HostListenAddress.Normalize(((IPEndPoint)controlSocket.Client.LocalEndPoint!).Address)); }
            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
            {
                HostSessionLog.Write($"udp_unavailable type={error.GetType().Name}");
                return null;
            }
        }
        void ApplyMediaDscp(WindowsQuicDatagrams endpoint)
        {
            if (identity.MediaDscp is not byte requested) return;
            try
            {
                byte effective = endpoint.SetSendDscp(requested);
                HostSessionLog.Write($"quic_dscp requested={requested} effective={effective}");
            }
            catch (Exception error) when (error is IOException or EntryPointNotFoundException)
            {
                HostSessionLog.Write($"quic_dscp_unavailable requested={requested} type={error.GetType().Name}");
            }
        }
        bool highChromaBlocked = !videoPolicy.AllowH264444 && hello.Capabilities?.Contains("h264-444") == true;
        var highChroma = videoPolicy.AllowH264444 && !lockedConsole && backend is not ("test-deflate" or "test-oversized-udp" or "test-microphone") &&
            capabilities.Contains("h264") && hello.Capabilities?.Contains("h264-444") == true
            ? H264444Codec.Probe(decode: false, stop) : null;
        bool chromaShortGop = highChroma is not null && chromaShortGopFixture && hello.Network == NetworkMode.Tcp &&
            hello.Capabilities?.Contains(MediaProtocol.H264444ShortGop) == true;
        if (highChroma is not null)
        {
            capabilities = [.. capabilities, "h264-444"];
            if (H264444Codec.CanUseSixThreads && hello.Capabilities?.Contains(MediaProtocol.H264444SixThreads) == true)
                capabilities = [.. capabilities, MediaProtocol.H264444SixThreads];
            if (chromaShortGop) capabilities = [.. capabilities, MediaProtocol.H264444ShortGop];
        }
        bool offerQuic = datagrams is not null && (hello.IceVideo != true || iceVideo is not null);
        bool directRecovery = hello.QuicRecovery == true || directAfterTcpReconnect;
        bool recoverVideo = directRecovery || iceRecovery;
        bool iceRefresh = offerQuic && iceVideo is not null && !lockedConsole &&
            hello.Capabilities?.Contains(IceVideoProtocol.RefreshCapability) == true;
        var quicTicket = !offerQuic ? null : new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        var dataTicket = fileRoot is null ? null : new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        var clipboardTicket=SessionCapabilities.RichClipboard(features)?new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15)):null;
        var clipboardPullTicket = hello.ClipboardPull == "v1" && clipboardSources is not null
            ? new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15)) : null;
        using var clipboardPullSlot = clipboardPullTicket is null ? null : attachments?.Register("clipboard-pull-v1", clipboardPullTicket);
        var audioTicket=features.Contains(SessionCapabilities.SystemAudio)?new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15)):null;
        string? opusFormat = audioTicket is not null && SystemAudioOpus.IsPackaged
            ? hello.Capabilities?.Where(value => SystemAudioFormat.ParseBitrate(value) != 0).Take(2).ToArray() switch
            {
                [var offered] => offered,
                _ => null
            }
            : null;
        string? audioCutFile = backend == "test-audio" && !fileRecovery
            ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_AUDIO_CUT_FILE") : null;
        bool audioRecovery = audioTicket is not null && (attachments is not null || audioCutFile is not null) &&
            hello.Capabilities?.Contains(AudioRecoveryProtocol.Capability) == true;
        using var mediaSlot = attachments?.Register("media-v2", ticket);
        using var dataSlot = dataTicket is null ? null : attachments?.Register("data-v2", dataTicket);
        using var clipboardSlot = clipboardTicket is null ? null : attachments?.Register("clipboard-v2", clipboardTicket);
        using var audioSlot = audioTicket is null ? null : attachments?.Register("audio-v2", audioTicket);
        var listening = (IPEndPoint)listener.LocalEndpoint;
        bool offerDirectTcp = hello.DirectTcp == true && !lockedConsole && (synthetic || !IPAddress.IsLoopback(listening.Address));
        bool offerDirectControl = offerDirectTcp && hello.Capabilities?.Contains(DirectControlMigration.Capability) == true;
        if (offerDirectControl && Environment.GetEnvironmentVariable("RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION") == "1")
        {
            offerDirectControl = false;
            HostSessionLog.Write("direct_control_migration result=disabled");
        }
        bool offerTcpFallback = offerDirectTcp &&
            hello.Capabilities?.Contains(TcpVideoFallbackProtocol.Capability) == true;
        bool offerStandbyKeepAlive = (offerTcpFallback || recoverVideo || hello.Network == NetworkMode.Auto && offerQuic) &&
            hello.Capabilities?.Contains(TcpVideoFallbackProtocol.KeepAliveCapability) == true;

        async Task<IncomingConnection> Attach(AttachmentRouter.Slot? slot, int limit, CancellationToken ct)
        {
            if (slot is not null) return await slot.Read(ct);
            while (true)
            {
                var socket = await listener.AcceptTcpClientAsync(ct);
                var stream = new SslStream(socket.GetStream(), false);
                try
                {
                    socket.NoDelay = true;
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
                    return new(socket, stream, await Wire.Read(stream, ct, limit));
                }
                catch (Exception error) when (offerDirectTcp && !ct.IsCancellationRequested &&
                    error is IOException or SocketException or AuthenticationException)
                {
                    // The sequential fixture listener can dequeue a losing probe before the selected attachment.
                    stream.Dispose();
                    socket.Dispose();
                }
                catch { stream.Dispose(); socket.Dispose(); throw; }
            }
        }

        bool delayedClipboardImages = hello.ClipboardImagePull == true && clipboardTicket is not null &&
            features.Contains(SessionCapabilities.ClipboardImage) && !synthetic && !lockedConsole;
        bool clipboardRecovery = hello.ClipboardRecovery == true && clipboardTicket is not null && attachments is not null;
        bool pointerSync = hello.PointerSync == true;
        bool configuredVideo = hello.VideoVersion == VideoSettingsProtocol.Version;
        if (hello.Hevc && !lockedConsole && !synthetic && highChroma is null && capabilities.Contains("h264") &&
            !videoPolicy.ForceSoftwareEncoder && hello.VideoProfile?.Encoder != VideoEncoderPreference.SoftwareOnly)
            capabilities = [.. capabilities, MediaProtocol.Hevc];
        bool videoScaling = highChroma is null && capabilities.Contains("h264") && hello.VideoScaling == true && configuredVideo && pointerSync && !lockedConsole;
        if (videoPolicy.MaximumHeight is not null && !videoScaling ||
            videoPolicy.MaximumBitrate is not null && (highChroma is not null || !capabilities.Contains("h264")))
        {
            await Wire.Write(control, new(VideoSettingsProtocol.PolicyUnavailableKind), stop);
            return;
        }
        var initialVideo = hello.VideoSettings;
        if (initialVideo is { MaximumHeight: not null } && !videoScaling)
            initialVideo = initialVideo with { MaximumHeight = null };
        var video = configuredVideo ? new HostVideoSettings(policy: videoPolicy, initialRequest: initialVideo) : null;
        string diagnosticSessionId = CursorDiagnostics.SessionId(ticket.Value);
        if (DiagnosticLogSetting.Host.Enabled)
            HostSessionLog.Write($"cursor_stage=negotiated session_id={diagnosticSessionId} path={(pointerSync ? "control_sync" : "legacy_video_metadata")}");
        string? credential = commitAdmission?.Invoke();
        Guid microphoneControlScope = !synthetic && hello.MicrophoneFormat == MicrophoneProtocol.Format
            ? Guid.NewGuid() : Guid.Empty;
        MicrophoneScope? CurrentMicrophoneTarget() => originalDesktop is null ? null :
            HostMicrophoneTarget.Resolve(microphoneControlScope, originalDesktop);
        bool microphoneDriverAvailable = HostMicrophoneDriver.ReaderIsolationVerified &&
            microphoneDriver is not null && attachments is not null && !lockedConsole &&
            microphoneControlScope != Guid.Empty && CurrentMicrophoneTarget() is not null &&
            VirtualMicrophoneDevice.ReadState().State == VirtualMicrophoneDeviceState.Started;
        bool microphoneAvailable = microphoneFixture || microphoneDriverAvailable;
        string GetMicrophoneUnavailable() =>
            synthetic ? "unavailable" : !VirtualMicrophoneDevice.PlatformSupported ? "host-platform-unsupported" :
            VirtualMicrophoneDevice.ReadState().State switch
            {
                VirtualMicrophoneDeviceState.NotPresent => "driver-missing",
                VirtualMicrophoneDeviceState.NotStarted => "driver-not-started",
                VirtualMicrophoneDeviceState.MultipleInstances => "driver-conflict",
                VirtualMicrophoneDeviceState.Unknown => "driver-status-unavailable",
                VirtualMicrophoneDeviceState.Started =>
                    originalDesktop is not null && HostMicrophoneTarget.Resolve(microphoneControlScope, originalDesktop) is not null
                        ? "isolation-unavailable" : "host-desktop-unavailable",
                _ => "unavailable"
            };
        string? microphoneUnavailable = !microphoneAvailable && hello.MicrophoneFormat == MicrophoneProtocol.Format
            ? GetMicrophoneUnavailable()
            : null;
        string[] approvedCodecs = iceRecovery ? [.. capabilities, QuicRecoveryProtocol.IceCapability] :
            iceRefresh ? [.. capabilities, IceVideoProtocol.RefreshCapability] : capabilities;
        bool repairKeys = (offerQuic || recoverVideo) && capabilities.Contains("h264") &&
            hello.Capabilities?.Count(x => x == DatagramVideoChannel.RepairCapability) == 1;
        if (repairKeys) approvedCodecs = [.. approvedCodecs, DatagramVideoChannel.RepairCapability];
        bool offerAudioDatagrams = opusFormat is not null && audioRecovery && (offerQuic || recoverVideo) &&
            hello.Capabilities?.Contains(OpusAudioDatagrams.Capability) == true;
        if (offerAudioDatagrams) approvedCodecs = [.. approvedCodecs, OpusAudioDatagrams.Capability];
        if (opusFormat is not null) approvedCodecs = [.. approvedCodecs, opusFormat];
        bool canRebind = hello.Kind == FullControlProtocol.PasswordRequest &&
            (attachments is not null || backend == "test-software") && !lockedConsole && !offerQuic && !recoverVideo &&
            !offerDirectTcp && hello.Capabilities?.Contains(TcpVideoRebindProtocol.Capability) == true;
        if (canRebind) approvedCodecs = [.. approvedCodecs, TcpVideoRebindProtocol.Capability];
        if (audioRecovery) approvedCodecs = [.. approvedCodecs, AudioRecoveryProtocol.Capability];
        bool offerControlFallback = hello.QuicControl == true && !lockedConsole &&
            hello.Capabilities?.Contains(ControlFallbackChannel.Capability) == true;
        bool offerControlKeepAlive = offerControlFallback &&
            hello.Capabilities?.Contains(ControlFallbackChannel.KeepAliveCapability) == true;
        bool recoverQuicControl = (directAfterTcpReconnect ||
            directRecovery && offerControlFallback && offerControlKeepAlive && hello.IceVideo != true &&
            hello.Kind == FullControlProtocol.PasswordRequest) &&
            hello.Capabilities?.Contains(QuicRecoveryProtocol.ControlCapability) == true;
        if (offerControlFallback) approvedCodecs = [.. approvedCodecs, ControlFallbackChannel.Capability];
        if (offerControlKeepAlive) approvedCodecs = [.. approvedCodecs, ControlFallbackChannel.KeepAliveCapability];
        if (fileRecovery && dataTicket is not null) approvedCodecs = [.. approvedCodecs, FileRecoveryProtocol.Capability];
        if (offerTcpFallback) approvedCodecs = [.. approvedCodecs, TcpVideoFallbackProtocol.Capability];
        if (offerDirectControl) approvedCodecs = [.. approvedCodecs, DirectControlMigration.Capability];
        if (recoverQuicControl) approvedCodecs = [.. approvedCodecs, QuicRecoveryProtocol.ControlCapability];
        if (offerStandbyKeepAlive) approvedCodecs = [.. approvedCodecs, TcpVideoFallbackProtocol.KeepAliveCapability];

        bool supportsVideoPause = hello.Capabilities?.Contains(VideoPauseProtocol.Capability) == true;
        if (supportsVideoPause) approvedCodecs = [.. approvedCodecs, VideoPauseProtocol.Capability];
        await Wire.Write(control, new Packet(FullControlProtocol.Approved, Text: ticket.Value, Capabilities: approvedCodecs, Features: features.Length == 0 ? null : features, DataTicket: dataTicket?.Value,FileResume:resumeFiles,FileScope:fileScope,InputVersion:hello.InputVersion,ClipboardTicket:clipboardTicket?.Value,DisplayVersion:displayVersion,DisplayState:displays?.Switch.Snapshot,AudioTicket:audioTicket?.Value,VideoVersion:video is null?0:VideoSettingsProtocol.Version,VideoSettings:video?.Current, VideoLimits:video?.InitialLimits ?? VideoPolicyLimits.None, VideoScaling: videoScaling ? true : null, QuicPort:offerQuic ? datagrams!.Port : 0, QuicTicket:quicTicket?.Value, QuicRecovery: directRecovery ? true : null, IceVideo:iceVideo is null ? null : true, DeviceCredential: credential, ClipboardRecovery: clipboardRecovery ? true : null, ClipboardImagePull: delayedClipboardImages ? true : null, ClipboardPull: clipboardPullTicket?.Value, PointerSync: pointerSync ? true : null, LockedConsoleSas: lockedConsole && !synthetic, DirectTcp: offerDirectTcp ? true : null, MicrophoneUnavailable: microphoneUnavailable, MicrophoneFormat: microphoneAvailable ? MicrophoneProtocol.Format : null), stop);
        using var attach = CancellationTokenSource.CreateLinkedTokenSource(stop); attach.CancelAfter(TimeSpan.FromSeconds(15));
        if (offerDirectTcp)
        {
            bool bothFamilies = splitStack || listening.AddressFamily == AddressFamily.InterNetworkV6 && listener.Server.DualMode;
            var existing = await ExistingTcpMappings.Discover(listening, bothFamilies, attach.Token);
            await DirectTcpCandidates.Send(control, listening, bothFamilies, attach.Token,
                Environment.GetEnvironmentVariable("RELAXDESK_PUBLIC_TCP_ENDPOINTS"), existing, HostSessionLog.Write);
        }
        int quicBudget = 0;
        bool tryQuicFile = false, tryQuicAttachments = false, tryQuicControl = false;
        if (offerQuic)
        {
            bool direct = iceVideo is null || await IceVideoProtocol.Exchange(control, iceVideo, attach.Token, HostSessionLog.Write, refresh: iceRefresh);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(attach.Token);
            probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
            async Task<int> BindDatagrams()
            {
                if (!direct) return 0;
                try
                {
                    int budget = await QuicDatagramAttachment.Accept(datagrams!, quicTicket!, probe.Token);
                    ApplyMediaDscp(datagrams!);
                    HostSessionLog.Write("udp_attach result=bound");
                    if (DiagnosticLogSetting.Host.Detailed && datagrams!.ReadCongestionSettings() is { } congestion)
                        HostSessionLog.WriteSample($"quic_congestion algorithm={congestion.Algorithm} initial_window_packets={congestion.InitialWindowPackets} pacing={congestion.Pacing}");
                    return budget;
                }
                catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
                {
                    if (error is not OperationCanceledException || !attach.IsCancellationRequested)
                        HostSessionLog.Write($"udp_attach_failed type={error.GetType().Name}");
                    return 0;
                }
            }

            var binding = BindDatagrams();
            try
            {
                var choice = await Wire.Read(control, attach.Token, 2048);
                if (choice != new Packet("quic-media-choice-v2", Width: choice.Width) ||
                    (choice.Width == 0 ? hello.Network == NetworkMode.Udp :
                        !QuicDatagramAttachment.ValidBudget(choice.Width) || choice.Width != await binding))
                    throw new AuthenticationException("QUIC media selection rejected");
                quicBudget = choice.Width;
            }
            finally
            {
                probe.Cancel();
                await binding;
            }
            if (quicBudget == 0) { datagrams!.Dispose(); iceVideo?.Dispose(); }
            if (quicBudget != 0 && (hello.QuicFile == true && dataTicket is not null || hello.QuicAttachments == true || hello.QuicControl == true))
            {
                try
                {
                    datagrams!.EnableReliableStreams();
                    tryQuicFile = hello.QuicFile == true && dataTicket is not null;
                    tryQuicAttachments = hello.QuicAttachments == true;
                    tryQuicControl = hello.QuicControl == true;
                }
                catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
                { HostSessionLog.Write($"quic_file_unavailable type={error.GetType().Name}"); }
            }
            await Wire.Write(control, new("quic-media-selected-v2", Width: quicBudget, QuicFile: tryQuicFile ? true : null, QuicAttachments: tryQuicAttachments ? true : null, QuicControl: tryQuicControl ? true : null), attach.Token);
        }
        else if (hello.Network == NetworkMode.Udp) return;
        HostSessionLog.Write($"initial_video_transport transport={(quicBudget == 0 ? "tcp-tls" : "quic")} ice_requested={hello.IceVideo == true}");

        using var mediaConnection = quicBudget == 0 || hello.Network == NetworkMode.Auto ? await Attach(mediaSlot, 8192, attach.Token) : null;
        var media = mediaConnection?.Stream;
        if (mediaConnection is not null)
        {
            if (mediaConnection.Socket is { } mediaSocket) mediaSocket.SendBufferSize = 64 * 1024;
            var binding = mediaConnection.First;
            if (!VideoSettingsProtocol.Empty(binding) || !DisplayProtocol.Empty(binding) ||
                binding.Kind != "media-v2" || binding.Network is not null || binding.QuicPort != 0 ||
                binding.QuicTicket is not null || binding.QuicSend is not null || !ticket.Consume(binding.Text, DateTimeOffset.UtcNow))
                throw new AuthenticationException("Media binding rejected");
            await Wire.Write(media!, new Packet("media-approved-v2"), attach.Token);
        }
        IncomingConnection? relayVideoConnection = null;
        if (offerTcpFallback)
        {
            var choice = await Wire.Read(control, attach.Token, 2048);
            if (choice.Width is < 0 or > 1 || choice != new Packet(TcpVideoFallbackProtocol.Select, Width: choice.Width) ||
                choice.Width == 1 && (quicBudget != 0 || media is null))
                throw new AuthenticationException("Invalid TCP video fallback selection");
            if (choice.Width == 1)
            {
                var fallbackTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(10));
                using var slot = attachments?.Register(TcpVideoFallbackProtocol.Bind, fallbackTicket);
                await Wire.Write(control, new(TcpVideoFallbackProtocol.Offer, Text: fallbackTicket.Value), attach.Token);
                using var standbyAttach = CancellationTokenSource.CreateLinkedTokenSource(attach.Token);
                var bindingTask = BindStandby();
                try
                {
                    var decision = await Wire.Read(control, attach.Token, 2048);
                    if (decision.Width is < 0 or > 1 || decision != new Packet(TcpVideoFallbackProtocol.Decision, Width: decision.Width))
                        throw new AuthenticationException("Invalid TCP video fallback decision");
                    if (decision.Width == 1)
                    {
                        var bound = await bindingTask;
                        slot?.Detach();
                        relayVideoConnection = bound;
                    }
                }
                finally
                {
                    if (relayVideoConnection is null)
                    {
                        await standbyAttach.CancelAsync();
                        try { (await bindingTask).Dispose(); }
                        catch (OperationCanceledException) when (standbyAttach.IsCancellationRequested) { }
                    }
                }

                async Task<IncomingConnection> BindStandby()
                {
                    var incoming = await Attach(slot, 2048, standbyAttach.Token);
                    try
                    {
                        var binding = incoming.First;
                        if (binding != new Packet(TcpVideoFallbackProtocol.Bind, Text: binding.Text) ||
                            !fallbackTicket.Consume(binding.Text, DateTimeOffset.UtcNow))
                            throw new AuthenticationException("TCP video fallback binding rejected");
                        await Wire.Write(incoming.Stream, new(TcpVideoFallbackProtocol.Ready), standbyAttach.Token);
                        return incoming;
                    }
                    catch { incoming.Dispose(); throw; }
                }
            }
        }
        using var ownedRelayVideo = relayVideoConnection;
        var standbyMedia = relayVideoConnection?.Stream ?? media;
        bool directTcpStandby = relayVideoConnection is not null;
        IVideoFrameChannel videoChannel = quicBudget != 0
            ? new DatagramVideoChannel(quicBudget,
                hello.Network == NetworkMode.Auto ? datagrams!.SendVideoWithStallLimitAsync : datagrams!.SendAsync,
                datagrams!.ReceiveAsync, displayVersion != 0, video is not null) { KeyFrameRepair = repairKeys }
            : new TcpTlsVideoChannel(media!, displayVersion != 0, video is not null);
        IVideoFrameChannel? standbyVideo = (directTcpStandby || quicBudget != 0 || recoverVideo) && standbyMedia is not null
            ? new TcpTlsVideoChannel(standbyMedia, displayVersion != 0, video is not null) : null;
        HostSessionLog.Write($"media_transport={videoChannel.TransportName}");
        Task<SslStream?> SelectQuicAttachment(string? kind = null, bool allowQuic = true) => QuicAttachment.Select(control, host: true, async deadline =>
        {
            ushort? priority = kind switch
            {
                "control" => QuicAttachment.ControlPriority,
                "audio" when opusFormat is not null => QuicAttachment.AudioPriority,
                null or "clipboard-pull" => QuicAttachment.FilePriority,
                _ => null
            };
            return await AcceptQuicTls(datagrams!, priority, deadline);
        }, attach.Token, kind, allowQuic);
        async Task<SslStream> AcceptQuicTls(WindowsQuicDatagrams path, ushort? priority, CancellationToken deadline)
        {
            var carrier = await path.AcceptReliableStream(deadline, priority);
            var tls = new SslStream(carrier);
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline);
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }
        async Task<IncomingConnection> ReadAttachment(SslStream? quicStream, AttachmentRouter.Slot? slot, CancellationToken cancellation)
        {
            if (quicStream is null) return await Attach(slot, 8192, cancellation);
            try { return new IncomingConnection(null, quicStream, await Wire.Read(quicStream, cancellation, 8192)); }
            catch { quicStream.Dispose(); throw; }
        }
        using var dataConnection = dataTicket is null ? null :
            await ReadAttachment(tryQuicFile ? await SelectQuicAttachment() : null, dataSlot, attach.Token);
        var data = dataConnection?.Stream;
        if (dataConnection is not null)
        {
            var binding = dataConnection.First;
            if (!VideoSettingsProtocol.Empty(binding) || !DisplayProtocol.Empty(binding) || binding.Kind != "data-v2" ||
                !dataTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                throw new AuthenticationException("File data binding rejected");
            await Wire.Write(data!, new("data-approved-v2"), attach.Token);
        }
        using var clipboardConnection = clipboardTicket is null ? null : await ReadAttachment(tryQuicAttachments ? await SelectQuicAttachment("clipboard") : null, clipboardSlot, attach.Token);
        var clipboardData = clipboardConnection?.Stream;
        if (clipboardConnection is not null)
        {
            var binding = clipboardConnection.First;
            if (binding != new Packet("clipboard-v2", Text: binding.Text) || !clipboardTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                throw new AuthenticationException("Clipboard binding rejected");
            await Wire.Write(clipboardData!, new("clipboard-approved-v2"), attach.Token);
        }
        using var clipboardPullConnection = clipboardPullTicket is null ? null : await ReadAttachment(tryQuicAttachments ? await SelectQuicAttachment("clipboard-pull") : null, clipboardPullSlot, attach.Token);
        if (clipboardPullConnection is not null)
        {
            var binding = clipboardPullConnection.First;
            if (binding != new Packet("clipboard-pull-v1", Text: binding.Text) ||
                !clipboardPullTicket!.Consume(binding.Text, DateTimeOffset.UtcNow))
                throw new AuthenticationException("Clipboard pull binding rejected");
            await Wire.Write(clipboardPullConnection.Stream, new("clipboard-pull-approved-v1"), attach.Token);
        }
        IncomingConnection? audioConnection = null;
        if (audioTicket is not null)
        {
            // Keep PCM on its dedicated TCP carrier. The smaller Opus packets
            // can use the existing authenticated QUIC reliable attachment.
            var quicAudio = tryQuicAttachments
                ? await SelectQuicAttachment("audio", allowQuic: opusFormat is not null) : null;
            using var audioAttach = CancellationTokenSource.CreateLinkedTokenSource(stop);
            audioAttach.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                audioConnection = await ReadAttachment(quicAudio, audioSlot, audioAttach.Token);
                var binding = audioConnection.First;
                if (binding != new Packet("audio-v2", Text: binding.Text) || !audioTicket.Consume(binding.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Audio binding rejected");
                await Wire.Write(audioConnection.Stream, new("audio-approved-v2"), audioAttach.Token);
            }
            catch (Exception e) when (!stop.IsCancellationRequested && e is IOException or AuthenticationException or OperationCanceledException or SocketException)
            {
                HostSessionLog.Write($"audio_disabled stage=attach error_type={e.GetType().Name}");
                audioConnection?.Dispose(); audioConnection = null;
            }
            catch { audioConnection?.Dispose(); throw; }
        }
        using var ownedAudio = audioConnection;
        var audioData = audioConnection?.Stream;
        IQuicDatagrams AudioCarrier(IQuicDatagrams connection)
        {
#if RELAXDESK_AUDIO_ACCEPTANCE
            string marker = Environment.GetEnvironmentVariable("RELAXDESK_ACCEPTANCE_AUDIO_DROP_FILE") ??
                Path.Combine(AppContext.BaseDirectory, "audio-acceptance-drop.marker");
            if (!Path.IsPathFullyQualified(marker)) throw new InvalidOperationException("Audio drop marker must be absolute");
            HostSessionLog.Write($"audio_acceptance_fixture marker={marker}");
            return new AudioDatagramDropFixture(connection, marker, HostSessionLog.Write);
#else
            return connection;
#endif
        }
        var audioDatagrams = offerAudioDatagrams && audioData is not null &&
            OpusAudioDatagrams.CanCarry(quicBudget, SystemAudioFormat.ParseBitrate(opusFormat))
            ? new OpusAudioDatagrams(AudioCarrier(datagrams!), quicBudget, audioTicket!.Value) : null;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var quicControl = tryQuicControl ? await SelectQuicAttachment("control") : null;
        bool prepareDirectControl = offerDirectControl && quicControl is null;
        bool stopAttachmentListener = attachments is null && !canRebind && !fixtureDisplays && !microphoneFixture && !fileRecovery && !audioRecovery;
        if (stopAttachmentListener && !prepareDirectControl) listener.Stop();
        async Task<IncomingConnection?> PrepareDirectControl()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attach.Token, session.Token);
            var select = await Wire.Read(control, deadline.Token, 2048);
            if (select.Width is < 0 or > 1 || select != new Packet(DirectControlMigration.SelectKind, Width: select.Width))
                throw new AuthenticationException("Invalid direct control selection");
            if (select.Width == 0) return null;

            deadline.CancelAfter(DirectControlMigration.PrepareLimit + TimeSpan.FromSeconds(1));
            var ticket = new SessionTicket(DateTimeOffset.UtcNow + DirectControlMigration.PrepareLimit);
            using var slot = attachments?.Register(DirectControlMigration.BindKind, ticket);
            await Wire.Write(control, new(DirectControlMigration.TicketKind, 1, Text: ticket.Value), deadline.Token);
            var binding = Bind();
            bool attached = false;
            try
            {
                var prepared = await Wire.Read(control, deadline.Token, 2048);
                if (prepared.Width is < 0 or > 1 || prepared != new Packet(DirectControlMigration.PreparedKind, Width: prepared.Width))
                    throw new AuthenticationException("Invalid direct control preparation result");
                if (prepared.Width == 0) return null;
                var incoming = await binding;
                slot?.Detach();
                attached = true;
                return incoming;
            }
            finally
            {
                if (!attached)
                {
                    await deadline.CancelAsync();
                    try { (await binding).Dispose(); }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    catch (Exception error) when (ConnectionRecovery.IsTransient(error)) { }
                }
            }

            async Task<IncomingConnection> Bind()
            {
                var incoming = await Attach(slot, 2048, deadline.Token);
                try
                {
                    if (!DirectControlMigration.IsTicket(incoming.First, DirectControlMigration.BindKind) ||
                        !ticket.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("Direct control attachment binding rejected");
                    if (synthetic && Environment.GetEnvironmentVariable("RELAXDESK_TEST_DROP_DIRECT_CONTROL_BIND") == "1")
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                        throw new IOException("Synthetic direct control channel closed before acknowledgement");
                    }
                    await Wire.Write(incoming.Stream, new(DirectControlMigration.BoundKind, 1), deadline.Token);
                    return incoming;
                }
                catch { incoming.Dispose(); throw; }
            }
        }
        void RetireInitialVideoPath()
        {
            if (directTcpStandby) mediaConnection?.Dispose();
            if (quicControl is not null || dataConnection is { Socket: null } ||
                clipboardConnection is { Socket: null } || clipboardPullConnection is { Socket: null } ||
                audioConnection is { Socket: null } || audioDatagrams is not null) return;
            datagrams?.Dispose();
            iceVideo?.Dispose();
        }
        var controlCounters = new TrafficAccountingCounters();
        var controlTraffic = new TrafficAccountingStream(quicControl ?? control, leaveOpen: quicControl is null, sharedCounters: controlCounters);
        ControlFallbackChannel? controlFallback = null;
        DirectControlMigration? quicRecoveryControl = null;
        var directControlReady = prepareDirectControl
            ? new TaskCompletionSource<DirectControlMigration?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        async Task WriteControlPacket(Packet packet, CancellationToken token)
        {
            var migration = directControlReady is null ? null : await directControlReady.Task.WaitAsync(token);
            await (quicRecoveryControl?.Write(packet, token) ?? migration?.Write(packet, token) ??
                controlFallback?.Write(packet, token) ?? Wire.Write(controlTraffic, packet, token));
        }
        var fileCounters = new TrafficAccountingCounters();
        var dataTraffic = data is null ? null : new TrafficAccountingStream(data, sharedCounters: fileCounters);
        var clipboardCounters = new TrafficAccountingCounters();
        var clipboardTraffic = clipboardData is null ? null : new TrafficAccountingStream(clipboardData, sharedCounters: clipboardCounters);
        var audioCounters = new TrafficAccountingCounters();
        var audioTraffic = audioData is null ? null : new TrafficAccountingStream(audioData, sharedCounters: audioCounters);
        long mediaSentBytes = 0, microphoneReceivedBytes = 0;
        var queue = new LatestQueue<QueuedFrame>(QuicSendStatistics.HostVideoQueueCapacity);
        long captureBackpressureTicks = 0;
        long lastCaptured = 0, lastEncoded = 0, lastSendMs = 0;
        var producerWatch = new ProducerWatchdog();
        var gate = new AccessGate(); gate.Approve(features,hello.InputVersion,displayVersion,hello.VideoVersion, videoScaling: videoScaling);
        using var controlWrite = new SemaphoreSlim(1);
        async Task WriteControl(Packet packet)
        {
            if (directControlReady is not null) await directControlReady.Task.WaitAsync(session.Token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Token); deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await controlWrite.WaitAsync(deadline.Token);
            try { await WriteControlPacket(packet, deadline.Token); }
            finally { controlWrite.Release(); }
        }
        AudioStreamSession? activeAudio = null;
        RecoveredPath? activeRecovered = null;
        using var audioLifetime=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var audioWorker=audioTicket is null?Task.CompletedTask:Task.Run(async()=>
        {
            Stream? current = audioTraffic;
            OpusAudioDatagrams? path = audioDatagrams;
            long offerSequence = 0;
            int upgrades = 0, reliableFailures = 0;
            using var fixtureLifetime = CancellationTokenSource.CreateLinkedTokenSource(audioLifetime.Token);
            Task fixtureCut = audioRecovery && audioCutFile is not null && audioConnection?.Socket is { } socket
                ? CutFixtureAudio(socket, audioCutFile, fixtureLifetime.Token) : Task.CompletedTask;
            try
            {
                while (current is not null && gate.Allows(SessionCapabilities.SystemAudio))
                {
                    await using var sound = new AudioStreamSession(current, true,
                        () => synthetic ? new TestAudioEndpoint(backend == "test-audio-failure") : new WindowsAudio(true),
                        audioLifetime.Token, HostSessionLog.Write,
                        frameDiagnostic: DiagnosticLogSetting.Host.Detailed
                            ? line => HostSessionLog.WriteSample($"{line} session_id={diagnosticSessionId}") : null,
                        opusBitrate: SystemAudioFormat.ParseBitrate(opusFormat), datagrams: path);
                    Volatile.Write(ref activeAudio, sound);
                    if (path is null && offerAudioDatagrams)
                    {
                        using var upgradeLifetime = CancellationTokenSource.CreateLinkedTokenSource(audioLifetime.Token);
                        var upgrading = TryUpgrade(upgradeLifetime.Token);
                        if (await Task.WhenAny(sound.Completion, upgrading) == sound.Completion)
                            await upgradeLifetime.CancelAsync();
                        var upgrade = await upgrading;
                        if (upgrade.Stream is not null)
                        {
                            current = upgrade.Stream;
                            path = upgrade.Path;
                            reliableFailures = 0;
                            continue;
                        }
                    }
                    else await sound.Completion;

                    if (!audioRecovery || !sound.TransportInterrupted || audioLifetime.IsCancellationRequested ||
                        !gate.Allows(SessionCapabilities.SystemAudio) || path is null && ++reliableFailures > 2) break;
                    (current, path) = await AttachAudio(upgrade: false, audioLifetime.Token);
                }
            }
            catch(Exception e){HostSessionLog.Write($"audio_disabled stage=worker error_type={e.GetType().Name}");}
            finally
            {
                await fixtureLifetime.CancelAsync();
                try { await fixtureCut; }
                catch (OperationCanceledException) when (fixtureLifetime.IsCancellationRequested) { }
                catch (SocketException error) { HostSessionLog.Write($"test_audio_cut_failed error_type={error.GetType().Name}"); }
                Volatile.Write(ref activeAudio, null);
                gate.RevokeFeature(SessionCapabilities.SystemAudio);current?.Dispose();
                if(!session.IsCancellationRequested)try{await WriteControl(new("component-unavailable-v5",Features:[SessionCapabilities.SystemAudio]));}catch(Exception e){HostSessionLog.Write($"audio_notification_failed error_type={e.GetType().Name}");}
            }

            async Task<(Stream? Stream, OpusAudioDatagrams? Path)> TryUpgrade(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested && gate.Allows(SessionCapabilities.SystemAudio))
                {
                    try
                    {
                        await Task.Delay(AudioRecoveryProtocol.UpgradeDelay(upgrades), ct);
                        var recovered = Volatile.Read(ref activeRecovered);
                        if (audioDatagrams is null && recovered is null) continue;
                        upgrades++;
                        return await AttachAudio(upgrade: true, ct, recovered);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException)
                    {
                        HostSessionLog.Write($"audio_datagram_probe_failed error_type={error.GetType().Name}");
                    }
                }
                return default;
            }

            async Task<(Stream Stream, OpusAudioDatagrams? Path)> AttachAudio(bool upgrade, CancellationToken ct, RecoveredPath? recovered = null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(AudioRecoveryProtocol.AttachTimeout);
                var ticket = new SessionTicket(DateTimeOffset.UtcNow + AudioRecoveryProtocol.AttachTimeout);
                OpusAudioDatagrams? next = !upgrade ? null : recovered is not null &&
                    OpusAudioDatagrams.CanCarry(recovered.Budget, SystemAudioFormat.ParseBitrate(opusFormat))
                    ? new(AudioCarrier(recovered.Datagrams), recovered.Budget, ticket.Value)
                    : audioDatagrams?.CreateGeneration(ticket.Value);
                if (upgrade && next is null) throw new IOException("No negotiated audio datagram carrier");
                int carrier = !upgrade ? 0 : recovered is not null &&
                    OpusAudioDatagrams.CanCarry(recovered.Budget, SystemAudioFormat.ParseBitrate(opusFormat)) ? 2 : 1;
                long sequence = ++offerSequence;
                using var slot = attachments?.Register(AudioRecoveryProtocol.BindKind, ticket);
                await WriteControl(new(AudioRecoveryProtocol.OfferKind, sequence, Width: carrier, Text: ticket.Value));
                var incoming = await Attach(slot, 2048, deadline.Token);
                try
                {
                    if (!AudioRecoveryProtocol.IsBinding(incoming.First, sequence) ||
                        !gate.Allows(SessionCapabilities.SystemAudio) || !ticket.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                        throw new AuthenticationException("Audio recovery binding rejected");
                    if (next is not null)
                    {
                        for (int i = 1; i <= AudioRecoveryProtocol.ProbeCount; i++)
                        {
                            using var probe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                            probe.CancelAfter(AudioRecoveryProtocol.ProbeTimeout);
                            await next.SendProbe(i, probe.Token);
                            if (await Wire.Read(incoming.Stream, probe.Token, 2048) != new Packet(AudioRecoveryProtocol.ProbeAckKind, i))
                                throw new AuthenticationException("Audio datagram probe rejected");
                            if (i != AudioRecoveryProtocol.ProbeCount)
                                await Task.Delay(AudioRecoveryProtocol.ProbeInterval, deadline.Token);
                        }
                    }
                    await Wire.Write(incoming.Stream, new(AudioRecoveryProtocol.ApprovedKind, sequence), deadline.Token);
                    slot?.Detach();
                    return (new TrafficAccountingStream(incoming.Stream, sharedCounters: audioCounters), next);
                }
                catch
                {
                    if (slot is null) incoming.Dispose();
                    throw;
                }
            }
        });
        static async Task CutFixtureAudio(TcpClient socket, string marker, CancellationToken stop)
        {
            while (!File.Exists(marker)) await Task.Delay(100, stop);
            socket.Client.Shutdown(SocketShutdown.Both);
            HostSessionLog.Write("test_audio_transport_cut");
        }

        var clipboardBudget = new FileLinkBudget();
        clipboardBudget.Reset(20 * 1024 * 1024);
        await using var clipboardPullClient = clipboardPullConnection is null ? null :
            new FileTransferClient(clipboardPullConnection.Stream, session.Token, maximumBytesPerSecond: 20 * 1024 * 1024);
        var remoteFiles = clipboardPullClient is null ? null :
            new ClipboardFilePull(clipboardPullClient, gate, session.Token, HostSessionLog.Write);
        var clipboardReady=new TaskCompletionSource<IFileClipboardPublisher?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fileSession = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var fileWorker = dataTraffic is null ? Task.CompletedTask : Task.Run(async () =>
        {
            var current = dataTraffic;
            IncomingConnection? recovered = null;
            try
            {
                var server = remoteFiles is not null
                    ? new FileTransferServer(null, gate, fileSources: clipboardSources)
                    : new FileTransferServer(fileRoot, gate, resumeFiles ? fileResumes : null,
                        () => !stop.IsCancellationRequested, token => clipboardReady.Task.WaitAsync(token), clipboardSources,
                        resumeOwner: deviceFingerprint);
                try { await server.Run(current, fileSession.Token); }
                catch (Exception error) when (fileRecovery && FileTransferServer.IsTransportInterrupted(error) &&
                    !fileSession.IsCancellationRequested && gate.Allows(SessionCapabilities.FileTransfer))
                {
                    current.Dispose();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fileSession.Token);
                    deadline.CancelAfter(FileRecoveryProtocol.AttachTimeout);
                    var recoveryTicket = new SessionTicket(DateTimeOffset.UtcNow + FileRecoveryProtocol.AttachTimeout);
                    using (var slot = attachments?.Register(FileRecoveryProtocol.BindKind, recoveryTicket))
                    {
                        await WriteControl(new(FileRecoveryProtocol.OfferKind, 1, Text: recoveryTicket.Value));
                        recovered = await Attach(slot, 2048, deadline.Token);
                        if (!FileRecoveryProtocol.IsBinding(recovered.First) || !gate.Allows(SessionCapabilities.FileTransfer) ||
                            !recoveryTicket.Consume(recovered.First.Text, DateTimeOffset.UtcNow))
                            throw new AuthenticationException("File recovery binding rejected");
                        await Wire.Write(recovered.Stream, new(FileRecoveryProtocol.ApprovedKind, 1), deadline.Token);
                        slot?.Detach();
                    }
                    current = new TrafficAccountingStream(recovered.Stream, sharedCounters: fileCounters);
                    await server.Run(current, fileSession.Token);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or AuthenticationException or
                InvalidDataException or OperationCanceledException or SocketException or System.Text.Json.JsonException)
            {
                gate.RevokeFeature(SessionCapabilities.FileTransfer);
                if (!session.IsCancellationRequested)
                {
                    HostSessionLog.Write($"file_transfer_disabled stage=data-worker error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                    try { await WriteControl(new("component-unavailable-v5", Features: [SessionCapabilities.FileTransfer],Text:error is IOException?"transport":null)); }
                    catch (Exception) when (session.IsCancellationRequested) { }
                }
            }
            finally
            {
                current.Dispose();
                recovered?.Dispose();
                if (fileResumes is not null && stop.IsCancellationRequested) await fileResumes.Clear();
            }
        }, session.Token);
        using var clipboardLifetime=CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        IContentClipboard CreateRichClipboard()
        {
            try
            {
                IContentClipboard provider=synthetic?new TestContentClipboard(backend=="test-clipboard-rich-failure",fileRoot,backend=="test-clipboard-files"):new WindowsTextClipboard(fileRoot,fileSources:clipboardSources, remoteFilePull:remoteFiles);
                clipboardReady.TrySetResult(provider as IFileClipboardPublisher);return provider;
            }
            catch{clipboardReady.TrySetResult(null);throw;}
        }
        long clipboardAttempt = 0;
        long lastMicrophoneRequest = 0;
        var microphoneAdmission = microphoneFixture ? new MicrophoneAdmission() : HostMicrophoneDriver.Admission;
        var fixtureMicrophoneRouter = microphoneFixture ? attachments ?? new AttachmentRouter() : null;
        var fixtureMicrophoneTarget = microphoneFixture
            ? new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 1) : null;
        CancellationTokenSource? fixtureMicrophoneLifetime = null;
        Task fixtureMicrophoneWorker = Task.CompletedTask;
        long fixtureMicrophoneRequest = 0;
        Task fixtureMicrophoneRouting = microphoneFixture && attachments is null ? RouteFixtureMicrophone() : Task.CompletedTask;
        var displayRouter = fixtureDisplays ? new AttachmentRouter() : attachments;
        Task fixtureDisplayRouting = fixtureDisplays ? RouteFixtureDisplay() : Task.CompletedTask;

        async Task RouteFixtureDisplay()
        {
            try
            {
                while (!session.IsCancellationRequested)
                {
                    var incoming = await Attach(null, 1024, session.Token);
                    if (!IsLoopback(incoming.Socket?.Client.RemoteEndPoint) || !displayRouter!.Route(incoming))
                        incoming.Dispose();
                }
            }
            catch (Exception error) when (session.IsCancellationRequested &&
                error is IOException or SocketException or OperationCanceledException) { }
        }

        async Task RouteFixtureMicrophone()
        {
            try
            {
                while (!session.IsCancellationRequested)
                {
                    var incoming = await listener.AcceptTcpClientAsync(session.Token);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    bool routed = false;
                    try
                    {
                        if (!IsLoopback(incoming.Client.RemoteEndPoint)) continue;
                        incoming.NoDelay = true;
                        routed = await fixtureMicrophoneRouter!.RouteStream(incoming.GetStream(), MicrophoneAttachment.BindKind,
                            certificate, deadline.Token);
                    }
                    catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException) { }
                    finally { if (!routed) incoming.Dispose(); }
                }
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        }

        static bool IsLoopback(EndPoint? endpoint) =>
            endpoint is IPEndPoint address && IPAddress.IsLoopback(address.Address);

        async Task RunMicrophone(long request, CancellationToken lifetime)
        {
            string status = "stopped";
            try
            {
                if (microphoneDriverAvailable)
                {
                    var scope = CurrentMicrophoneTarget();
                    if (scope is null || !await microphoneDriver!.IsTrusted() ||
                        scope != CurrentMicrophoneTarget())
                        status = "denied";
                    else if (microphoneAdmission.Offer(scope, hostApproved: true, viewerStarted: true) is { } grant)
                        await HostMicrophoneAttachment.RunToDriver(attachments!, microphoneAdmission, grant,
                            CurrentMicrophoneTarget, (ticket, _) => WriteControl(new(MicrophoneControl.Offer, request, Text: ticket)),
                            microphoneDriver, lifetime);
                    else status = "busy";
                }
                else
                {
                    var offer = microphoneAdmission.Offer(fixtureMicrophoneTarget!, hostApproved: true, viewerStarted: true)!;
                    bool heard = false;
                    await HostMicrophoneAttachment.Run(fixtureMicrophoneRouter!, microphoneAdmission, offer,
                        () => fixtureMicrophoneTarget,
                        (ticket, _) => WriteControl(new(MicrophoneControl.Offer, request, Text: ticket)),
                        async (stream, authorized, ct) =>
                        {
                            using var traffic = new TrafficAccountingStream(stream, leaveOpen: true);
                            try { await MicrophoneReceiveWorker.Run(traffic, ObserveSamples, authorized, ct); }
                            finally { Interlocked.Add(ref microphoneReceivedBytes, traffic.ReadBytes); }

                            void ObserveSamples(ReadOnlySpan<short> samples)
                            {
                                if (!heard && samples.ContainsAnyExcept((short)0))
                                {
                                    heard = true;
                                    HostSessionLog.Write("test_microphone_signal_received");
                                }
                            }
                        }, lifetime);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (UnauthorizedAccessException)
            {
                status = "denied";
            }
            catch (Exception error) when (error is IOException or AuthenticationException or InvalidDataException or
                OperationCanceledException or TimeoutException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or System.ComponentModel.Win32Exception)
            {
                status = error is TimeoutException ? "timed-out" : microphoneDriverAvailable ? "driver-failed" : "unavailable";
                HostSessionLog.Write($"microphone_failed type={error.GetType().Name}");
            }
            if (!session.IsCancellationRequested)
                await WriteControl(new(MicrophoneControl.Status, request, Text: status));
        }
        async Task<Stream?> ReattachClipboard(CancellationToken ct)
        {
            if (!ClipboardFormats.Granted(gate).Any) return null;
            long attempt = checked(++clipboardAttempt);
            var freshTicket = new SessionTicket(DateTimeOffset.UtcNow + ClipboardRecoveryProtocol.AttachTimeout);
            using var slot = attachments!.Register(ClipboardRecoveryProtocol.BindKind, freshTicket);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ClipboardRecoveryProtocol.AttachTimeout);
            await WriteControl(new(ClipboardRecoveryProtocol.OfferKind, attempt, Text: freshTicket.Value));
            var incoming = await slot.Read(deadline.Token);
            if (!ClipboardRecoveryProtocol.IsBinding(incoming.First, attempt) ||
                !freshTicket.Consume(incoming.First.Text, DateTimeOffset.UtcNow) || !ClipboardFormats.Granted(gate).Any)
                throw new AuthenticationException("Clipboard recovery binding rejected");
            await Wire.Write(incoming.Stream, new(ClipboardRecoveryProtocol.ApprovedKind, attempt), deadline.Token);
            slot.Detach(); // The authenticated stream now owns the accepted socket.
            return new TrafficAccountingStream(incoming.Stream, sharedCounters: clipboardCounters);
        }
        await using var richClipboard=lockedConsole ? null : new ClipboardContentSession(clipboardTraffic??throw new InvalidDataException("Current clipboard channel missing"),
            CreateRichClipboard,gate,clipboardLifetime.Token,HostSessionLog.Write,pollMilliseconds: remoteFiles is null ? 250 : 20, receiveFiles:remoteFiles is not null,
            reattach:clipboardRecovery?ReattachClipboard:null, delayedImages: delayedClipboardImages);
        var clipboardSender = Task.Run(async () =>
        {
            if (richClipboard is not null) await richClipboard.Completion;
            if(!session.IsCancellationRequested)foreach(string feature in features.Where(SessionCapabilities.IsClipboard))await WriteControl(new("component-unavailable-v5",Features:[feature]));
            await Task.Delay(Timeout.Infinite,session.Token);
        }, session.Token);
        // The sign encodes pause. Each resumed revision must start with a fresh keyframe.
        long videoPauseRevision = 0;
        long lastVideoPauseRequest = 0;
        var independentVideoPause = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        int forceKeyFrame = 1;
        long lastVideoWritten = 0;
        TcpTlsVideoChannel? replacement = null;
        using var replacementOwner = new ReplacementOwner();
        int disableHevc = 0;
        int forceIndependentRgb = 0;
        int fallbackRequested = 0;
        using var initialUdpLifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        string? hostFallbackReason = null;
        RecoveryProbe? currentProbe = null;
        long lastRecoveryOffer = 0;
        long preparedRecoveryControl = 0;
        long lastConfirmedRecoveryControl = 0;
        int recoveryAborted = 0;
        RecoveredPath? recoveryVideo = null;
        var firstFrameSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStandbyFrameSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SslStream?> PrepareRecoveredControl(WindowsQuicDatagrams candidate, Packet offer, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            SslStream? stream = null;
            try
            {
                candidate.EnableReliableStreams();
                stream = await AcceptQuicTls(candidate, QuicAttachment.ControlPriority, deadline.Token);
                var binding = await Wire.Read(stream, deadline.Token, 2048);
                if (binding != QuicRecoveryProtocol.ControlBind(offer))
                    throw new AuthenticationException("Invalid recovered QUIC control binding");
                await Wire.Write(stream, QuicRecoveryProtocol.ControlBound(offer.Sequence), deadline.Token);
                var bound = stream;
                stream = null;
                return bound;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                HostSessionLog.Write($"quic_control_recovery result=unavailable type={error.GetType().Name}");
                return null;
            }
            finally { stream?.Dispose(); }
        }
        async Task WatchQuicRecovery()
        {
            if (recoverVideo)
            {
                if (iceRecovery || directAfterTcpReconnect) await firstFrameSent.Task.WaitAsync(session.Token);
                if (directTcpStandby) await firstStandbyFrameSent.Task.WaitAsync(session.Token);
                while (quicBudget != 0 && Volatile.Read(ref fallbackRequested) == 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), session.Token);
                long stableAttempt = 0;
                Task<Packet>? cancelledOffer = null;
                for (long attempt = 1; ; attempt++)
                {
                    if (cancelledOffer is not null)
                    {
                        // A legacy Viewer can still be finishing this offer. Do
                        // not overlap its nomination with the next offer.
                        try { await cancelledOffer.WaitAsync(TimeSpan.FromSeconds(50), session.Token); }
                        catch (TimeoutException) { }
                        Volatile.Write(ref currentProbe, null);
                        cancelledOffer = null;
                    }
                    // An initial attachment failure has not switched away from
                    // a live UDP path. Retry it sooner, then use the normal cooldown.
                    var interval = iceRecovery && attempt == 1 ? TimeSpan.Zero :
                        quicBudget == 0 && attempt == 1 ? TimeSpan.FromSeconds(5) :
                        recoverQuicControl && directAfterTcpReconnect ? QuicRecoveryProtocol.DirectControlRetryInterval(attempt, Volatile.Read(ref lastConfirmedRecoveryControl)) :
                        iceRecovery ? QuicRecoveryProtocol.MinimumRetryInterval :
                        QuicRecoveryProtocol.VideoRetryInterval(attempt, stableAttempt);
                    await Task.Delay(interval, session.Token);
                    using var network = iceRecovery ? new IceAttemptNetworkWatch(session.Token) : null;
                    var attemptToken = network?.Token ?? session.Token;
                    using var candidate = OpenDatagrams();
                    if (candidate is null) continue;
                    using var recoveryIce = iceRecovery
                        ? LibjuiceIceVideoPath.TryOpen(new IPEndPoint(IPAddress.Loopback, candidate.Port), diagnostic: HostSessionLog.Write, stunAttempt: attempt - 1,
                            outboundProbe: DiagnosticLogSetting.Host.Detailed
                                ? message => HostSessionLog.WriteSample($"{message} attempt={attempt}") : null)
                        : null;
                    try
                    {
                        string? description = recoveryIce is null ? null :
                            await IceVideoProtocol.GatherRecoveryDescription(recoveryIce, attemptToken,
                                message => HostSessionLog.Write($"{message} attempt={attempt}"));
                        if (iceRecovery && description is null) continue;
                        attemptToken.ThrowIfCancellationRequested();
                        var recoveryTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(iceRecovery ? 50 : 10));
                        var current = new RecoveryProbe(attempt);
                        Volatile.Write(ref currentProbe, current);
                        Interlocked.Exchange(ref lastRecoveryOffer, attempt);
                        var recoveryOffer = description is null ? QuicRecoveryProtocol.Offer(attempt, candidate.Port, recoveryTicket.Value) :
                            QuicRecoveryProtocol.IceOffer(attempt, candidate.Port, recoveryTicket.Value, description);
                        await WriteControl(recoveryOffer);
                        if (synthetic && attempt == 1 && Environment.GetEnvironmentVariable("RELAXDESK_TEST_ICE_NETWORK_CHANGE") == "1")
                            network?.Cancel();
                        if (recoveryIce is not null)
                        {
                            using var nomination = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                            nomination.CancelAfter(QuicRecoveryProtocol.IceNominationLimit + TimeSpan.FromSeconds(2));
                            try
                            {
                                string? remote = await current.IceDescription.Task.WaitAsync(nomination.Token);
                                if (remote is null)
                                    continue;
                                var nominated = recoveryIce.Nominate(remote, nomination.Token);
                                if (await Task.WhenAny(nominated, current.Result.Task) == current.Result.Task &&
                                    (await current.Result.Task).Width == 0)
                                {
                                    await nomination.CancelAsync();
                                    try { await nominated; }
                                    catch (OperationCanceledException) when (!session.IsCancellationRequested) { }
                                    attemptToken.ThrowIfCancellationRequested();
                                    continue;
                                }
                                if (!await nominated)
                                {
                                    HostSessionLog.Write("ice_recovery_nomination result=failed");
                                    continue;
                                }
                            }
                            catch (OperationCanceledException) when (!attemptToken.IsCancellationRequested)
                            {
                                HostSessionLog.Write("ice_recovery_nomination result=timeout");
                                continue;
                            }
                        }
                        using var probe = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                        probe.CancelAfter(QuicDatagramAttachment.ProbeLimit + TimeSpan.FromSeconds(1));
                        int bound = 0;
                        try
                        {
                            bound = await QuicDatagramAttachment.Accept(candidate, recoveryTicket, probe.Token);
                            ApplyMediaDscp(candidate);
                        }
                        catch (Exception error) when (!attemptToken.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error)) { }
                        using var recoveredControl = bound != 0 && quicRecoveryControl is { CanStage: true }
                            ? await PrepareRecoveredControl(candidate, recoveryOffer, attemptToken) : null;
                        try
                        {
                            var result = await current.Result.Task.WaitAsync(TimeSpan.FromSeconds(2), attemptToken);
                            int budget = QuicRecoveryProtocol.ReadResult(result, attempt, bound, recoverQuicControl);
                            HostSessionLog.Write($"udp_recovery_probe budget={budget}");
                            if (budget != 0)
                            {
                                network?.Dispose();
                                attemptToken.ThrowIfCancellationRequested();
                                Volatile.Write(ref recoveryAborted, 0);
                                Volatile.Write(ref hostFallbackReason, null);
                                if (result.Code == 1 && recoveredControl is not null)
                                {
                                    quicRecoveryControl!.Stage(new TrafficAccountingStream(recoveredControl, sharedCounters: controlCounters));
                                    Volatile.Write(ref preparedRecoveryControl, attempt);
                                }
                                Volatile.Write(ref recoveryVideo, new RecoveredPath(candidate, new DatagramVideoChannel(budget,
                                    candidate.SendVideoWithStallLimitAsync, candidate.ReceiveAsync, displayVersion != 0, video is not null,
                                    recoveryDiagnostic: message => HostSessionLog.Write($"{message} attempt={attempt}")) { KeyFrameRepair = repairKeys }, budget));
                                Interlocked.Exchange(ref forceKeyFrame, 1);
                                long? activeSince = null;
                                long baselineSequence = 0;
                                while (Volatile.Read(ref recoveryVideo) is not null)
                                {
                                    await Task.Delay(TimeSpan.FromMilliseconds(200), session.Token);
                                    if (stableAttempt == attempt || Volatile.Read(ref activeRecovered)?.Datagrams != candidate)
                                        continue;
                                    if (activeSince is null)
                                    {
                                        activeSince = Environment.TickCount64;
                                        baselineSequence = Interlocked.Read(ref lastVideoWritten);
                                    }
                                    // Keep ticket sequences monotonic. Only the retry delay resets.
                                    if (Environment.TickCount64 - activeSince.Value >= 8000 &&
                                        Interlocked.Read(ref lastVideoWritten) - baselineSequence >= 30 &&
                                        (!recoverQuicControl || Volatile.Read(ref lastConfirmedRecoveryControl) == attempt))
                                        stableAttempt = attempt;
                                }
                            }
                        }
                        catch (TimeoutException) { HostSessionLog.Write("udp_recovery_probe result=timeout"); }
                    }
                    catch (OperationCanceledException) when (!session.IsCancellationRequested && attemptToken.IsCancellationRequested)
                    {
                        cancelledOffer = Volatile.Read(ref currentProbe)?.Result.Task;
                        HostSessionLog.Write("ice_recovery_probe result=network-changed");
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref preparedRecoveryControl, 0, attempt);
                        if (cancelledOffer is null) Volatile.Write(ref currentProbe, null);
                    }
                }
            }
            await Task.Delay(Timeout.Infinite, session.Token);
        }
        var adaptation = quicBudget == 0 ? null : new QuicBitrateController();
        void AbortRecoveredPath(string? cause = null)
        {
            if (Interlocked.Exchange(ref recoveryAborted, 1) == 0) Volatile.Write(ref hostFallbackReason, cause);
            Volatile.Write(ref activeRecovered, null);
            Interlocked.Exchange(ref forceKeyFrame, 1);
        }
        async Task WatchProducer()
        {
            Task diagnostic = Task.CompletedTask;
            long nextSample = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(session.Token))
            {
                var action = producerWatch.Poll(Environment.TickCount64);
                if (action == ProducerAction.None) continue;
                Interlocked.Exchange(ref forceKeyFrame, 1);
                long revision = producerWatch.Revision;
                string blockedStage = producerWatch.Stage;
                if (diagnostic.IsCompleted && Environment.TickCount64 >= nextSample)
                {
                    nextSample = Environment.TickCount64 + 10000;
                    var token = session.Token;
                    diagnostic = Task.Run(async () =>
                    {
                        try
                        {
                            if (!DiagnosticLogSetting.Host.Enabled || token.IsCancellationRequested) return;
                            var trace = await ProducerStackProbe.Capture(producerWatch.ProducerId, token);
                            HostSessionLog.WriteSampleAlways($"producer_stack stage={blockedStage} same_operation={revision == producerWatch.Revision} {trace}");
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            if (!token.IsCancellationRequested)
                                HostSessionLog.WriteSampleAlways($"producer_stack result=failed error={ex.GetType().Name}");
                        }
                    });
                }
                HostSessionLog.Write($"producer_watch action={action} stage={producerWatch.Stage} encoded={Interlocked.Read(ref lastEncoded)} sent={Interlocked.Read(ref lastVideoWritten)} queue_depth={queue.Depth}");
            }
        }
        async Task WatchNetworkQuality()
        {
            if (adaptation is null && !recoverVideo) { await Task.Delay(Timeout.Infinite, session.Token); return; }
            var watch = new QuicReturnPathWatch();
            WindowsQuicDatagrams? previous = null;
            long nextQuality = Environment.TickCount64 + 1000;
            long previousWritten = 0, unchangedSince = 0;
            bool quietReported = false;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(standbyVideo is null ? 1000 : 20));
            while (await timer.WaitForNextTickAsync(session.Token))
            {
                var recovered = Volatile.Read(ref activeRecovered);
                var source = recovered?.Datagrams ?? (Volatile.Read(ref fallbackRequested) == 0 ? datagrams : null);
                long now = Environment.TickCount64;
                if (!ReferenceEquals(previous, source))
                {
                    previous = source;
                    watch = new QuicReturnPathWatch(recovered is null ? null : now);
                }
                var snapshot = source?.ReadPathStatistics();
                if (standbyVideo is not null && source is not null &&
                    watch.Observe(now, Interlocked.Read(ref lastVideoWritten), snapshot))
                {
                    if (recovered is null) RequestTcpFallback("udp-host-send-interrupted");
                    else if (ReferenceEquals(recovered, Volatile.Read(ref activeRecovered)))
                        AbortRecoveredPath("udp-host-send-interrupted");
                    HostSessionLog.Write($"udp_return_silent rx={snapshot?.ReceivedPackets} tx={snapshot?.Send?.SentPackets} rtt_us={snapshot?.RttMicroseconds}");
                    continue;
                }
                if (watch.PrepareKeyFrame && source is not null && standbyVideo is not null)
                    Interlocked.Exchange(ref forceKeyFrame, 1);
                if (now < nextQuality) continue;
                nextQuality = now + 1000;
                long waitMs = (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref captureBackpressureTicks)).TotalMilliseconds;
                long written = Interlocked.Read(ref lastVideoWritten);
                recovered?.Adaptation.ObserveProducerWait(now, waitMs, written);
                // A static desktop is legal. Emit one progress snapshot, not an error or reconnect.
                if (written != previousWritten)
                {
                    previousWritten = written;
                    unchangedSince = now;
                    quietReported = false;
                }
                else if (written != 0 && !quietReported && now - unchangedSince >= 1500)
                {
                    quietReported = true;
                    HostSessionLog.Write($"video_quiet stage={producerWatch.Stage} captures={Interlocked.Read(ref lastCaptured)} encoded={Interlocked.Read(ref lastEncoded)} sent={written} queue_depth={queue.Depth} producer_wait_ms={waitMs} recovered={recovered is not null}");
                }
                if (DiagnosticLogSetting.Host.Detailed)
                    HostSessionLog.WriteSample($"video_progress session_id={diagnosticSessionId} recovered={recovered is not null} captures={Interlocked.Read(ref lastCaptured)} encoded={Interlocked.Read(ref lastEncoded)} sent={written} send_ms={Interlocked.Read(ref lastSendMs)} queue_depth={queue.Depth} producer_wait_ms={waitMs}");
                if (recovered is not null)
                {
                    if (snapshot is { Send: not null } recoveredSample)
                    {
                        recovered.Adaptation.Observe(recoveredSample);
                        if (recovered.Adaptation.PreferReliableMedia && ReferenceEquals(recovered, Volatile.Read(ref activeRecovered)))
                        {
                            HostSessionLog.Write("media_transport=TCP/TLS fallback=udp-recovered-persistent-loss");
                            AbortRecoveredPath("udp-recovered-persistent-loss");
                        }
                    }
                }
                else if (adaptation is not null && (Volatile.Read(ref fallbackRequested) == 0 || Volatile.Read(ref activeAudio) is { UsesDatagrams: true }) &&
                    (snapshot ?? datagrams!.ReadPathStatistics()) is { Send: not null } sample)
                {
                    adaptation.Observe(sample);
                    if (Volatile.Read(ref activeAudio) is { UsesDatagrams: true } audio)
                    {
                        if (opusFormat == SystemAudioFormat.AutomaticOffer) audio.SetOpusBitrate(adaptation.AudioBitrate);
                        audio.SetOpusLossPercent(adaptation.AudioLossPercent);
                    }
                    if (standbyVideo is not null && adaptation.PreferReliableMedia)
                        RequestTcpFallback("udp-persistent-loss");
                }
            }
            await Task.Delay(Timeout.Infinite, session.Token);
        }
        void RequestTcpFallback(string? reason = null)
        {
            if (Interlocked.Exchange(ref fallbackRequested, 1) != 0) return;
            // Release an in-flight fragment write as soon as the standby path is selected.
            if (quicBudget != 0) initialUdpLifetime.Cancel();
            Volatile.Write(ref hostFallbackReason, reason);
            Interlocked.Exchange(ref forceKeyFrame, 1);
            HostSessionLog.Write($"media_transport=TCP/TLS fallback={reason ?? "udp-viewer-request"}");
        }

        async Task WatchTcpFallback()
        {
            while (standbyVideo is not null)
            {
                Packet request;
                try { request = await Wire.Read(standbyMedia!, session.Token, 2048); }
                catch (Exception error) when ((directTcpStandby || quicBudget != 0 || Volatile.Read(ref activeRecovered) is not null) &&
                    !session.IsCancellationRequested &&
                    error is IOException or SocketException)
                {
                    // An active video path can outlive its optional standby.
                    break;
                }
                if (offerStandbyKeepAlive && request == new Packet(TcpVideoFallbackProtocol.KeepAlive))
                    continue;
                if (request != new Packet("media-fallback-v2"))
                    throw new InvalidDataException("Invalid TCP media fallback request");
                if (Volatile.Read(ref currentProbe) is not null)
                {
                    if (Volatile.Read(ref activeRecovered)?.Adaptation.UnderLoss == true)
                    {
                        HostSessionLog.Write("media_transport=TCP/TLS fallback=udp-recovered-persistent-loss");
                        AbortRecoveredPath("udp-recovered-persistent-loss");
                    }
                    else AbortRecoveredPath();
                }
                else if (directTcpStandby) RequestTcpFallback(TcpVideoFallbackProtocol.Reason);
                else if (quicBudget == 0) continue;
                else if (adaptation?.UnderLoss == true)
                    RequestTcpFallback("udp-persistent-loss");
                else RequestTcpFallback();
            }
            await Task.Delay(Timeout.Infinite, session.Token);
        }
        var pauseClock = backend == "test-desktop-pause-expiry" ? new TestDesktopPauseClock() : null;
        var desktopPause = new DesktopElevationPause(pauseClock);
        bool simulatedPause = backend == "test-desktop-pause" || pauseClock is not null;
        int transitionPhase = 0;
        WindowsSessionSnapshot TestDesktop() =>
            new(1, 0, true, "Default", Volatile.Read(ref transitionPhase) == 1 ? null : "Default");
        async Task SimulateLocalElevation()
        {
            if (simulatedPause)
            {
                await firstFrameSent.Task.WaitAsync(session.Token);
                await desktopPause.Begin(TestDesktop()).WaitAsync(session.Token);
                Volatile.Write(ref transitionPhase, 1);
                await WriteControl(new("desktop-paused-v2"));
                if (pauseClock is not null)
                {
                    pauseClock.Expire();
                    await Task.Delay(Timeout.Infinite, session.Token);
                    return;
                }
                await Task.Delay(1100, session.Token);
                Volatile.Write(ref transitionPhase, 2);
                await WriteControl(new("desktop-resumed-v2"));
                desktopPause.Resume(TestDesktop());
            }
            await Task.Delay(Timeout.Infinite, session.Token);
        }
        var failures = new FirstSessionFailure();
        if(displaySelection is not null)HostSessionLog.Write($"capture_display device={displaySelection.Device} x={displaySelection.Bounds.X} y={displaySelection.Bounds.Y} width={displaySelection.Bounds.Width} height={displaySelection.Bounds.Height} compatibility_gdi={displaySelection.RequiresGdi}");
        WindowsDisplaySelection? inputTarget = null;
        var independentInputSync = new object();
        var independentInputTargets = new System.Collections.Concurrent.ConcurrentDictionary<string, (long Generation, WindowsDisplaySelection? Selection)>();
        using var inputDesktop = elevated is not null ? null :
            synthetic ? InputContracts.CreateLoopbackSession() : new WindowsInputSession(() => inputTarget ?? displays?.Active ?? displaySelection!, cachePointerGeometry: true);
        void ReleaseDisplayInput()
        {
            if (elevated is not null) elevated.Release(session.Token).GetAwaiter().GetResult();
            else inputDesktop?.ReleaseAll();
        }
        void ReleaseControlInput()
        {
            int held = synthetic ? inputDesktop?.HeldCount ?? 0 : 0;
            ReleaseDisplayInput();
            if (synthetic) HostSessionLog.Write($"test_control_handoff_release before={held} after={inputDesktop?.HeldCount ?? 0}");
        }
        if (offerControlFallback && quicControl is not null)
            controlFallback = new(controlTraffic, new TrafficAccountingStream(control, leaveOpen: true, sharedCounters: controlCounters),
                host: true, session.Token, ReleaseControlInput, keepStandbyAlive: offerControlKeepAlive);
        if (recoverQuicControl)
            quicRecoveryControl = new(controlFallback is null ? controlTraffic :
                new TrafficAccountingStream(control, leaveOpen: true, sharedCounters: controlCounters), null, host: true, session.Token, ReleaseControlInput,
                preserveInputOnPromotion: true, promotionCommitted: () => HostSessionLog.Write("quic_control_recovery result=committed"),
                initialChannel: controlFallback);
        bool elevatedInputForwarded = false;
        string? elevatedDisplay = displaySelection?.Device;
        Func<bool> canForwardInput = () => gate.InputAuthorized && !desktopPause.IsPaused;
        int ignoredDisplayInputs=0;
        bool ordinaryInputBlocked = false;
        int firstInputApplied = 0;
        DesktopBinding? desktopBinding = elevated?.Desktop is { } initialDesktop
            ? new(initialDesktop.Epoch, displays!.Switch.Generation) : null;
        var displayWorkers = new Dictionary<string, Task>(StringComparer.Ordinal);
        long lastDisplayRequest = 0;

        async Task RequestIndependentDisplay(Packet packet)
        {
            var id = packet.DisplayId;
            if (id is not { Length: > 0 and <= 32 } || packet.Sequence <= lastDisplayRequest ||
                packet.DisplayGeneration is < 1 or > 1_000_000 ||
                packet != new Packet(DisplayVideoChannel.RequestKind, packet.Sequence, DisplayId: id,
                    DisplayGeneration: packet.DisplayGeneration))
                throw new InvalidDataException("Invalid independent display video request");
            lastDisplayRequest = packet.Sequence;
            foreach (string completed in displayWorkers.Where(entry => entry.Value.IsCompletedSuccessfully)
                .Select(entry => entry.Key).ToArray())
            {
                displayWorkers.Remove(completed);
                independentVideoPause.TryRemove(completed, out _);
            }

            var layout = displays?.Switch.Snapshot;
            var originalSelection = displays?.Active;
            var settings = video?.Current ?? videoPolicy.Apply(VideoSettingsProtocol.Default).Settings;
            int? maximumHeight = settings.MaximumHeight;
            var region = layout is null ? null : DisplayWindowLayout.CalculateIndependent(layout, maximumHeight)
                .FirstOrDefault(item => item.DisplayId == id);
            if (displayRouter is null || (!fixtureDisplays && originalSelection is null) || elevated is not null ||
                (videoPolicy.MaximumBitrate is not null && !sharedVideoBudget) || layout is null ||
                (!independentOnly && layout.Selected != "all") || region is null ||
                packet.DisplayGeneration != layout.Generation || !displays!.Switch.Ready || desktopPause.IsPaused ||
                displayWorkers.Count >= maximumIndependentDisplays || displayWorkers.ContainsKey(id))
            {
                await WriteControl(new(DisplayVideoChannel.UnavailableKind, packet.Sequence, DisplayId: id,
                    DisplayGeneration: packet.DisplayGeneration));
                return;
            }
            var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(5));
            var slot = displayRouter.RegisterDisplayVideo(ticket, layout, id);
            try
            {
                await WriteControl(new(DisplayVideoChannel.OfferKind, packet.Sequence,
                    Width: region.VideoRegion.Width, Height: region.VideoRegion.Height, Text: ticket.Value,
                    DisplayId: id, DisplayGeneration: layout.Generation));
                displayWorkers[id] = Task.Run(RunIndependentDisplay);
            }
            catch { slot.Dispose(); throw; }

            async Task RunIndependentDisplay()
            {
                PipelineMetrics? metrics = null;
                long previousSendStarted = 0;
                using (slot)
                try
                {
                    using var attachLimit = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    attachLimit.CancelAfter(TimeSpan.FromSeconds(5));
                    var connection = await slot.Read(attachLimit.Token);
                    if (!Current()) return;
                    using var scope = new DisplayVideoSession(layout, maximumHeight);
                    using var stream = await scope.Open(connection.Stream, id, attachLimit.Token);
                    if (fixtureDisplays || DiagnosticLogSetting.Host.Detailed) metrics = new();
                    using var streamStop = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    using var frameWait = new VideoFrameWait(streamStop.Token);
                    var peer = WatchPeer(connection.Stream, streamStop);
                    int gopSeconds = hello.VideoProfile?.GopSeconds ?? 0;
                    var rateControl = hello.VideoProfile?.RateControl ?? VideoRateControlPreference.Auto;
                    int qualityQp = hello.VideoProfile?.QualityQp ?? 0;
                    try
                    {
                        if (fixtureDisplays)
                        {
                            long FrameTimestamp(int index) => index * TimeSpan.TicksPerSecond / settings.FramesPerSecond;
                            if (fixtureDisplayMode == "4k-first-frame-stall" && id == "test-left" &&
                                Interlocked.Exchange(ref fixtureDisplayDrops, 1) == 0)
                            {
                                HostSessionLog.Write("test_display_first_frame_stalled display=test-left");
                                await Task.Delay(Timeout.InfiniteTimeSpan, streamStop.Token);
                                return;
                            }
                            int width = region.VideoRegion.Width, height = region.VideoRegion.Height;
                            var pixels = new byte[width * height * 4];
                            for (int i = 0; i < pixels.Length; i += 4)
                            {
                                pixels[i + (region.DisplayId == "test-primary" ? 2 : 0)] = 220;
                                pixels[i + 3] = 255;
                            }
                            var keys = new (EncodedVideo Frame, long EncodeMicroseconds)[fixtureSustainedDisplay ? 2 : 1];
                            using (var fixtureCodec = new H264Encoder(null, width, height, hardware: false,
                                settings.FramesPerSecond, settings.Bitrate, gopSeconds, rateControl, qualityQp))
                            {
                                var control = fixtureCodec.ReadRateControl();
                                HostSessionLog.Write($"test_display_encoder display={id} bitrate={settings.Bitrate} generation={settings.Generation} fps={settings.FramesPerSecond} gop={fixtureCodec.ReadGopFrames()} rate_mode={control?.Mode} mean_bitrate={control?.MeanBitrate}");
                                for (int index = 0; index < keys.Length; index++)
                                {
                                    if (index != 0)
                                        for (int pixel = 1; pixel < pixels.Length; pixel += 4) pixels[pixel] = 180;
                                    long encodeStarted = Stopwatch.GetTimestamp();
                                    var key = fixtureCodec.EncodeBgra(pixels, FrameTimestamp(index), true);
                                    if (key is not { KeyFrame: true }) throw new IOException("Fixture keyframe missing");
                                    keys[index] = (key, (long)Stopwatch.GetElapsedTime(encodeStarted).TotalMicroseconds);
                                }
                            }
                            int frameCount = fixtureSustainedDisplay ? 12 : 1;
                            for (int index = 0; index < frameCount && Current() && !streamStop.IsCancellationRequested; index++)
                            {
                                var key = keys[index == frameCount - 1 ? keys.Length - 1 : 0];
                                var frame = new MediaFrame(MediaCodec.H264, index + 1, FrameTimestamp(index), width, height, true,
                                    false, 0, key.EncodeMicroseconds, [], key.Frame.Data, layout.Generation, settings.Generation);
                                long sendStarted = Stopwatch.GetTimestamp();
                                await stream.Channel.Write(frame, streamStop.Token);
                                RecordSent(frame, sendStarted);
                                independentInputTargets[id] = (layout.Generation, null);
                                if (index + 1 < frameCount && WaitForNextFrame(sendStarted, settings.FramesPerSecond)) break;
                            }
                            if (fixtureDisplayMode == "4k-recovery" && id == "test-left" &&
                                Interlocked.Exchange(ref fixtureDisplayDrops, 1) == 0)
                            {
                                await Task.Delay(1_500, streamStop.Token);
                                HostSessionLog.Write("test_display_stream_dropped display=test-left");
                                return;
                            }
                            while (Current() && !streamStop.IsCancellationRequested)
                                await Task.Delay(50, streamStop.Token);
                            return;
                        }
                        var selected = originalSelection!.Select(id);
                        WindowsSessionAccess.EnsureAllowed();
                        using var capture = CreateCapture(backend, selected);
                        int fps = settings.FramesPerSecond;
                        using var encoder = new DisplayCaptureEncoder(capture, region,
                            hardware: !videoPolicy.ForceSoftwareEncoder && hello.VideoProfile?.Encoder != VideoEncoderPreference.SoftwareOnly &&
                                capture is DxgiCaptureBackend, fps, settings.Bitrate, settings.Generation, gopSeconds,
                            diagnostic: message => HostSessionLog.Write($"{message} display={id} video_generation={settings.Generation}"),
                            rateControl: rateControl, qualityQp: qualityQp);
                        int effectiveFps = encoder.EffectiveFramesPerSecond;
                        long lastFrameRevision = 0;
                        while (!streamStop.IsCancellationRequested && Current())
                        {
                            long revision = independentVideoPause.GetValueOrDefault(id);
                            if (revision < 0)
                            {
                                if (frameWait.WaitForCancellation(TimeSpan.FromMilliseconds(10))) break;
                                continue;
                            }
                            long began = Stopwatch.GetTimestamp();
                            WindowsSessionAccess.EnsureAllowed();
                            var frame = encoder.Read(forceKeyFrame: revision != lastFrameRevision);
                            if (frame is not null && (revision == lastFrameRevision || frame.KeyFrame) &&
                                revision == independentVideoPause.GetValueOrDefault(id) && !streamStop.IsCancellationRequested && Current())
                            {
                                using var writeLimit = CancellationTokenSource.CreateLinkedTokenSource(streamStop.Token);
                                writeLimit.CancelAfter(TimeSpan.FromSeconds(2));
                                long sendStarted = Stopwatch.GetTimestamp();
                                stream.Channel.Write(frame, writeLimit.Token).GetAwaiter().GetResult();
                                RecordSent(frame, sendStarted);
                                lastFrameRevision = revision;
                                independentInputTargets[id] = (layout.Generation, selected);
                            }
                            if (effectiveFps != encoder.EffectiveFramesPerSecond)
                            {
                                effectiveFps = encoder.EffectiveFramesPerSecond;
                                HostSessionLog.WriteSample($"display_software_encode_pacing display={id} video_generation={settings.Generation} fps_limit={effectiveFps}");
                            }
                            if (WaitForNextFrame(began, effectiveFps)) break;
                        }

                        bool WaitForNextFrame(long started, int fps)
                        {
                            var wait = TimeSpan.FromSeconds(1d / fps) - Stopwatch.GetElapsedTime(started);
                            return wait > TimeSpan.Zero && frameWait.WaitForCancellation(wait);
                        }
                    }
                    finally
                    {
                        await streamStop.CancelAsync();
                        await peer;
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or
                    InvalidDataException or ExternalException or ArgumentException)
                { HostSessionLog.Write($"display_media_ended type={error.GetType().Name}"); }
                finally
                {
                    lock (independentInputSync)
                        if (independentInputTargets.TryRemove(id, out _) && independentOnly)
                            inputDesktop?.ReleaseAll();
                    if (metrics is not null)
                    {
                        var snapshot = metrics.Snapshot(0, 0);
                        var rate = PipelineRate.Between(null, snapshot);
                        var timing = string.Join(' ', snapshot.Stages.Select(stage => FormattableString.Invariant(
                            $"{stage.Name}_samples={stage.Samples} {stage.Name}_p50_ms={stage.P50Milliseconds:F2} {stage.Name}_p95_ms={stage.P95Milliseconds:F2}")));
                        string report = FormattableString.Invariant(
                            $"display_media_metrics display={id} display_generation={layout.Generation} video_generation={settings.Generation} frames={snapshot.Frames} application_bytes={snapshot.ApplicationBytes} elapsed_s={snapshot.ElapsedSeconds:F3} fps={rate.FramesPerSecond:F2} application_mbps={rate.ApplicationMegabitsPerSecond:F3}");
                        if (fixtureDisplays) HostSessionLog.Write(report + " " + timing);
                        else HostSessionLog.WriteSample(report + " " + timing);
                    }
                }

                void RecordSent(MediaFrame frame, long sendStarted)
                {
                    if (metrics is null) return;
                    if (!fixtureDisplays) metrics.Add("capture", frame.CaptureMicroseconds / 1000d);
                    metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
                    metrics.Add("send", Stopwatch.GetElapsedTime(sendStarted).TotalMilliseconds);
                    if (previousSendStarted != 0)
                        metrics.Add("send_interval", Stopwatch.GetElapsedTime(previousSendStarted, sendStarted).TotalMilliseconds);
                    previousSendStarted = sendStarted;
                    metrics.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
                }
            }

            static async Task WatchPeer(Stream stream, CancellationTokenSource stop)
            {
                try
                {
                    // The attachment is send-only after binding. EOF or peer data
                    // retires it even when a static desktop emits no new frame.
                    _ = await stream.ReadAsync(new byte[1], stop.Token);
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
                finally { await stop.CancelAsync(); }
            }

            bool Current()
            {
                if (desktopPause.IsPaused || !displays.Switch.Ready || displays.Switch.Generation != layout.Generation ||
                    (video is not null && video.Current.Generation != settings.Generation))
                    return false;
                if (fixtureDisplays) return true;
                if (originalDesktop is null) return false;
                var desktop = WindowsSessionAccess.Read();
                return desktop.Denial is null && desktop.SessionChangeFrom(originalDesktop) is null;
            }
        }

        var input = Task.Run(async () =>
        {
            using var directControl = prepareDirectControl ? await PrepareDirectControl() : null;
            if (prepareDirectControl && stopAttachmentListener) listener.Stop();
            var directControlMigration = directControl is null ? null : new DirectControlMigration(controlTraffic,
                new TrafficAccountingStream(directControl.Stream, sharedCounters: controlCounters), host: true, session.Token, ReleaseControlInput);
            directControlReady?.TrySetResult(directControlMigration);
            if (directControlMigration is not null)
            {
                await firstFrameSent.Task.WaitAsync(session.Token);
                await directControlMigration.OfferAfterFirstFrame(session.Token);
            }
            while (true)
            {
                var packet = await (quicRecoveryControl?.Read(session.Token) ?? directControlMigration?.Read(session.Token) ?? controlFallback?.Read(session.Token) ??
                    SessionControl.Read(controlTraffic, session.Token));
                switch (packet.Kind)
                {
                    case QuicRecoveryProtocol.ControlReadyKind:
                        if (!recoverQuicControl || packet.Sequence <= 0 || packet.Sequence > Interlocked.Read(ref lastRecoveryOffer) ||
                            packet != QuicRecoveryProtocol.ControlReady(packet.Sequence))
                            throw new InvalidDataException("Invalid QUIC control readiness");
                        if (Interlocked.CompareExchange(ref preparedRecoveryControl, 0, packet.Sequence) == packet.Sequence &&
                            Volatile.Read(ref recoveryVideo) is not null)
                        {
                            Volatile.Write(ref lastConfirmedRecoveryControl, packet.Sequence);
                            await quicRecoveryControl!.OfferAfterFirstFrame(session.Token);
                            HostSessionLog.Write($"quic_control_recovery result=offered attempt={packet.Sequence}");
                        }
                        continue;
                    case QuicRecoveryProtocol.IceDescriptionKind:
                    {
                        var pendingIce = Volatile.Read(ref currentProbe);
                        if (!iceRecovery || !QuicRecoveryProtocol.IsIceDescription(packet) ||
                            packet.Sequence > Interlocked.Read(ref lastRecoveryOffer) ||
                            pendingIce?.Attempt == packet.Sequence &&
                            !pendingIce.IceDescription.TrySetResult(IceVideoProtocol.FilterDescription(packet.Text)))
                            throw new InvalidDataException("Unexpected ICE recovery description");
                        continue;
                    }
                    case QuicRecoveryProtocol.ResultKind:
                    {
                        if (!QuicRecoveryProtocol.IsResult(packet, recoverQuicControl))
                            throw new InvalidDataException("Invalid QUIC recovery result");
                        var probe = Volatile.Read(ref currentProbe);
                        if (packet.Sequence > Interlocked.Read(ref lastRecoveryOffer) ||
                            probe?.Attempt == packet.Sequence && !probe.Result.TrySetResult(packet))
                            throw new InvalidDataException("Unexpected QUIC recovery result");
                        continue;
                    }
                    case "input" or "input-v2":
                    {
                        if (synthetic && displays is null && elevated is null) throw new AuthenticationException("Input disabled in synthetic video test");
                        Task<bool>? forwarding = null;
                        string? nextElevatedDisplay = null;
                        if (!gate.TryExecuteInput(packet, () => {
                                session.Token.ThrowIfCancellationRequested();
                                if (desktopPause.IsPaused) return;
                                void Inject()
                                {
                                    if (packet.DisplayId is { } targetId)
                                    {
                                        lock (independentInputSync)
                                        {
                                            if (!independentOnly || elevated is not null ||
                                                !independentInputTargets.TryGetValue(targetId, out var target) ||
                                                target.Generation != packet.DisplayGeneration) return;
                                            inputTarget = target.Selection;
                                            try
                                            {
                                                if (inputDesktop!.TryInjectOrdinary(packet.Input!))
                                                {
                                                    recordInputActivity?.Invoke();
                                                    if (synthetic) HostSessionLog.Write($"test_independent_display_input display={targetId}");
                                                }
                                            }
                                            finally { inputTarget = null; }
                                        }
                                        return;
                                    }
                                    if (packet.Input?.Kind == "sas")
                                    {
                                        if (elevated?.LockedConsole == true &&
                                            Volatile.Read(ref desktopBinding) is { } sasBinding &&
                                            sasBinding.DisplayGeneration == packet.DisplayGeneration &&
                                            elevated.RequestSecureAttention(sasBinding.Epoch))
                                            recordInputActivity?.Invoke();
                                        return;
                                    }
                                    if (synthetic && elevated is null)
                                    {
                                        if (packet.Input is { } fixtureInput) inputDesktop!.Inject(fixtureInput);
                                        else inputDesktop!.InjectLegacy(packet.Code, packet.Up, packet.X, packet.Y);
                                        recordInputActivity?.Invoke();
                                        HostSessionLog.Write($"test_display_input generation={packet.DisplayGeneration}");
                                        return;
                                    }
                                    if (elevated is not null)
                                    {
                                        long inputEpoch = 0;
                                        if (elevated.Desktop is not null)
                                        {
                                            var binding = Volatile.Read(ref desktopBinding);
                                            if (binding is null || binding.DisplayGeneration != packet.DisplayGeneration) return;
                                            inputEpoch = binding.Epoch;
                                        }
                                        var device = (displays?.Active ?? displaySelection)?.Device;
                                        if (device != elevatedDisplay) nextElevatedDisplay = device;
                                        // Start the writer reservation while display and input admission
                                        // are ordered, then await the pipe after leaving both locks.
                                        forwarding = elevated.Send(packet.Input ?? throw new InvalidDataException("Administrator input requires rich input"),
                                            session.Token, inputEpoch, nextElevatedDisplay, canForwardInput);
                                    }
                                    else
                                    {
                                        bool accepted = packet.Input is { } rich ? inputDesktop!.TryInjectOrdinary(rich) :
                                            inputDesktop!.TryInjectOrdinaryLegacy(packet.Code,packet.Up,packet.X,packet.Y);
                                        if (accepted)
                                        {
                                            recordInputActivity?.Invoke();
                                            if (Interlocked.Exchange(ref firstInputApplied, 1) == 0)
                                                HostSessionLog.Write("input_first_applied");
                                        }
                                        bool blocked = !accepted;
                                        if (blocked != ordinaryInputBlocked)
                                        {
                                            ordinaryInputBlocked = blocked;
                                            HostSessionLog.Write(blocked
                                                ? "ordinary_input_temporarily_blocked " + WindowsInputPrivilege.ForegroundDiagnostic()
                                                : "ordinary_input_restored");
                                            if (shellSessionId is not null)
                                                ShellBridge.Emit(blocked ? "ordinary-input-blocked" : "ordinary-input-restored", sessionId: shellSessionId);
                                        }
                                    }
                                }
                                try{if(displays is null)Inject();else if(!displays.Switch.TryInput(packet.DisplayGeneration,Inject)&&Interlocked.Increment(ref ignoredDisplayInputs)==1)HostSessionLog.Write("display_input_ignored reason=stale-or-switching");}
                                catch(DisplayTopologyChangedException changed)when(displays?.TopologyEnabled==true){displays.Observe(changed.Displays,ReleaseDisplayInput);}
                                catch(DisplayMetadataUnavailableException)when(displays?.TopologyEnabled==true){displays.MetadataUnavailable(ReleaseDisplayInput);}
                            })) throw new AuthenticationException("Input authorization revoked");
                        if (forwarding is not null)
                        {
                            try
                            {
                                if (await forwarding)
                                {
                                    recordInputActivity?.Invoke();
                                    elevatedDisplay = nextElevatedDisplay ?? elevatedDisplay;
                                    if (!elevatedInputForwarded)
                                    {
                                        elevatedInputForwarded = true;
                                        HostSessionLog.Write("admin_input_first_forwarded");
                                    }
                                }
                            }
                            catch (Exception error) when (!session.IsCancellationRequested && error is IOException or ObjectDisposedException or OperationCanceledException)
                            {
                                failures.Record("admin-input", "input-forward", 0, error);
                                throw;
                            }
                        }
                        continue;
                    }
                    case MicrophoneControl.QueryStatus when microphoneUnavailable is not null:
                    {
                        if (!MicrophoneControl.IsStatusQuery(packet, lastMicrophoneRequest))
                            throw new InvalidDataException("Invalid microphone status query");
                        lastMicrophoneRequest = packet.Sequence;
                        await WriteControl(new(MicrophoneControl.Status, packet.Sequence, Text: GetMicrophoneUnavailable()));
                        continue;
                    }
                    case MicrophoneControl.Start or MicrophoneControl.Stop when
                        hello.MicrophoneFormat == MicrophoneProtocol.Format:
                    {
                        if (packet.Kind == MicrophoneControl.Stop && packet.Sequence != fixtureMicrophoneRequest &&
                            packet.Sequence > 0 && packet.Sequence <= lastMicrophoneRequest &&
                            packet == new Packet(MicrophoneControl.Stop, packet.Sequence))
                            continue;
                        if (!MicrophoneControl.IsRequest(packet, lastMicrophoneRequest,
                                packet.Kind == MicrophoneControl.Stop
                                    ? (microphoneAvailable ? fixtureMicrophoneRequest : lastMicrophoneRequest) : 0))
                            throw new InvalidDataException("Invalid microphone control event");
                        if (packet.Kind == MicrophoneControl.Start)
                        {
                            lastMicrophoneRequest = packet.Sequence;
                            if (!microphoneAvailable)
                                await WriteControl(new(MicrophoneControl.Status, packet.Sequence, Text: GetMicrophoneUnavailable()));
                            // Cancellation starts cleanup but does not release the
                            // attachment lease. Keep reading desktop controls while it drains.
                            else if (!fixtureMicrophoneWorker.IsCompleted)
                                await WriteControl(new(MicrophoneControl.Status, packet.Sequence, Text: "busy"));
                            else
                            {
                                await fixtureMicrophoneWorker;
                                fixtureMicrophoneLifetime?.Dispose();
                                fixtureMicrophoneLifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                                fixtureMicrophoneRequest = packet.Sequence;
                                fixtureMicrophoneWorker = RunMicrophone(packet.Sequence, fixtureMicrophoneLifetime.Token);
                            }
                        }
                        else fixtureMicrophoneLifetime?.Cancel();
                        continue;
                    }
                    case DisplayVideoChannel.RequestKind:
                        await RequestIndependentDisplay(packet);
                        continue;
                    case VideoPauseProtocol.Request:
                    {
                        if (!supportsVideoPause || !VideoPauseProtocol.ValidRequest(packet) ||
                            packet.Sequence <= lastVideoPauseRequest)
                            throw new InvalidDataException("Invalid video pause request");
                        lastVideoPauseRequest = packet.Sequence;
                        long revision = packet.Up ? -packet.Sequence : packet.Sequence;
                        if (packet.DisplayId is null)
                            Volatile.Write(ref videoPauseRevision, revision);
                        else if (packet.DisplayGeneration == displays?.Switch.Generation &&
                                 displayWorkers.TryGetValue(packet.DisplayId, out var displayWorker) && !displayWorker.IsCompleted)
                            independentVideoPause[packet.DisplayId] = revision;
                        await WriteControl(VideoPauseProtocol.Response(packet));
                        continue;
                    }
                }

                bool progressProbe = canRebind && packet == new Packet("ping-v2", packet.Sequence,
                    Text: TcpVideoRebindProtocol.Capability, QueryVideoQueue: true);
                if (!gate.AcceptControl(progressProbe ? packet with { Text = null } : packet))
                    throw new InvalidDataException("Unauthorized control event");
                switch (packet.Kind)
                {
                    case VideoSettingsProtocol.RequestKind:
                        video!.Request(packet);
                        break;
                    case "display-select-v2":
                        displays!.Request(packet.DisplayId!, packet.DisplayGeneration, ReleaseDisplayInput);
                        break;
                    case "display-configured-v2":
                        displays!.Switch.ConfirmConfiguration(packet.DisplayGeneration);
                        break;
                    case "display-ready-v2":
                    {
                        if (displays!.Switch.Confirm(packet.DisplayGeneration) && elevated?.Desktop is { } serviceDesktop &&
                            Volatile.Read(ref desktopBinding) is { } binding && binding.DisplayGeneration == packet.DisplayGeneration &&
                            binding.Epoch == serviceDesktop.Epoch)
                            serviceDesktop.TryConfirmDisplayed(binding.Epoch);
                        break;
                    }
                    case "keyframe-v2":
                        if (packet.Text == TcpVideoRebindProtocol.Capability)
                        {
                            if (!canRebind || replacement is not null ||
                                packet != new Packet("keyframe-v2", packet.Sequence, Text: TcpVideoRebindProtocol.Capability))
                                throw new InvalidDataException("Invalid video rebind request");
                            using var limit = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                            limit.CancelAfter(TimeSpan.FromSeconds(5));
                            var fresh = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(5));
                            using var slot = attachments?.Register("media-v2", fresh);
                            await WriteControl(new(TcpVideoRebindProtocol.Offer, packet.Sequence, Text: fresh.Value));
                            var incoming = await Attach(slot, 2048, limit.Token);
                            replacementOwner.Connection = incoming;
                            if (incoming.First != new Packet("media-v2", Text: fresh.Value) ||
                                !fresh.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                                throw new AuthenticationException("Invalid video rebind ticket");
                            if (incoming.Socket is { } socket) socket.SendBufferSize = 64 * 1024;
                            await Wire.Write(incoming.Stream, new Packet("media-approved-v2"), limit.Token);
                            Volatile.Write(ref replacement, new TcpTlsVideoChannel(incoming.Stream, displayVersion != 0, video is not null));
                            HostSessionLog.Write("video_rebind attached");
                        }
                        if (packet.Hevc && capabilities.Contains(MediaProtocol.Hevc))
                            Interlocked.Exchange(ref disableHevc, 1);
                        Interlocked.Exchange(ref forceIndependentRgb, 1);
                        Interlocked.Exchange(ref forceKeyFrame, 1);
                        break;
                    case "ping-v2":
                    {
                        var source = Volatile.Read(ref activeRecovered)?.Datagrams ??
                                     (quicBudget != 0 && Volatile.Read(ref fallbackRequested) == 0 ? datagrams : null);
                        var path = source?.ReadPathStatistics();
                        if (clipboardPullClient is not null && packet.QueryVideoQueue == true)
                        {
                            long limit = path is { RttMicroseconds: > 0 } live
                                ? clipboardBudget.Observe(live.RttMicroseconds / 1000d, queue.Dropped, clipboardPullClient.DownloadedBytes)
                                : clipboardBudget.Reset(20 * 1024 * 1024);
                            clipboardPullClient.SetLinkRateCeiling(limit);
                        }
                        var sendStats = path?.Send;
                        if (sendStats is not null)
                            sendStats = sendStats with
                            {
                                VideoQueueDepth = queue.Depth,
                                VideoQueueDrops = queue.Dropped,
                                RttMicroseconds = path is { RttMicroseconds: > 0 } measured ? measured.RttMicroseconds : null
                            };
                        var queueSample = packet.QueryVideoQueue == true ? new VideoQueueStatistics(queue.Depth, queue.Dropped,
                            (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref captureBackpressureTicks)).TotalMilliseconds) : null;
                        var fallbackReason = packet.QueryVideoQueue == true && sendStats is null ? Volatile.Read(ref hostFallbackReason) : null;
                        var audioQueue = packet.QueryVideoQueue == true && opusFormat is not null
                            ? Volatile.Read(ref activeAudio)?.ReadSendQueue() : null;
                        await WriteControl(new Packet("pong-v2", packet.Sequence,
                            Text: progressProbe
                                ? Interlocked.Read(ref lastVideoWritten).ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                            QuicSend: sendStats, VideoQueue: queueSample,
                            VideoFallbackReason: fallbackReason, AudioSendQueue: audioQueue));
                        break;
                    }
                }
            }
        }, session.Token);
        var pointerQueue = pointerSync ? new LatestQueue<PointerObservation>(8) : null;
        var pointerSender = pointerQueue is null ? Task.Delay(Timeout.Infinite, session.Token) : Task.Run(async () =>
        {
            try
            {
                var reader = new PointerObservationReader();
                while (true)
                {
                    var item = await pointerQueue.Read(session.Token);
                    var update = await reader.Read(item, session.Token);
                    if (update is null) continue;
                    var packet = PointerProtocol.Encode(update, displayVersion != 0);
                    await WriteControl(packet);
                    if (DiagnosticLogSetting.Host.Detailed)
                        HostSessionLog.WriteSample($"cursor_stage=send session_id={diagnosticSessionId} source={item.Source} queue_dropped={pointerQueue.Dropped} {CursorDiagnostics.Describe(packet.Pointer!)}");
                }
            }
            catch (ChannelClosedException) when (session.IsCancellationRequested) { }
        }, session.Token);
        var encoderStatusQueue = hello.RequestEncoderStatus ? new LatestQueue<Packet>(4) : null;
        var encoderStatusSender = encoderStatusQueue is null ? Task.Delay(Timeout.Infinite, session.Token) : Task.Run(async () =>
        {
            try
            {
                while (!session.IsCancellationRequested)
                    await WriteControl(await encoderStatusQueue.Read(session.Token));
            }
            catch (ChannelClosedException) when (session.IsCancellationRequested) { }
        }, session.Token);
        var chromaPacer = highChroma is null ? null : new ChromaCapturePacer();
        var producer = Task.Factory.StartNew(() => Produce(queue, backend, capabilities, () => Interlocked.Exchange(ref forceKeyFrame, 0) != 0,
            (stage, frames, error) => { if (!session.IsCancellationRequested) failures.Record("capture-encode", stage, frames, error); }, session.Token,displaySelection,displays,(state,topology)=>WriteControl(new(topology?"display-topology-v2":"display-state-v2",DisplayState:state)).GetAwaiter().GetResult(),ReleaseDisplayInput,audioTicket is not null,video,state=>WriteControl(state).GetAwaiter().GetResult(),
                ceiling => (Volatile.Read(ref activeRecovered)?.Adaptation ??
                    (Volatile.Read(ref fallbackRequested) == 0 ? adaptation : null))?.TargetWithCause(ceiling) ?? (ceiling, false),desktopPause,hello.PointerBrotli == true,elevated?.Desktop,
                (epoch,generation)=>Volatile.Write(ref desktopBinding,new(epoch,generation)),
                pointerQueue is null ? null : item => pointerQueue.Write(item), highChroma, requireBitrateTarget: videoPolicy.MaximumBitrate is not null,
                encoderPreference: hello.VideoProfile?.Encoder ?? VideoEncoderPreference.Auto, gopSeconds: hello.VideoProfile?.GopSeconds ?? 0,
                rateControl: hello.VideoProfile?.RateControl ?? VideoRateControlPreference.Auto, qualityQp: hello.VideoProfile?.QualityQp ?? 0,
                encoderPolicy: (videoPolicy.ForceSoftwareEncoder ? EncoderPolicyApplied.SoftwareOnly : EncoderPolicyApplied.None) |
                    (highChromaBlocked ? EncoderPolicyApplied.StandardChroma : EncoderPolicyApplied.None),
                reportEncoder: encoderStatusQueue is null ? null : packet => encoderStatusQueue.Write(packet),
                reportCaptureSize: hello.Capabilities?.Contains(VideoEncoderStatusProtocol.CaptureSizeCapability) == true,
                watchdog: producerWatch,
                reportProgress: (captured, encoded) =>
                {
                    Interlocked.Exchange(ref lastCaptured, captured);
                    Interlocked.Exchange(ref lastEncoded, encoded);
                },
                reportQueueWait: ticks => Interlocked.Add(ref captureBackpressureTicks, ticks), chromaPacer: chromaPacer, disableHevc: () => Volatile.Read(ref disableHevc) != 0, readPauseRevision: () => Volatile.Read(ref videoPauseRevision)),
            session.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var sender = Task.Run(async () =>
        {
            bool usingStandby = quicBudget == 0 && standbyVideo is not null && !directTcpStandby;
            bool usingRecoveredUdp = false;
            bool oversized = backend == "test-oversized-udp";
            Task<QueuedFrame>? pending = null;
            QueuedFrame? rgbReference = null;
            int rgbDeltaCount = 0;
            long lastChromaSequence = 0;
            long sentPauseRevision = 0;
            var metrics = new PipelineMetrics(); var pacing = Stopwatch.StartNew(); double last = 0; long stale = 0;
            try
            {
                while (true)
                {
                    pending ??= queue.Read(session.Token).AsTask();
                    var udp = usingRecoveredUdp && Volatile.Read(ref recoveryAborted) == 0 ? Volatile.Read(ref recoveryVideo)?.Video :
                        !usingStandby && Volatile.Read(ref fallbackRequested) == 0 ? videoChannel as DatagramVideoChannel : null;
                    if (udp is not null && !pending.IsCompleted)
                    {
                        try { await pending.WaitAsync(DatagramVideoChannel.HeartbeatInterval, session.Token); }
                        catch (TimeoutException)
                        {
                            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                            heartbeat.CancelAfter(DatagramVideoChannel.HeartbeatInterval);
                            try { await udp.SendHeartbeat(heartbeat.Token); }
                            catch (Exception error) when (standbyVideo is not null && !session.IsCancellationRequested &&
                                QuicDatagramAttachment.Recoverable(error))
                            {
                                if (usingRecoveredUdp) AbortRecoveredPath("udp-host-send-interrupted");
                                else RequestTcpFallback("udp-host-send-interrupted");
                            }
                            continue;
                        }
                    }
                    var queued = await pending;
                    pending = null;
                    double queueWait = Stopwatch.GetElapsedTime(queued.EnqueuedAt).TotalMilliseconds;
                    if (!oversized && queueWait > 250)
                    { stale++; Interlocked.Exchange(ref forceKeyFrame, 1); continue; }
                    long pauseRevision = Volatile.Read(ref videoPauseRevision);
                    if (desktopPause.IsPaused || pauseRevision < 0 || queued.PauseRevision != pauseRevision) continue;
                    var frame = queued.Frame;
                    if (sentPauseRevision != pauseRevision)
                    {
                        if (!frame.KeyFrame)
                        {
                            Interlocked.Exchange(ref forceKeyFrame, 1);
                            continue;
                        }
                        rgbReference = null;
                        rgbDeltaCount = 0;
                        lastChromaSequence = 0;
                    }
                    if (elevated?.Desktop is not null && frame.DisplayGeneration != displays!.Switch.Generation) continue;
                    if (chromaShortGop && frame.Codec == MediaCodec.H264444 && !frame.KeyFrame &&
                        (lastChromaSequence == 0 || frame.Sequence != lastChromaSequence + 1))
                    {
                        Interlocked.Exchange(ref forceKeyFrame, 1);
                        continue;
                    }
                    bool independentlyDecodable = MediaProtocol.CanStartPath(frame);
                    var candidate = Volatile.Read(ref recoveryVideo);
                    if (candidate is not null && Volatile.Read(ref recoveryAborted) != 0)
                    {
                        if (usingRecoveredUdp && !independentlyDecodable) { Interlocked.Exchange(ref forceKeyFrame, 1); continue; }
                        usingRecoveredUdp = false;
                        Volatile.Write(ref activeRecovered, null);
                        Volatile.Write(ref recoveryVideo, null);
                    }
                    else if (usingStandby && candidate is not null && Volatile.Read(ref recoveryAborted) == 0 && independentlyDecodable)
                        usingRecoveredUdp = true;
                    if (Volatile.Read(ref fallbackRequested) != 0 && !usingStandby)
                    {
                        if (!independentlyDecodable)
                        {
                            Interlocked.Exchange(ref forceKeyFrame, 1);
                            continue;
                        }
                        usingStandby = true;
                        RetireInitialVideoPath();
                    }
                    if (Volatile.Read(ref replacement) is { } freshVideo && !ReferenceEquals(videoChannel, freshVideo))
                    {
                        if (!independentlyDecodable)
                        {
                            Interlocked.Exchange(ref forceKeyFrame, 1);
                            continue;
                        }
                        rgbReference = null;
                        rgbDeltaCount = 0;
                        videoChannel = freshVideo;
                    }
                    var output = usingRecoveredUdp ? candidate!.Video : usingStandby ? standbyVideo! : videoChannel;
                    bool losslessTcp = (frame.Codec is MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles) && output is TcpTlsVideoChannel;
                    bool delta = false;
                    if (queued.Rgb is { } current)
                    {
                        long encodeStarted = Stopwatch.GetTimestamp();
                        byte[]? deltaBytes = null;
                        // Consume refresh requests at the sender, where dropping an unsent capture cannot erase them.
                        if (losslessTcp && ReferenceEquals(output, videoChannel) &&
                            Interlocked.Exchange(ref forceIndependentRgb, 0) == 0 && rgbDeltaCount < 30 &&
                            rgbReference is { Rgb: { } previous } reference &&
                            reference.Frame.Width == frame.Width && reference.Frame.Height == frame.Height &&
                            reference.Frame.DisplayGeneration == frame.DisplayGeneration &&
                            reference.Frame.VideoGeneration == frame.VideoGeneration)
                        {
                            deltaBytes = LosslessRgbDelta.TryEncode(current, previous, frame.Width, frame.Height, reference.Frame.Sequence);
                        }
                        var encoded = DeflateBgra.EncodeBest(current, frame.Width, frame.Height, deltaBytes);
                        delta = encoded.Codec == MediaCodec.DeflateBgraDelta;
                        frame = frame with
                        {
                            Data = encoded.Data, Codec = encoded.Codec, KeyFrame = !delta,
                            EncodeMicroseconds = frame.EncodeMicroseconds + (long)Stopwatch.GetElapsedTime(encodeStarted).TotalMicroseconds
                        };
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                        quicBudget != 0 && !usingStandby && !usingRecoveredUdp ? initialUdpLifetime.Token : session.Token);
                    if (!losslessTcp) deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    int frameBytes = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
                    var sendPacer = frame.Codec == MediaCodec.H264444 && output is TcpTlsVideoChannel ? chromaPacer : null;
                    var timer = Stopwatch.StartNew();
                    sendPacer?.BeginSend(frameBytes);
                    try
                    {
                        if (backend == "test-h264-444-backpressure")
                            await Task.Delay(100, session.Token);
                        if (pauseRevision != Volatile.Read(ref videoPauseRevision)) continue;
                        if (losslessTcp)
                        {
                            await ((TcpTlsVideoChannel)output).WriteLossless(frame, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), session.Token);
                            rgbReference = queued.Rgb is not null && ReferenceEquals(output, videoChannel) ? queued : null;
                            rgbDeltaCount = delta ? rgbDeltaCount + 1 : 0;
                            if (delta || timer.ElapsedMilliseconds >= 250)
                                HostSessionLog.WriteSample($"rgb_video_send sequence={frame.Sequence} bytes={frame.Data.Length} elapsed_ms={timer.ElapsedMilliseconds} codec={frame.Codec}");
                        }
                        else
                            await output.Write(frame, deadline.Token);
                        if (chromaShortGop) lastChromaSequence = frame.Codec == MediaCodec.H264444 ? frame.Sequence : 0;
                        sendPacer?.RecordSend(frameBytes, timer.ElapsedTicks);
                        if (usingRecoveredUdp && Volatile.Read(ref recoveryAborted) == 0)
                            Volatile.Write(ref activeRecovered, candidate);
                    }
                    catch (TimeoutException error) when (losslessTcp && !session.IsCancellationRequested)
                    {
                        HostSessionLog.Write($"rgb_video_send_timeout sequence={frame.Sequence} bytes={frame.Data.Length} elapsed_ms={timer.ElapsedMilliseconds} reason={error.Message}");
                        throw;
                    }
                    catch (Exception error) when (usingRecoveredUdp && !session.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
                    {
                        AbortRecoveredPath(error is DatagramFrameSizeException ? "udp-frame-too-large" : "udp-host-send-interrupted");
                        continue;
                    }
                    catch (Exception error) when (!usingStandby && standbyVideo is not null && !session.IsCancellationRequested &&
                        QuicDatagramAttachment.Recoverable(error))
                    {
                        RequestTcpFallback(directTcpStandby ? TcpVideoFallbackProtocol.Reason :
                            error is DatagramFrameSizeException ? "udp-frame-too-large" : "udp-host-send-interrupted");
                        if (error is not DatagramFrameSizeException || !independentlyDecodable)
                            continue;
                        // The length check runs before any UDP fragment is sent.
                        usingStandby = true;
                        if (frame.Codec is MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles && standbyVideo is TcpTlsVideoChannel standbyTcp)
                            await standbyTcp.WriteLossless(frame, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), session.Token);
                        else
                        {
                            using var tcpDeadline = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                            tcpDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                            await standbyVideo.Write(frame, tcpDeadline.Token);
                        }
                        RetireInitialVideoPath();
                    }
                    finally { sendPacer?.EndSend(); }
                    Interlocked.Exchange(ref lastSendMs, timer.ElapsedMilliseconds);
                    Interlocked.Exchange(ref lastVideoWritten, frame.Sequence);
                    sentPauseRevision = pauseRevision;
                    metrics.Add("queue_wait", queueWait);
                    metrics.Add("send", timer.Elapsed.TotalMilliseconds); metrics.Add("capture", frame.CaptureMicroseconds / 1000d); metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
                    double now = pacing.Elapsed.TotalMilliseconds; if (last > 0) metrics.Add("frame_interval", now - last); last = now;
                    Interlocked.Add(ref mediaSentBytes, frameBytes);
                    metrics.Frame(frameBytes);
                    if (firstFrameSent.TrySetResult() && expectedDisplayIdentity is not null &&
                        shellSessionId is { } virtualDisplaySession)
                        ShellBridge.Emit("virtual-display-frame-sent", sessionId: virtualDisplaySession);
                    if (usingStandby && !usingRecoveredUdp) firstStandbyFrameSent.TrySetResult();
                }
            }
            finally { Console.WriteLine("media " + metrics.Report(queue.Dropped + stale, queue.Depth)); }
        }, session.Token);
        var workers = new SessionWorkers(failures, session.Token);
        workers.Add("control-read", input);
        workers.Add("media-send", sender);
        workers.Add("capture-encode", producer);
        workers.Add("pointer-send", pointerSender);
        workers.Add("encoder-status-send", encoderStatusSender);
        workers.Add("clipboard-send", clipboardSender);
        var sessionClock=Stopwatch.StartNew();
        WindowsSessionSnapshot TransitionSnapshot()
        {
            var initial = new WindowsSessionSnapshot(1, 0, true, "Default", "Default", Locked: false, ConsoleSessionId: 1);
            if (sessionClock.Elapsed < TimeSpan.FromSeconds(2)) return initial;
            return backend switch
            {
                "test-session-locked" => initial with { Locked = true },
                "test-session-switched" => initial with { ConsoleSessionId = 2 },
                "test-session-desktop" => initial with { InputDesktop = null, InputDesktopOpenError = 5 },
                _ => initial with { ConnectionState = 4 }
            };
        }
        uint? loopbackSession = originalDesktop is { SessionId: { } initialSession } &&
            initialSession != originalDesktop.ConsoleSessionId &&
            WindowsSessionTable.ReadRdpPeer(initialSession) is { } initialPeer && WindowsSessionTable.IsLoopbackPeer(initialPeer)
                ? initialSession : null;
        bool ExternalRdpOwnsSession(WindowsSessionSnapshot snapshot) =>
            loopbackSession is { } sessionId && snapshot.SessionId == sessionId &&
            snapshot.SessionChangeFrom(originalDesktop!) is null && snapshot.ConnectionState == 0 &&
            WindowsSessionTable.ReadRdpPeer(sessionId) is { } peer && !WindowsSessionTable.IsLoopbackPeer(peer);
        WindowsSessionSnapshot ReadWithClientCheck()
        {
            var snapshot = WindowsSessionAccess.Read();
            if (ExternalRdpOwnsSession(snapshot))
                throw new WindowsSessionUnavailableException("session-taken-over");
            return snapshot;
        }
        Task sessionWatch=backend is "test-session-unavailable" or "test-session-locked" or "test-session-switched" or "test-session-desktop"            ? WindowsSessionAccess.Watch(session.Token, TransitionSnapshot):
            simulatedPause?WindowsSessionAccess.Watch(session.Token, TestDesktop, authorize:desktopPause.Check):
            synthetic?Task.Delay(Timeout.Infinite,session.Token):WindowsSessionAccess.Watch(session.Token, ReadWithClientCheck, authorize:
                elevated?.Desktop is null ? desktopPause.CheckOrAutoPause : CheckServiceDesktop);
        workers.Add("windows-session", sessionWatch);
        async Task WatchAdmin()
        {
            if (elevated is null) { await Task.Delay(Timeout.Infinite, session.Token); return; }
            await elevated.Completion.WaitAsync(session.Token);
            throw new IOException("Administrator input worker disconnected");
        }
        workers.Add("admin-input", WatchAdmin());
        workers.Add("tcp-media-fallback", WatchTcpFallback());
        workers.Add("producer-watch", WatchProducer());
        workers.Add("udp-network-quality", WatchNetworkQuality());
        workers.Add("udp-recovery", WatchQuicRecovery());
        workers.Add("local-desktop-transition", SimulateLocalElevation());
        if (lease is not null) admission!.MarkReady(lease);
        var (workerName, first) = await workers.FirstCompleted();
        var deadlineEnd = sessionDeadline?.EndReason;
        if (lease is not null) admission!.MarkStopping(lease);
        string worker = failures.First?.Worker ?? workerName;
        var failure = failures.First;
        bool inputWorkerFailed = failure?.Worker == "admin-input";
        string? desktopEnd = (failure?.Error as WindowsSessionUnavailableException)?.Reason;
        if (inputWorkerFailed && desktopEnd is null && originalDesktop is not null)
        {
            // The worker checks the same Windows session and can disconnect before the Host watcher ticks.
            var currentDesktop = WindowsSessionAccess.Read();
            desktopEnd = currentDesktop.SessionChangeFrom(originalDesktop) ?? currentDesktop.Denial;
        }
        if (desktopEnd == "session-not-active" && originalDesktop is not null)
        {
            var currentDesktop = WindowsSessionAccess.Read();
            if (currentDesktop.ConnectionState == 4 && currentDesktop.SessionChangeFrom(originalDesktop) is null)
                desktopEnd = "session-disconnected";
        }
        if (shellSession?.ExternalRdpTakeover == true ||
            loopbackSession is not null && ExternalRdpOwnsSession(WindowsSessionAccess.Read()))
            desktopEnd = "session-taken-over";
        HostSessionLog.Write($"session_end worker={worker} stage={failure?.Stage ?? "shutdown"} completed_frames={failure?.CompletedFrames ?? 0} state={first.Status} error_type={failure?.Error.GetType().Name ?? "none"} hresult=0x{failure?.Error.HResult ?? 0:X8} reason={failure?.Error.Message ?? "worker completed/cancelled"}");
        // Stop file I/O before closing the shared grants so transport loss can
        // suspend a resumable transfer instead of looking like a file denial.
        fileSession.Cancel();
        gate.Revoke();
        if (loopbackSession is not null &&
            (desktopEnd is "session-not-active" or "session-disconnected" ||
             desktopEnd is null && shellSession?.WindowsDisconnected == true))
        {
            // WTS can report the loopback disconnect before the replacement client appears.
            session.Cancel();
            var transition = Stopwatch.StartNew();
            do
            {
                if (shellSession?.ExternalRdpTakeover == true || ExternalRdpOwnsSession(WindowsSessionAccess.Read()))
                {
                    desktopEnd = "session-taken-over";
                    break;
                }
                await Task.Delay(100);
            } while (transition.Elapsed < TimeSpan.FromMilliseconds(1500));
        }
        Exception? inputReleaseError = null;
        if (elevated is not null)
        {
            try { await elevated.End(CancellationToken.None); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                inputReleaseError = error;
                HostSessionLog.Write($"admin_input_release_unconfirmed error_type={error.GetType().Name}");
            }
            finally { await elevated.DisposeAsync(); }
        }
        if (inputWorkerFailed && desktopEnd is null && shellSessionId is not null)
            ShellBridge.Emit("admin-worker-lost", sessionId: shellSessionId);
        if (stop.IsCancellationRequested || desktopEnd is not null || inputWorkerFailed)
        {
            // Bounded terminal notice distinguishes local stop from network loss.
            using var terminal = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await controlWrite.WaitAsync(terminal.Token);
                try
                {
                    var reason = lease?.Replacement.IsCancellationRequested == true ? SessionEndReason.ReplacedByViewer :
                        shellSession?.WindowsDisconnected == true && desktopEnd is (null or "session-not-active" or "session-disconnected" or "session-locked")
                            ? SessionEndReason.WindowsSessionDisconnected : desktopEnd switch
                    {
                        "session-locked" => SessionEndReason.WindowsLocked,
                        "session-disconnected" => SessionEndReason.WindowsSessionDisconnected,
                        "session-taken-over" => SessionEndReason.ExternalRdpTookOver,
                        "physical-console-session-changed" => SessionEndReason.WindowsSessionChanged,
                        "input-desktop-unavailable" or "input-desktop-unsupported" or "thread-desktop-unsupported" or
                            "expected-desktop-transition-expired" => SessionEndReason.WindowsDesktopUnavailable,
                        null => inputWorkerFailed ? SessionEndReason.InputWorkerUnavailable : deadlineEnd,
                        _ => SessionEndReason.WindowsSessionUnavailable
                    };
                    var endPacket = new Packet("session-ended-v2", Text: "host-ended", EndReason: reason);
                    bool sentOnStandby = false;
                    if (reason == SessionEndReason.ReplacedByViewer && controlFallback is not null)
                    {
                        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(terminal.Token);
                        handoff.CancelAfter(TimeSpan.FromMilliseconds(500));
                        try { sentOnStandby = await controlFallback.TryEndOnStandby(endPacket, handoff.Token); }
                        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            HostSessionLog.Write($"session_end_standby_failed error_type={error.GetType().Name}");
                        }
                    }
                    if (!sentOnStandby) await WriteControlPacket(endPacket, terminal.Token);
                    if (reason == SessionEndReason.ReplacedByViewer)
                        HostSessionLog.Write($"viewer_session_ended reason={reason} standby={sentOnStandby}");
                    if (reason is SessionEndReason.ExternalRdpTookOver or SessionEndReason.MaximumDuration or SessionEndReason.InputIdleTimeout)
                        HostSessionLog.Write($"viewer_session_ended reason={reason}");
                }
                finally { controlWrite.Release(); }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        session.Cancel(); quicControl?.Dispose(); controlSocket.Close(); mediaConnection?.Dispose(); dataConnection?.Dispose();
        clipboardConnection?.Dispose(); audioConnection?.Dispose(); richClipboard?.Stop(); pointerQueue?.Complete(); encoderStatusQueue?.Complete(); queue.Complete();
        try
        {
            if (desktopEnd is not null && failure?.Error is not WindowsSessionUnavailableException)
                throw new WindowsSessionUnavailableException(desktopEnd);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.Error).Throw();
            await first;
        }
        finally
        {
            await workers.Join();
            await Task.WhenAll(displayWorkers.Values);
            await fixtureDisplayRouting;
            try { await fileWorker; } catch (Exception error) { HostSessionLog.Write($"file_worker_shutdown error_type={error.GetType().Name} hresult=0x{error.HResult:X8}"); }
            await audioWorker;
            try { await Task.WhenAll(fixtureMicrophoneWorker, fixtureMicrophoneRouting); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { fixtureMicrophoneLifetime?.Dispose(); }
            HostSessionLog.Write($"channel_traffic control_rx={controlTraffic.ReadBytes} control_tx={controlTraffic.WrittenBytes} video_tx={Interlocked.Read(ref mediaSentBytes)} file_rx={dataTraffic?.ReadBytes ?? 0} file_tx={dataTraffic?.WrittenBytes ?? 0} clipboard_rx={clipboardTraffic?.ReadBytes ?? 0} clipboard_tx={clipboardTraffic?.WrittenBytes ?? 0} audio_tx={audioTraffic?.WrittenBytes ?? 0} microphone_rx={Interlocked.Read(ref microphoneReceivedBytes)}");
            if(fileResumes is not null&&(stop.IsCancellationRequested||inputWorkerFailed||failure?.Error is WindowsSessionUnavailableException))await fileResumes.Clear();
            gate.Revoke();
            try
            {
                int heldBeforeRelease = synthetic ? inputDesktop?.HeldCount ?? 0 : 0;
                inputDesktop?.ReleaseAll();
                if (synthetic && heldBeforeRelease != 0)
                    HostSessionLog.Write($"test_input_cleanup before={heldBeforeRelease} after={inputDesktop!.HeldCount}");
            }
            catch (IOException error)
            {
                inputReleaseError ??= error;
                HostSessionLog.Write($"input_cleanup_deferred error_type={error.GetType().Name}");
            }
            try
            {
                var resources = GraphicsDiagnostics.Resources();
                HostSessionLog.Write($"session_cleanup native_live_resources={(resources.Empty ? 0 : 1)} input_release_attempted=True");
            }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            { HostSessionLog.Write($"session_cleanup native_live_resources=unavailable error_type={error.GetType().Name} input_release_attempted=True"); }
            if (lease?.Replacement.IsCancellationRequested == true && inputReleaseError is not null)
                throw new SessionInputCleanupException(inputReleaseError);
        }
    }

    private sealed class TestDesktopPauseClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Expire() => Interlocked.Exchange(ref _ticks, TimeSpan.FromSeconds(61).Ticks);
    }

    private static string? SanitizeEncoderName(string? name)
    {
        if (name is null) return null;
        string safe = new string(name.Where(c => !char.IsControl(c)).Take(VideoEncoderStatusProtocol.NameLimit).ToArray()).Trim();
        return safe.Length == 0 ? "H.264 MFT" : safe;
    }

    private sealed class ReplacementOwner : IDisposable
    {
        public IncomingConnection? Connection { get; set; }
        public void Dispose() => Connection?.Dispose();
    }

    // Keep this large orchestration loop on the quick JIT path.
    // Optimizing it on entry or at a loop backedge can block video for seconds.
    // The capture and codec calls remain independently optimized.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static void Produce(LatestQueue<QueuedFrame> queue, string backend, string[] capabilities, Func<bool> requestedKeyFrame, Action<string, long, Exception> failed, CancellationToken ct,WindowsDisplaySelection? displaySelection,HostDisplaySession? displays,Action<DisplaySessionInfo,bool> displayChanged,Action releaseInput,bool commonClock=false,HostVideoSettings? video=null,Action<Packet>? videoChanged=null,Func<int,(int Bitrate, bool QueueOnly)>? bitrateTarget=null,DesktopElevationPause? desktopPause=null, bool compressPointer=false, ServiceDesktopConnection? serviceDesktop=null,Action<long,long>? desktopChanged=null, Action<PointerObservation>? pointerUpdated=null, H264444Codec? highChroma=null, bool requireBitrateTarget=false, VideoEncoderPreference encoderPreference=VideoEncoderPreference.Auto, int gopSeconds=0, VideoRateControlPreference rateControl=VideoRateControlPreference.Auto, int qualityQp=0, EncoderPolicyApplied encoderPolicy=EncoderPolicyApplied.None, Action<Packet>? reportEncoder=null, Action<long>? reportQueueWait=null, ChromaCapturePacer? chromaPacer=null, bool reportCaptureSize=false, Func<long>? readPauseRevision=null, Func<bool>? disableHevc=null, Action<long,long>? reportProgress=null, ProducerWatchdog? watchdog=null)
    {
        long desktopEpoch = serviceDesktop?.Epoch ?? 0;
        int configuredBitrate = 0, rejectedBitrate = 0, bitrateStatus = 0;
        var rebuildPolicy = new BitrateRebuildPolicy();
        long lastBitrateRebuild = 0, bitrateSampleStarted = 0, bitrateSampleBytes = 0;
        int bitrateSampleFrames = 0, bitrateSampleKeyFrames = 0, sampledBitrate = 0;
        long bitrateSampleKeyBytes = 0;
        int bitrateSampleViewerRequests = 0, bitrateSampleQueueForces = 0;
        bool awaitBitrateKeyFrame = false;
        bool measureEncodedBitrate = DiagnosticLogSetting.Host.Detailed;
        void ReportRateControl(H264Encoder? current, int target)
        {
            if (measureEncodedBitrate && current?.ReadRateControl() is { } control)
                HostSessionLog.WriteSample($"encoder_rate_control encoder={current.Name} target={target} mode={control.Mode} mean={control.MeanBitrate} media={control.MediaBitrate} mode_status=0x{control.ModeStatus:X8} bitrate_status=0x{control.BitrateStatus:X8}");
        }
        bool synthetic = backend.StartsWith("test-", StringComparison.Ordinal);
        bool pointerSync = pointerUpdated is not null;
        int syntheticPointerStep = 0;
        long nextSyntheticPointerMs = 0;
        long pointerEpoch = 0;
        long CurrentDisplayGeneration() => displays?.Version is > 0 ? displays.Switch.Generation : 0;
        void ResetPointer() => pointerUpdated?.Invoke(new(null, CurrentDisplayGeneration(), ++pointerEpoch, "reset"));
        ICaptureBackend? capture = null; H264Encoder? encoder = null;
        bool measureChromaCpu = backend == "test-h264-444-backpressure";
        string? qualityFallbackFixture = backend == "test-quality-budget"
            ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_CBR_INIT_FAILURE") : null;
        bool simulateQualityFallbackFailure = qualityFallbackFixture is "1" or "oversized";
        using var highChromaEncoder = highChroma?.CreateEncoder(measureChromaCpu, capabilities.Contains(MediaProtocol.H264444SixThreads),
            shortGop: capabilities.Contains(MediaProtocol.H264444ShortGop));
        var clock = Stopwatch.StartNew(); long sequence = 0, previousDrops = 0; int encoderSourceWidth = 0, encoderSourceHeight = 0;
        var recovery = new PipelineRecovery();
        bool injectedCaptureLoss = false,injectedTopologyRace=false;
        MediaCodec codec = backend is not ("test-deflate" or "test-oversized-udp" or "test-microphone") && capabilities.Contains("h264") ? MediaCodec.H264 : MediaCodec.DeflateBgra;
        MediaCodec preferredCodec = codec;
        bool tryHevc = codec == MediaCodec.H264 && capabilities.Contains(MediaProtocol.Hevc);
        bool losslessTiles = capabilities.Contains(LosslessRgbTiles.Capability);
        bool losslessDelta = capabilities.Contains(LosslessRgbDelta.Capability);
        var encodeMetrics = new PipelineMetrics(); long uploaded = 0; uint accepted = 0; int gpuSamples = 0;
        long dxgiFrames = 0, dxgiEmpty = 0, dxgiFull = 0, dxgiMove = 0, dxgiRepeatedTime = 0;
        int idlePolls = 0;
        long captureCount = 0;
        long dxgiDesktopChanges = 0, dxgiPointerOnly = 0, dxgiUnknownChanges = 0, dxgiIdlePolls = 0;
        long dxgiPointerBytes = 0, dxgiWirePointerBytes = 0;
        ulong dxgiCopiedPixels = 0, dxgiFullEquivalentPixels = 0;
        long dxgiRegionCopies = 0, dxgiFullCopies = 0;
        var pointerEncoder = compressPointer ? new CaptureMetadataCodec.PointerEncoder() : null;
        long lastDxgiTimestamp = long.MinValue;
        long nextTopologyProbe = 0;
        long nextQueueKeyFrame = 0;
        bool queueKeyFramePending = false;
        string stage = "capture-init";
        Exception? producerFailure = null;
        bool forceSoftware = false, forceNextKeyFrame = false, inServiceSecure = false;
        var activeVideo=video?.Current ?? VideoSettingsProtocol.Default;var pacer=new VideoFramePacer();int videoKeyAttempts=0;
        using var frameWait = new VideoFrameWait(ct);
        bool bitrateOnlySettingsChange = false;
        var softwareEncodeRate = new SoftwareEncodeRate();
        long videoSettingsApplyStarted = 0;
        double videoSettingsEncoderInitMs = 0;
        int pendingStaticSettleFrames = 0;
        CapturedFrame? staticFrame=null;
        byte[]? readbackBuffer = null;
        DxgiCaptureBackend? colorSource = null;
        VideoEncoderStatus? lastEncoderStatus = null;
        H264Encoder? reportedEncoder = null;
        string? reportedEncoderName = null;
        int? reportedGopFrames = null;
        EncoderRateMode reportedRateMode = EncoderRateMode.Unknown;
        EncoderRateMode requestedRateMode = rateControl switch
        {
            VideoRateControlPreference.ConstrainedVariableBitrate => EncoderRateMode.ConstrainedVariableBitrate,
            VideoRateControlPreference.ConstantQuality => EncoderRateMode.ConstantQuality,
            _ => EncoderRateMode.ConstantBitrate
        };
        int? reportedQualityQp = null;
        var activeRateControl = rateControl;
        var qualityBudget = rateControl == VideoRateControlPreference.ConstantQuality ? new QualityVideoBudget() : null;
        H264Encoder? budgetEncoder = null;
        bool enforceQualityBudget = false, qualityBudgetExceeded = false, qualitySwitchPending = false;
        int qualitySwitchAttempts = 0;
        var encoderFallback = EncoderFallbackReason.None;
        var unreportedRuntimeFallback = EncoderFallbackReason.None;
        watchdog?.BindProducer();
        long capturePauseRevision = 0;
        bool policyRequiresSoftware = encoderPolicy.HasFlag(EncoderPolicyApplied.SoftwareOnly);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                watchdog?.Enter("iteration");
                if (desktopPause?.IsPaused == true)
                {
                    capture?.Dispose(); capture = null;
                    encoder?.Dispose(); encoder = null;
                    forceNextKeyFrame = true;
                    ResetPointer();
                    watchdog?.Enter("desktop-pause");
                    desktopPause.CaptureParked();
                    ct.WaitHandle.WaitOne(25);
                    continue;
                }
                long pauseRevision = readPauseRevision?.Invoke() ?? 0;
                if (pauseRevision < 0)
                {
                    watchdog?.Enter("video-pause");
                    ct.WaitHandle.WaitOne(10);
                    continue;
                }
                if (pauseRevision != capturePauseRevision)
                {
                    capturePauseRevision = pauseRevision;
                    forceNextKeyFrame = true;
                }
                ServiceDesktopFrame? serviceFrame = null;
                bool pacedServiceSecure = false;
                try
                {
                    if (watchdog?.TakeReopen() == true)
                    {
                        watchdog.Enter("reopen");
                        var staleEncoder = encoder; encoder = null;
                        var staleCapture = capture; capture = null;
                        try { staleEncoder?.Dispose(); }
                        finally { staleCapture?.Dispose(); }
                        pointerEpoch++;
                        pendingStaticSettleFrames = 0;
                        forceNextKeyFrame = true;
                        HostSessionLog.Write($"producer_reopen sequence={sequence}");
                    }
                    double serviceCaptureMs = 0;
                    if (serviceDesktop is not null)
                    {
                        if (displaySelection is null)
                        {
                            watchdog?.Enter("service-topology");
                            var observed = displays!.CurrentTopology(); displays.Observe(observed, releaseInput);
                            if (displays.NeedsRefresh)
                            {
                                pointerEpoch++;
                                var refreshed = displays.TryRefresh(observed);
                                if (refreshed is null) { ct.WaitHandle.WaitOne(250); continue; }
                                displaySelection = displays.Active;
                                displayChanged(refreshed, true);
                                if (refreshed.Unavailable) ResetPointer();
                            }
                            if (displaySelection is null) { ct.WaitHandle.WaitOne(250); continue; }
                        }
                        if (inServiceSecure && displays?.Switch.Unavailable != true && (displays is null || displays.Switch.Configured))
                        {
                            int preBitrate = bitrateTarget?.Invoke(activeVideo.Bitrate).Bitrate ?? activeVideo.Bitrate;
                            int preFps = Math.Min(QuicBitrateController.FramesPerSecond(activeVideo.FramesPerSecond, preBitrate), 30);
                            if (frameWait.WaitForCancellation(pacer.Delay(preFps))) break;
                            pacer.Started();
                            pacedServiceSecure = true;
                        }
                        long requestStart = Stopwatch.GetTimestamp();
                        watchdog?.Enter("service-capture");
                        serviceFrame = serviceDesktop.Capture(displaySelection!.Device, ct).GetAwaiter().GetResult();
                        serviceCaptureMs = Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
                        if (serviceFrame.Epoch != desktopEpoch)
                        {
                            inServiceSecure = false;
                            // Reuse the negotiated display-generation barrier: old input is
                            // rejected until the Viewer actually presents the new desktop.
                            encoder?.Dispose(); encoder = null; capture?.Dispose(); capture = null;
                            forceNextKeyFrame = true; codec = preferredCodec;
                            pointerEpoch++;
                            displays!.Invalidate(releaseInput);
                            var renewed = displays.TryRefresh(displays.Switch.Snapshot.Displays);
                            if (renewed is null) { ct.WaitHandle.WaitOne(250); continue; }
                            displaySelection = displays.Active;
                            desktopEpoch = serviceFrame.Epoch;
                            desktopChanged!(desktopEpoch, renewed.Generation);
                            displayChanged(renewed, true);
                            if (serviceFrame.Kind != ServiceDesktopKind.Secure)
                                ResetPointer();
                            HostSessionLog.Write($"service_desktop_transition epoch={desktopEpoch} display_generation={renewed.Generation} kind={serviceFrame.Kind}");
                            continue;
                        }
                        if (displays!.Switch.Ready) serviceDesktop.TryConfirmDisplayed(desktopEpoch);
                        if (serviceFrame.Kind == ServiceDesktopKind.Transition) { inServiceSecure = false; ct.WaitHandle.WaitOne(25); continue; }
                    }
                    bool serviceSecure = serviceFrame?.Kind == ServiceDesktopKind.Secure;
                    inServiceSecure = serviceSecure;
                    if (backend == "test-idle" && sequence >= 1) { ct.WaitHandle.WaitOne(); break; }
                    if (displays?.TopologyEnabled == true && !serviceSecure &&
                        (displays.NeedsRefresh || clock.ElapsedMilliseconds >= nextTopologyProbe))
                    {
                        nextTopologyProbe = clock.ElapsedMilliseconds + 250;
                        stage="display-topology-probe";
                        watchdog?.Enter("topology-enumerate");
                        var observed=displays.CurrentTopology();
                        watchdog?.Enter("topology-observe");
                        displays.Observe(observed,releaseInput);
                        if(displays.NeedsRefresh)
                        {
                            stage="display-topology";watchdog?.Enter(stage);encoder?.Dispose();encoder=null;capture?.Dispose();capture=null;
                            pointerEpoch++;
                            var refreshed = displays.TryRefresh(observed);
                            if (refreshed is null) { ct.WaitHandle.WaitOne(250); continue; }
                            displaySelection = displays.Active; forceNextKeyFrame = true;
                            displayChanged(refreshed,true);
                            if (refreshed.Unavailable) ResetPointer();
                            HostSessionLog.Write($"display_topology generation={refreshed.Generation} unavailable={refreshed.Unavailable} allowed={refreshed.Allowed.Length}");
                        }
                    }
                    if(displays?.Switch.Pending is{} requestedDisplay)
                    {
                        stage="display-switch";watchdog?.Enter(stage);encoder?.Dispose();encoder=null;capture?.Dispose();capture=null;
                        pointerEpoch++;
                        var changed=displays.Commit(requestedDisplay);if(changed is null)continue;displaySelection=displays.Active;forceNextKeyFrame=true;
                        displayChanged(changed,false);
                        ResetPointer();
                        HostSessionLog.Write($"display_switch generation={changed.Generation} selected={changed.Selected}");
                        if (serviceDesktop is not null)
                        {
                            if (serviceFrame?.Pixels is { Length: > 0 } oldPixels) System.Security.Cryptography.CryptographicOperations.ZeroMemory(oldPixels);
                            watchdog?.Enter("service-capture");
                            serviceFrame = serviceDesktop.Capture(displaySelection!.Device, ct).GetAwaiter().GetResult();
                            serviceSecure = serviceFrame.Kind == ServiceDesktopKind.Secure;
                        }
                    }
                    watchdog?.Enter("display-state");
                    if(displays?.Switch.Unavailable==true){ResetPointer();ct.WaitHandle.WaitOne(250);continue;}
                    if(displays is not null&&!displays.Switch.Configured){ct.WaitHandle.WaitOne(50);continue;}
                    // This producer is the sole display committer. Bind the cursor and
                    // encoded frame to the same generation before entering capture.
                    watchdog?.Enter("display-generation");
                    long frameGeneration = displays?.Switch.Generation ?? 0;
                    watchdog?.Enter("video-settings");
                    if(video?.Pending is{} desired&&desired!=activeVideo)
                    {
                        stage = "video-settings-apply";
                        videoSettingsApplyStarted = Stopwatch.GetTimestamp();
                        videoSettingsEncoderInitMs = 0;
                        bool rebuildEncoder = encoder is not null &&
                            (desired.FramesPerSecond != activeVideo.FramesPerSecond ||
                             VideoSettingsProtocol.EncodedSize(encoderSourceWidth, encoderSourceHeight, desired.MaximumHeight) !=
                             VideoSettingsProtocol.EncodedSize(encoderSourceWidth, encoderSourceHeight, activeVideo.MaximumHeight));
                        bitrateOnlySettingsChange = encoder is not null && !rebuildEncoder && desired.Bitrate != activeVideo.Bitrate;
                        if (rebuildEncoder) { encoder?.Dispose(); encoder = null; softwareEncodeRate.Reset(); }
                        activeVideo = desired; forceNextKeyFrame = true; videoKeyAttempts = 0;
                    }
                    var (desiredBitrate, queueOnly) = bitrateTarget?.Invoke(activeVideo.Bitrate) ?? (activeVideo.Bitrate, false);
                    int effectiveFps = activeVideo.FramesPerSecond;
                    // 4:4:4 CRF and RGB lossless do not encode to the H.264 bitrate target.
                    if (MediaProtocol.IsStandardVideo(codec) && (highChroma is null || serviceSecure))
                        effectiveFps = QuicBitrateController.FramesPerSecond(effectiveFps, desiredBitrate);
                    bool bitratePacingLimited = effectiveFps < activeVideo.FramesPerSecond;
                    bool softwarePacingLimited = encoder is { Hardware: false } && !serviceSecure && softwareEncodeRate.Limit < effectiveFps;
                    if (softwarePacingLimited) effectiveFps = softwareEncodeRate.Limit;
                    if (serviceSecure) effectiveFps = Math.Min(effectiveFps, 30);
                    if (!pacedServiceSecure)
                    {
                        watchdog?.Enter("frame-pacing");
                        var delay = pacer.Delay(effectiveFps);
                        if (delay > TimeSpan.Zero && frameWait.WaitForCancellation(delay)) break;
                    }
                    // RGB and 4:4:4 can skip unsent captures. Keep at most one pending
                    // frame behind the sender to limit capture and encode work on a slow link.
                    int queueLimit = highChroma is null && MediaProtocol.IsStandardVideo(codec)
                        ? QuicSendStatistics.HostVideoQueueCapacity : 1;
                    if (!serviceSecure && queue.Depth >= queueLimit)
                    {
                        // Capture has not started, so the full queue does not increment the drop count.
                        long waitStarted = Stopwatch.GetTimestamp();
                        watchdog?.Enter("queue-space");
                        queue.WaitForSpace(queueLimit, 16);
                        reportQueueWait?.Invoke(Stopwatch.GetTimestamp() - waitStarted);
                        if (ct.IsCancellationRequested) break;
                        continue;
                    }
                    if (highChroma is not null && !serviceSecure && !forceNextKeyFrame && video?.Pending is null &&
                        chromaPacer?.Delay() is { Ticks: > 0 } chromaDelay)
                    {
                        if (frameWait.WaitForCancellation(chromaDelay)) break;
                        continue;
                    }

                    stage="capture-init";
                    if(backend=="test-topology-init-race"&&sequence>=4&&!injectedTopologyRace&&displays?.Switch.Ready==true){injectedTopologyRace=true;throw new ExternalException("Injected output disappeared during initialization",unchecked((int)0x887A0002));}
                    watchdog?.Enter("capture-init");
                    stage = "capture-init"; capture ??= synthetic || serviceSecure ? null : CreateCapture(backend,displaySelection);
                    watchdog?.Enter("frame-rate-hint");
                    if (capture is DxgiCaptureBackend captureWithRate) captureWithRate.SetFrameRateHint(activeVideo.FramesPerSecond);
                    stage = "capture-frame";
                    watchdog?.Enter(stage);
                    if ((backend == "test-capture-recovery" && sequence >= 4 && !injectedCaptureLoss) || (backend == "test-capture-exhausted" && sequence >= 4))
                    {
                        injectedCaptureLoss = true;
                        throw new ExternalException($"Injected capture access loss attempt {recovery.Attempts + 1}", unchecked((int)0x887A0026));
                    }
                    long captureStarted = Stopwatch.GetTimestamp();
                    int testWidth = backend == "test-resolution" && sequence >= 30 ? 1920 : 1280; int testHeight = backend == "test-resolution" && sequence >= 30 ? 1080 : 720;
                    bool oversizedTest = backend == "test-oversized-udp" && sequence == 0;
                    if(displays is not null&&synthetic){var bounds=displays.Bounds;testWidth=bounds.Width;testHeight=bounds.Height;}
                    if (oversizedTest) { testWidth = 2560; testHeight = 1440; }
                    watchdog?.Enter("refresh-check");
                    bool forceRequested = requestedKeyFrame();
                    forceNextKeyFrame |= forceRequested;
                    long currentDrops = queue.Dropped;
                    if (currentDrops != previousDrops && MediaProtocol.IsStandardVideo(codec)) queueKeyFramePending = true;
                    previousDrops = currentDrops;
                    bool forceForQueueDrop = queueKeyFramePending && clock.ElapsedMilliseconds >= nextQueueKeyFrame;
                    bool refresh = forceRequested || forceNextKeyFrame || forceForQueueDrop || video?.Pending is not null;
                    // Recheck session control promptly when the native capture is waiting on an idle desktop.
                    // Static refinement must not hold the producer for 100 ms during a path change.
                    int captureWaitMilliseconds = capture is not DxgiCaptureBackend ? 100
                        : pendingStaticSettleFrames > 0 ? Math.Clamp(1000 / effectiveFps, 8, 50)
                        : refresh || idlePolls < 8 ? 16 : idlePolls < 24 ? 32 : 50;
                    bool isStaticSettle = false;
                    if (backend == "test-pointer-sync" && clock.ElapsedMilliseconds >= nextSyntheticPointerMs && syntheticPointerStep < SyntheticPointerStepCount && (sequence > 0 || syntheticPointerStep == 0))
                    {
                        syntheticPointerStep++;
                        nextSyntheticPointerMs = clock.ElapsedMilliseconds + 35;
                        var syntheticPointer = SyntheticPointerMetadata(syntheticPointerStep);
                        pointerUpdated?.Invoke(new(syntheticPointer, frameGeneration, pointerEpoch, "synthetic", syntheticPointerStep != 9));
                    }
                    watchdog?.Enter("capture-frame");
                    var frame = serviceSecure ? new CapturedFrame(serviceFrame!.Width,serviceFrame.Height,serviceFrame.Pixels,
                        new(Stopwatch.GetTimestamp(),1,[],[],serviceFrame.PointerX-displaySelection!.Bounds.X,serviceFrame.PointerY-displaySelection.Bounds.Y,false,CaptureMetadata.HostManagedPointer,0,0,0,0,0,[])) : synthetic ? backend is ("test-video-settings-static" or "test-desktop-pause" or "test-pointer-sync")&&sequence>0?(refresh?staticFrame:null):new CapturedFrame(testWidth, testHeight, CodecVerification.Pattern(testWidth, testHeight, (int)(sequence % 200)), backend == "test-pointer-sync" ? SyntheticPointerMetadata(1) : new(Stopwatch.GetTimestamp(), 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []))
                        : CaptureFrameRefresh.Read(capture!, refresh, captureWaitMilliseconds);
                    watchdog?.Enter("capture-metadata");
                    idlePolls = frame is null && !refresh ? Math.Min(24, idlePolls + 1) : 0;
                    if (frame is null && !synthetic && !serviceSecure && !refresh && pendingStaticSettleFrames > 0 && MediaProtocol.IsStandardVideo(codec) && encoder is not null && capture?.CachedFrame() is { } settleFrame)
                    {
                        frame = settleFrame;
                        pendingStaticSettleFrames--;
                        isStaticSettle = true;
                    }
                    if ((oversizedTest || qualityFallbackFixture == "oversized" && qualitySwitchPending ||
                        backend == "test-quality-budget" && activeRateControl == VideoRateControlPreference.ConstantQuality &&
                        desiredBitrate == VideoSettingsProtocol.MinimumBitrate) &&
                        frame?.Bgra is { } pixels)
                        new Random(1).NextBytes(pixels);
                    if(backend is ("test-video-settings-static" or "test-desktop-pause" or "test-pointer-sync")&&frame is not null)staticFrame=frame;
                    double captureMs = serviceSecure ? serviceCaptureMs : Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
                    watchdog?.Enter("capture-backend-kind");
                    var wgc = pointerSync && !serviceSecure &&
                        capture is DxgiCaptureBackend { UsesWindowsGraphicsCapture: true } hdr ? hdr : null;
                    if (wgc is not null)
                    {
                        watchdog?.Enter("wgc-pointer");
                        pointerUpdated?.Invoke(new(wgc.SampleWgcPointer(), frameGeneration, pointerEpoch, "wgc-win32"));
                    }
                    if (frame is null)
                    {
                        if (capture is DxgiCaptureBackend) dxgiIdlePolls++;
                        // The static synthetic source has no blocking capture call.
                        if (synthetic || capture is GdiCaptureBackend) ct.WaitHandle.WaitOne(10);
                        continue;
                    }
                    if (!isStaticSettle) reportProgress?.Invoke(++captureCount, sequence);
                    if (pointerSync && !synthetic && !isStaticSettle && wgc is null)
                    {
                        watchdog?.Enter("pointer-enqueue");
                        pointerUpdated!(new(frame.Metadata, frameGeneration, pointerEpoch,
                            capture is DxgiCaptureBackend ? "dxgi" : "gdi"));
                    }
                    watchdog?.Enter("classify-damage");
                    bool hasDesktopChange = !synthetic && !serviceSecure && !isStaticSettle && capture is not null;
                    if (capture is DxgiCaptureBackend && !isStaticSettle)
                    {
                        var metadata = frame.Metadata;
                        dxgiFrames++;
                        var changeKind = metadata.Classify(lastDxgiTimestamp == long.MinValue ? 0 : lastDxgiTimestamp);
                        hasDesktopChange = changeKind == CaptureChangeKind.DesktopChanged;
                        switch (changeKind)
                        {
                            case CaptureChangeKind.DesktopChanged: dxgiDesktopChanges++; break;
                            case CaptureChangeKind.PointerOnly: dxgiPointerOnly++; break;
                            default: dxgiUnknownChanges++; break;
                        }
                        if (frame.CopyPixels > 0)
                        {
                            ulong full = (ulong)frame.Width * (ulong)frame.Height;
                            dxgiCopiedPixels += frame.CopyPixels;
                            dxgiFullEquivalentPixels += full;
                            if (frame.CopyPixels < full) dxgiRegionCopies++;
                            else dxgiFullCopies++;
                        }
                        dxgiPointerBytes += metadata.PointerShape.Length;
                        if (metadata.Timestamp == lastDxgiTimestamp) dxgiRepeatedTime++;
                        lastDxgiTimestamp = metadata.Timestamp;
                        if (metadata.MoveRectangles.Length != 0) dxgiMove++;
                        watchdog?.Enter("dirty-rectangles");
                        var dirty = metadata.DirtyRectangles.AsSpan();
                        if (dirty.IsEmpty) dxgiEmpty++;
                        for (int offset = 0; offset + 16 <= dirty.Length; offset += 16)
                        {
                            if (BinaryPrimitives.ReadInt32LittleEndian(dirty[offset..]) == 0 &&
                                BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 4)..]) == 0 &&
                                BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 8)..]) == frame.Width &&
                                BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 12)..]) == frame.Height)
                            {
                                dxgiFull++;
                                break;
                            }
                        }
                        if (pointerSync && changeKind == CaptureChangeKind.PointerOnly && !refresh && sequence > 0 && pendingStaticSettleFrames == 0)
                            continue;
                    }
                    // An accepted frame has already spent part of its interval waiting for capture.
                    if (!pacedServiceSecure) pacer.StartedAt(captureStarted);
                    if (capture is DxgiCaptureBackend dxgi && !ReferenceEquals(colorSource, dxgi))
                    {
                        // A color-mode change recreates DXGI. Query only once per context.
                        watchdog?.Enter("capture-color");
                        HostSessionLog.Write("capture_color " + dxgi.ColorStatus);
                        colorSource = dxgi;
                    }
                    watchdog?.Enter("encoder-size");
                    long timestamp = commonClock?(long)(Stopwatch.GetTimestamp()*(10_000_000d/Stopwatch.Frequency)):(long)(clock.Elapsed.TotalSeconds * 10_000_000);
                    bool force = forceRequested || forceForQueueDrop || sequence == 0 || forceNextKeyFrame || awaitBitrateKeyFrame;
                    long encodeStarted = Stopwatch.GetTimestamp();
                    var (encodedWidth, encodedHeight) = VideoSettingsProtocol.EncodedSize(frame.Width, frame.Height, activeVideo.MaximumHeight);
                    bool scaled = encodedWidth != frame.Width || encodedHeight != frame.Height;
                    if (encoder is not null && (encoderSourceWidth != frame.Width || encoderSourceHeight != frame.Height)) { encoder.Dispose(); encoder = null; softwareEncodeRate.Reset(); force = true; }
                    if (codec == MediaCodec.Hevc && (serviceSecure || disableHevc?.Invoke() == true))
                    {
                        tryHevc = false;
                        HostSessionLog.Write("hevc_disabled fallback=h264");
                        encoder?.Dispose(); encoder = null;
                        codec = MediaCodec.H264;
                        force = true;
                    }
                    if (serviceSecure && codec == MediaCodec.H264444) codec = MediaCodec.H264;
                    if (watchdog?.TakeStaleMetadata() == true)
                    {
                        // A late frame must not become the first frame of a new path.
                        forceNextKeyFrame = true;
                        pendingStaticSettleFrames = 0;
                        pointerEpoch++;
                        HostSessionLog.Write($"producer_skip_stale_metadata sequence={sequence}");
                        continue;
                    }
                    stage = "encoder-init";
                    watchdog?.Enter(stage);
                    if (encoder is null && MediaProtocol.IsStandardVideo(codec) && (highChroma is null || serviceSecure))
                    {
                        softwareEncodeRate.Reset();
                        long encoderInitStarted = Stopwatch.GetTimestamp();
                        bool tryHardware = !policyRequiresSoftware && !forceSoftware && backend != "test-software" &&
                            !(simulateQualityFallbackFailure && qualitySwitchPending) &&
                            encoderPreference != VideoEncoderPreference.SoftwareOnly &&
                            (synthetic || capture is DxgiCaptureBackend || encoderPreference == VideoEncoderPreference.HardwarePreferred);
                        codec = MediaCodec.H264;
                        if (tryHardware)
                        {
                            if (tryHevc && !serviceSecure && capture is DxgiCaptureBackend && disableHevc?.Invoke() != true)
                            {
                                try
                                {
                                    encoder = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight, hardware: true,
                                        fps: activeVideo.FramesPerSecond, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                                        qualityQp: activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0, hevc: true);
                                    codec = MediaCodec.Hevc;
                                }
                                catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                                {
                                    tryHevc = false;
                                    codec = MediaCodec.H264;
                                    HostSessionLog.Write($"hevc_unavailable fallback=h264 reason={error.Message}");
                                }
                            }
                            try { encoder ??= new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight, hardware: true,
                                fps: activeVideo.FramesPerSecond, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                                qualityQp: activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0); }
                            catch (Exception error) when (error is ExternalException or DllNotFoundException or BadImageFormatException)
                            {
                                encoderFallback = EncoderFallbackReason.HardwareUnavailable;
                                Console.WriteLine($"hardware_encoder_unavailable={error.Message}; trying explicit software H264 fallback");
                            }
                        }
                        if (encoder?.Hardware == true && encoderFallback == EncoderFallbackReason.HardwareUnavailable)
                            encoderFallback = EncoderFallbackReason.None;
                        if (encoder is null)
                        {
                            if (!policyRequiresSoftware && encoderPreference == VideoEncoderPreference.HardwarePreferred && backend == "test-software")
                                encoderFallback = EncoderFallbackReason.HardwareUnavailable;
                            try
                            {
                                if (simulateQualityFallbackFailure && qualitySwitchPending)
                                    throw new ExternalException("Injected software CBR initialization failure");
                                encoder = new(null, encodedWidth, encodedHeight, hardware: false,
                                    fps: activeVideo.FramesPerSecond, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                                    qualityQp: activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0);
                            }
                            catch (Exception error) when (!forceSoftware && error is (ExternalException or DllNotFoundException or BadImageFormatException))
                            {
                                if (requireBitrateTarget || !capabilities.Contains("deflate")) throw;
                                Console.WriteLine($"software_encoder_unavailable={error.Message}; codec=deflate");
                                codec = MediaCodec.DeflateBgra;
                                encoderFallback = EncoderFallbackReason.SoftwareUnavailable;
                            }
                        }
                        encoderSourceWidth = frame.Width; encoderSourceHeight = frame.Height;
                        if (videoSettingsApplyStarted != 0)
                            videoSettingsEncoderInitMs += Stopwatch.GetElapsedTime(encoderInitStarted).TotalMilliseconds;
                        configuredBitrate = desiredBitrate; rejectedBitrate = 0; awaitBitrateKeyFrame = false;
                        ReportRateControl(encoder, desiredBitrate);
                        Console.WriteLine($"backend={capture?.Name ?? "synthetic-test"} codec={codec} hardware_encode={encoder?.Hardware == true} encoder={encoder?.Name ?? "Deflate"} requested_encoder={encoderPreference}");
                    }
                    if (encoder is not null && desiredBitrate != configuredBitrate && desiredBitrate != rejectedBitrate)
                    {
                        bitrateStatus = encoder.SetBitrateStatus(desiredBitrate);
                        bool applied = bitrateStatus == 0;
                        if (applied) { configuredBitrate = desiredBitrate; rejectedBitrate = 0; bitrateOnlySettingsChange = false; }
                        else rejectedBitrate = desiredBitrate;
                        HostSessionLog.Write($"adaptive_bitrate target={desiredBitrate} ceiling={activeVideo.Bitrate} applied={applied} method=in-place hresult=0x{bitrateStatus:X8}");
                        ReportRateControl(encoder, desiredBitrate);
                    }
                    RetiringBitrateEncoder? retiredEncoder = null;
                    bool rebuildAllowed = rebuildPolicy.ShouldRebuild(configuredBitrate, desiredBitrate,
                        activeVideo.Bitrate, bitrateOnlySettingsChange, clock.ElapsedMilliseconds,
                        lastBitrateRebuild == 0 ? long.MaxValue : (long)Stopwatch.GetElapsedTime(lastBitrateRebuild).TotalMilliseconds, queueOnly);
                    if (encoder is not null && rejectedBitrate == desiredBitrate && rebuildAllowed)
                    {
                        HostSessionLog.Write($"adaptive_bitrate stage=rebuild_begin sequence={sequence} current={configuredBitrate} target={desiredBitrate} queue_only={queueOnly}");
                        lastBitrateRebuild = Stopwatch.GetTimestamp();
                        bool explicitBitrateChange = bitrateOnlySettingsChange;
                        bitrateOnlySettingsChange = false;
                        try
                        {
                            H264Encoder replacement;
                            double encoderInitMs;
                            long encoderInitStarted = Stopwatch.GetTimestamp();
                            try
                            {
                                replacement = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight,
                                    encoder.Hardware, activeVideo.FramesPerSecond, desiredBitrate, gopSeconds, activeRateControl,
                                    activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0, hevc: codec == MediaCodec.Hevc);
                            }
                            finally
                            {
                                encoderInitMs = Stopwatch.GetElapsedTime(encoderInitStarted).TotalMilliseconds;
                                if (videoSettingsApplyStarted != 0) videoSettingsEncoderInitMs += encoderInitMs;
                            }
                            retiredEncoder = new(encoder, desiredBitrate, activeVideo.Bitrate, bitrateStatus, encoderInitMs);
                            encoder = replacement;
                            configuredBitrate = desiredBitrate; rejectedBitrate = 0;
                            awaitBitrateKeyFrame = true; force = true;
                        }
                        catch (Exception error) when (error is ExternalException or DllNotFoundException or BadImageFormatException)
                        {
                            HostSessionLog.Write($"adaptive_bitrate target={desiredBitrate} ceiling={activeVideo.Bitrate} applied=False method=recreate hresult=0x{error.HResult:X8}");
                            if (explicitBitrateChange)
                            {
                                encoder?.Dispose(); encoder = null;
                                continue;
                            }
                        }
                    }
                    // Let the sender take the replacement's keyframe before the old MFT shuts down.
                    // The capture thread still releases it on every exit from this iteration.
                    using var retireAfterFrame = retiredEncoder;
                    if (retireAfterFrame.HasValue)
                    {
                        HostSessionLog.Write($"adaptive_bitrate stage=encoder_ready sequence={sequence} target={desiredBitrate}");
                        ReportRateControl(encoder, desiredBitrate);
                    }
                    EncodedVideo? encoded;
                    bool tiledRgb = false;
                    byte[]? deltaSource = null;
                    stage = "encode-submit";
                    watchdog?.Enter(stage);
                    long encodeSubmitStarted = Stopwatch.GetTimestamp();
                    if ((backend == "test-software-resolution-pressure" || backend == "test-software-pressure" && sequence < 24) &&
                        ct.WaitHandle.WaitOne(60)) break;
                    if(video?.Pending==activeVideo&&++videoKeyAttempts>60)throw new InvalidDataException("Video settings keyframe boundary unavailable");
                    if (backend == "test-producer-failure" && sequence >= 4) throw new InvalidDataException("Injected producer failure after four frames");
                    if (encoder?.Hardware == true &&
                        (backend == "test-runtime-fallback" && sequence >= 4 ||
                         backend == "test-pending-encoder-fallback" && video?.Pending == activeVideo))
                        throw new ExternalException("Injected hardware encoder runtime failure", unchecked((int)0x80004005));
                    if (highChroma is not null && !serviceSecure)
                    {
                        byte[] chromaPixels = CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer);
                        if (backend == "test-h264-444-runtime-fallback" && sequence == 15)
                            highChromaEncoder!.TerminateWorkerForVerification();
                        try
                        {
                            var accessUnit = highChromaEncoder!.EncodeAccessUnit(chromaPixels, frame.Width, frame.Height, force, ct);
                            encoded = new(accessUnit.Data, accessUnit.KeyFrame, timestamp);
                            codec = MediaCodec.H264444;
                            if (forceRequested && highChromaEncoder.GopFrames > 1)
                                HostSessionLog.Write(FormattableString.Invariant(
                                    $"h264_444_refresh sequence={sequence + 1} warm_worker={highChromaEncoder.UsedWarmWorker} payload_bytes={accessUnit.Data.Length} encode_ms={Stopwatch.GetElapsedTime(encodeSubmitStarted).TotalMilliseconds:F2}"));
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
                        {
                            HostSessionLog.Write($"h264_444_fallback type={error.GetType().Name}");
                            highChromaEncoder!.Dispose();
                            highChroma = null;
                            encoderFallback = EncoderFallbackReason.HighChromaFailed;
                            unreportedRuntimeFallback = encoderFallback;
                            codec = MediaCodec.H264;
                            forceNextKeyFrame = true;
                            continue;
                        }
                    }
                    else if (!serviceSecure && encoder is { Hardware: true } && capture is DxgiCaptureBackend) encoded = encoder.EncodeGpu(timestamp, force);
                    else
                    {
                        byte[] encodePixels;
                        if (!losslessDelta)
                            encodePixels = CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer);
                        else
                            encodePixels = frame.Bgra ?? capture!.ReadPixels(frame);
                        if (scaled) encodePixels = BgraDownsampling.Resize(encodePixels, frame.Width, frame.Height, encodedWidth, encodedHeight);
                        if (encoder is not null) encoded = encoder.EncodeBgra(encodePixels, timestamp, force);
                        else if (losslessDelta && !serviceSecure)
                        {
                            // Only the sender knows the reference that made it onto the wire.
                            deltaSource = encodePixels; // Capture and resize publish immutable managed pixel arrays.
                            encoded = new([], true, timestamp);
                        }
                        else
                        {
                            byte[]? tiles = losslessTiles && !serviceSecure
                                ? LosslessRgbTiles.TryEncode(encodePixels, encodedWidth, encodedHeight) : null;
                            var compressed = DeflateBgra.Encode(encodePixels, tiles);
                            tiledRgb = compressed.Tiled;
                            encoded = new(compressed.Data, true, timestamp);
                        }
                    }
                    if (forceForQueueDrop) nextQueueKeyFrame = clock.ElapsedMilliseconds + 500;
                    if (encoder is { Hardware: false } && !serviceSecure &&
                        softwareEncodeRate.Observe(Stopwatch.GetElapsedTime(encodeSubmitStarted).TotalMilliseconds))
                        HostSessionLog.WriteSample($"software_encode_pacing fps_limit={softwareEncodeRate.Limit}");
                    watchdog?.Enter("encode-finish");
                    if (retireAfterFrame.HasValue)
                        HostSessionLog.Write($"adaptive_bitrate stage=first_submit_returned sequence={sequence} produced={encoded is not null}");
                    if (encoded is null) continue;
                    if (qualityBudget is not null && MediaProtocol.IsStandardVideo(codec) && encoder is not null &&
                        activeRateControl == VideoRateControlPreference.ConstantQuality)
                    {
                        if (!ReferenceEquals(budgetEncoder, encoder))
                        {
                            budgetEncoder = encoder;
                            enforceQualityBudget = encoder.ReadRateControl()?.Mode != 0;
                        }
                        if (enforceQualityBudget && !qualityBudget.TryAdmit(encoded.Data.Length, desiredBitrate))
                        {
                            HostSessionLog.Write($"quality_budget_exceeded target={desiredBitrate} rejected_bytes={encoded.Data.Length}");
                            qualityBudgetExceeded = qualitySwitchPending = forceNextKeyFrame = true;
                            unreportedRuntimeFallback = EncoderFallbackReason.QualityBudgetExceeded;
                            activeRateControl = VideoRateControlPreference.ConstantBitrate;
                            encoder.Dispose();
                            encoder = null;
                            budgetEncoder = null;
                            continue;
                        }
                    }
                    if (qualitySwitchPending)
                    {
                        if (!encoded.KeyFrame)
                        {
                            if (++qualitySwitchAttempts > 60) throw new InvalidDataException("Quality fallback keyframe unavailable");
                            forceNextKeyFrame = true;
                            continue;
                        }
                        qualitySwitchPending = false;
                    }
                    if (encoded.KeyFrame) queueKeyFramePending = false;
                    if (awaitBitrateKeyFrame)
                    {
                        if (!encoded.KeyFrame) { forceNextKeyFrame = true; continue; }
                        awaitBitrateKeyFrame = false;
                    }
                    if (measureEncodedBitrate && encoder is not null)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (sampledBitrate != configuredBitrate || bitrateSampleStarted == 0)
                        {
                            sampledBitrate = configuredBitrate; bitrateSampleStarted = now;
                            bitrateSampleBytes = bitrateSampleKeyBytes = 0; bitrateSampleFrames = bitrateSampleKeyFrames = 0;
                            bitrateSampleViewerRequests = bitrateSampleQueueForces = 0;
                        }
                        bitrateSampleBytes += encoded.Data.Length;
                        ++bitrateSampleFrames;
                        if (forceRequested) ++bitrateSampleViewerRequests;
                        if (forceForQueueDrop) ++bitrateSampleQueueForces;
                        if (encoded.KeyFrame) { ++bitrateSampleKeyFrames; bitrateSampleKeyBytes += encoded.Data.Length; }
                        double elapsed = Stopwatch.GetElapsedTime(bitrateSampleStarted, now).TotalSeconds;
                        if (elapsed >= 2)
                        {
                            HostSessionLog.WriteSample($"adaptive_bitrate_output configured={sampledBitrate} encoded_bps={(long)(8 * bitrateSampleBytes / elapsed)} frames={bitrateSampleFrames} window_ms={(long)(elapsed * 1000)} bytes={bitrateSampleBytes} key_frames={bitrateSampleKeyFrames} key_bytes={bitrateSampleKeyBytes} viewer_key_requests={bitrateSampleViewerRequests} queue_drop_forces={bitrateSampleQueueForces}");
                            bitrateSampleStarted = now; bitrateSampleBytes = bitrateSampleKeyBytes = 0; bitrateSampleFrames = bitrateSampleKeyFrames = 0;
                            bitrateSampleViewerRequests = bitrateSampleQueueForces = 0;
                        }
                    }
                    double encodeMs=Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds; // Exclude settings ACK IO/diagnostics from source encode timing.
                    if (video is not null && unreportedRuntimeFallback != EncoderFallbackReason.None)
                    {
                        if (!encoded.KeyFrame) { forceNextKeyFrame = true; continue; }
                        var state = video.CommitFallback(activeVideo, unreportedRuntimeFallback);
                        activeVideo = state.VideoSettings!;
                        bitrateOnlySettingsChange = false;
                        videoSettingsApplyStarted = 0;
                        unreportedRuntimeFallback = EncoderFallbackReason.None;
                        videoChanged!(state);
                        HostSessionLog.Write($"video_settings_fallback generation={activeVideo.Generation} request_sequence={state.Sequence} reason={(EncoderFallbackReason)state.Code}");
                    }
                    else if(video?.Pending==activeVideo)
                    {
                        if(!encoded.KeyFrame){forceNextKeyFrame=true;continue;}
                        double applyMs = videoSettingsApplyStarted == 0 ? 0 :
                            Stopwatch.GetElapsedTime(videoSettingsApplyStarted).TotalMilliseconds;
                        var committed = video.Commit(activeVideo);
                        bitrateOnlySettingsChange = false;
                        videoChanged!(committed);
                        HostSessionLog.Write(FormattableString.Invariant(
                            $"video_settings generation={activeVideo.Generation} fps_limit={activeVideo.FramesPerSecond} target_bitrate={activeVideo.Bitrate} codec={codec} accepted_setting_mask={encoder?.Timing.AcceptedSettings ?? 0} apply_to_keyframe_ms={applyMs:F2} mft_init_ms={videoSettingsEncoderInitMs:F2} keyframe_attempts={videoKeyAttempts}"));
                        videoSettingsApplyStarted = 0;
                    }
                    forceNextKeyFrame &= !encoded.KeyFrame;
                    if (!isStaticSettle)
                    {
                        if (encoded.KeyFrame) pendingStaticSettleFrames = 0;
                        else if (hasDesktopChange && MediaProtocol.IsStandardVideo(codec)) pendingStaticSettleFrames = 6;
                    }
                    encodeMetrics.Add(synthetic ? "generate" : "acquire", captureMs);
                    if (encoder is not null)
                    {
                        var t = encoder.Timing; uploaded += checked((long)t.UploadBytes); accepted = t.AcceptedSettings;
                        encodeMetrics.Add("upload_submit", t.UploadSubmitMs); encodeMetrics.Add("surface_setup", t.SurfaceSetupMs); encodeMetrics.Add("color_submit", t.ColorSubmitMs);
                        encodeMetrics.Add("input_wait", t.InputWaitMs); encodeMetrics.Add("mft_submit", t.SubmitMs); encodeMetrics.Add("output_wait", t.OutputWaitMs); encodeMetrics.Add("packet_pack", t.PackMs); encodeMetrics.Add("native_encode_total", t.TotalMs);
                        encodeMetrics.Add(scaled ? "scaled_surface_setup" : "native_size_surface_setup", t.SurfaceSetupMs);
                        encodeMetrics.Add(scaled ? "scaled_color_submit" : "native_size_color_submit", t.ColorSubmitMs);
                        if (t.GpuTimingValid != 0) { gpuSamples++; encodeMetrics.Add("gpu_upload", t.GpuUploadMs); encodeMetrics.Add("gpu_color", t.GpuColorMs); }
                    }
                    encodeMetrics.Frame(encoded.Data.Length);
                    stage = "frame-metadata";
                    watchdog?.Enter(stage);
                    var frameMetadata = pointerSync ? PointerSyncTracker.StripMetadata(frame.Metadata) : frame.Metadata;
                    if (scaled) frameMetadata = frameMetadata with { DirtyRectangles = [], MoveRectangles = [] };
                    byte[] wireMetadata = pointerEncoder?.Encode(frameMetadata) ?? CaptureMetadataCodec.Encode(frameMetadata);
                    if (capture is DxgiCaptureBackend)
                        dxgiWirePointerBytes += BinaryPrimitives.ReadInt32LittleEndian(wireMetadata.AsSpan(12));
                    var packet = new MediaFrame(tiledRgb ? MediaCodec.DeflateBgraTiles : codec, ++sequence, encoded.Timestamp, encodedWidth, encodedHeight, encoded.KeyFrame, MediaProtocol.IsStandardVideo(codec) && encoder?.Hardware == true,
                        (long)(captureMs * 1000), (long)(encodeMs * 1000), wireMetadata, encoded.Data,frameGeneration,video is null?0:activeVideo.Generation);
                    reportProgress?.Invoke(captureCount, sequence);
                    if (reportEncoder is not null && packet.VideoGeneration > 0)
                    {
                        if (!ReferenceEquals(reportedEncoder, encoder))
                        {
                            reportedEncoder = encoder;
                            reportedEncoderName = SanitizeEncoderName(encoder?.Name);
                            reportedGopFrames = encoder?.ReadGopFrames();
                            reportedRateMode = encoder?.ReadRateControl()?.Mode switch
                            {
                                0 => EncoderRateMode.ConstantBitrate,
                                1 => EncoderRateMode.ConstrainedVariableBitrate,
                                3 => EncoderRateMode.ConstantQuality,
                                _ => EncoderRateMode.Unknown
                            };
                            reportedQualityQp = reportedRateMode == EncoderRateMode.ConstantQuality ? encoder?.ReadQualityQp() : null;
                        }
                        var rateMode = codec == MediaCodec.H264444 ? EncoderRateMode.ConstantQuality : reportedRateMode;
                        var status = new VideoEncoderStatus(VideoEncoderStatusProtocol.BaseCodec(packet.Codec), packet.HardwareEncoded,
                            codec == MediaCodec.H264444 ? "FFmpeg libx264rgb" : reportedEncoderName ?? "Deflate",
                            packet.Width, packet.Height, packet.VideoGeneration, effectiveFps,
                            MediaProtocol.IsStandardVideo(codec) && encoder is not null ? configuredBitrate : null, rateMode,
                            codec == MediaCodec.H264444 ? highChromaEncoder?.GopFrames : MediaProtocol.IsStandardVideo(codec) ? reportedGopFrames : null,
                            codec == MediaCodec.H264444 ? EncoderFallbackReason.None : encoderFallback,
                            MediaProtocol.IsStandardVideo(codec) ? encoderPolicy : encoderPolicy & EncoderPolicyApplied.StandardChroma,
                            GopAdjusted: MediaProtocol.IsStandardVideo(codec) && gopSeconds != 0 &&
                                reportedGopFrames != activeVideo.FramesPerSecond * gopSeconds,
                            RateControlAdjusted: MediaProtocol.IsStandardVideo(codec) && rateControl != VideoRateControlPreference.Auto &&
                                rateMode != requestedRateMode,
                            QualityQp: MediaProtocol.IsStandardVideo(codec) ? reportedQualityQp : null,
                            QualityBudgetExceeded: MediaProtocol.IsStandardVideo(codec) && qualityBudgetExceeded,
                            SoftwarePacingLimited: MediaProtocol.IsStandardVideo(codec) && !packet.HardwareEncoded && softwarePacingLimited,
                            BitratePacingLimited: bitratePacingLimited,
                            CaptureWidth: reportCaptureSize ? frame.Width : 0,
                            CaptureHeight: reportCaptureSize ? frame.Height : 0);
                        if (status != lastEncoderStatus)
                        {
                            lastEncoderStatus = status;
                            reportEncoder(new(VideoEncoderStatusProtocol.Kind, packet.Sequence, EncoderStatus: status));
                        }
                    }
                    stage = "queue-publish";
                    watchdog?.Enter(stage);
                    long enqueuedAt = Stopwatch.GetTimestamp();
                    if (packet.Codec == MediaCodec.H264444) chromaPacer?.Prepared(enqueuedAt - captureStarted);
                    queue.Write(new(packet, enqueuedAt, deltaSource, pauseRevision));
                    watchdog?.Enter("post-publish");
                    if (recovery.FramePublished())
                        HostSessionLog.Write($"pipeline_recovery state=Recovered attempt={recovery.Attempts} completed_frames={sequence} keyframe={encoded.KeyFrame}");
                    if (retireAfterFrame.HasValue) watchdog?.Enter("encoder-retire");
                }
                catch (WindowsSessionUnavailableException error) when (serviceDesktop is not null &&
                    error.Reason is "input-desktop-unavailable" or "input-desktop-unsupported" && !ct.IsCancellationRequested)
                {
                    capture?.Dispose(); capture = null; encoder?.Dispose(); encoder = null;
                    ResetPointer();
                    forceNextKeyFrame = true; ct.WaitHandle.WaitOne(25);
                }
                catch(DisplayTopologyChangedException changed)when(displays?.TopologyEnabled==true&&!ct.IsCancellationRequested)
                {displays.Observe(changed.Displays,releaseInput);}
                catch(ExternalException error)when(displays?.TopologyEnabled==true&&stage=="capture-init"&&PipelineRecovery.IsTopologyInitializationRace(error)&&!ct.IsCancellationRequested)
                {
                    if(!recovery.TryBegin(stage,sequence,error))throw;
                    HostSessionLog.Write($"topology_capture_retry attempt={recovery.Attempts} hresult=0x{error.HResult:X8}");
                    displays.Invalidate(releaseInput);var oldEncoder=encoder;encoder=null;var oldCapture=capture;capture=null;
                    try{oldEncoder?.Dispose();}finally{oldCapture?.Dispose();}
                    ResetPointer();
                    forceNextKeyFrame=true;if(ct.WaitHandle.WaitOne(250))break;
                }
                catch (ExternalException e) when ((PipelineRecovery.IsDeviceLoss(e) || (WindowsDesktopSwitch.IsLocalSystemProcess && e.HResult == unchecked((int)0x80070005))) && !ct.IsCancellationRequested)
                {
                    bool retry = recovery.TryBegin(stage, sequence, e);
                    HostSessionLog.Write($"pipeline_recovery state={recovery.State} attempt={recovery.Attempts} stage={stage} completed_frames={sequence} hresult=0x{e.HResult:X8} reason={e.Message} first_stage={recovery.First!.Stage} first_hresult=0x{recovery.First.Error.HResult:X8}");
                    if (!retry) throw;
                    // Detach first so an exceptional Dispose cannot trigger a second release.
                    var oldEncoder = encoder; encoder = null;
                    var oldCapture = capture; capture = null;
                    try { oldEncoder?.Dispose(); }
                    finally { oldCapture?.Dispose(); }
                    ResetPointer();
                    forceNextKeyFrame = true;
                    if (ct.WaitHandle.WaitOne(250)) break;
                }
                catch (ExternalException error) when (stage == "encode-submit" && codec == MediaCodec.Hevc && !ct.IsCancellationRequested)
                {
                    HostSessionLog.Write($"hevc_encode_failed fallback=h264 reason={error.Message}");
                    tryHevc = false;
                    codec = MediaCodec.H264;
                    forceNextKeyFrame = true;
                    encoder?.Dispose(); encoder = null;
                }
                catch (ExternalException error) when (stage == "encode-submit" && encoder?.Hardware == true && !forceSoftware && !ct.IsCancellationRequested && error.HResult is not (unchecked((int)0x887A0026) or unchecked((int)0x887A0005) or unchecked((int)0x887A0007)))
                {
                    HostSessionLog.Write($"recoverable_encoder_error stage={stage} completed_frames={sequence} accepted_setting_mask={accepted} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message} fallback=software-h264");
                    encoderFallback = EncoderFallbackReason.HardwareFailed;
                    unreportedRuntimeFallback = encoderFallback;
                    forceSoftware = true; forceNextKeyFrame = true; stage = "encoder-runtime-dispose";
                    encoder.Dispose(); encoder = null;
                    // Keep DXGI capture and authenticated transport; reinitialize
                    // software H264 on the next frame, once per session only.
                }
                finally
                {
                    watchdog?.Enter("iteration-end");
                    if (serviceFrame?.Pixels is { Length: > 0 } pixels) System.Security.Cryptography.CryptographicOperations.ZeroMemory(pixels);
                }
            }
        }
        catch (Exception error)
        {
            recovery.Fail();
            if (recovery.First is {} original)
                HostSessionLog.Write($"pipeline_recovery state=Failed attempt={recovery.Attempts} first_stage={original.Stage} first_completed_frames={original.CompletedFrames} first_hresult=0x{original.Error.HResult:X8} first_reason={original.Error.Message} terminal_stage={stage} terminal_hresult=0x{error.HResult:X8}");
            producerFailure = error;
            failed(stage, sequence, error); // MUST precede queue completion and sibling cancellation
            HostSessionLog.Write($"producer_error stage={stage} completed_frames={sequence} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message}");
            queue.Complete(error); throw;
        }
        finally
        {
            Exception? cleanupFailure = null;
            void Release(IDisposable? resource, string resourceStage)
            {
                try { resource?.Dispose(); }
                catch (Exception error)
                {
                    cleanupFailure ??= error; failed(resourceStage, sequence, error); queue.Complete(error);
                    HostSessionLog.Write($"cleanup_error stage={resourceStage} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message}");
                }
            }
            Release(encoder, "encoder-dispose"); Release(capture, "capture-dispose");
            if (measureChromaCpu && highChromaEncoder is not null)
            {
                Release(highChromaEncoder, "chroma-encoder-dispose");
                if (highChromaEncoder.WorkerCpuTime is { } cpu)
                    Console.WriteLine(FormattableString.Invariant($"h264_444_worker_cpu_ms={cpu.TotalMilliseconds:F2}"));
            }
            queue.Complete(); Console.WriteLine($"encode_stages upload_bytes={uploaded} accepted_setting_mask={accepted} gpu_timestamp_samples={gpuSamples} " + encodeMetrics.Report(0, queue.Depth));
            if (dxgiFrames != 0 || dxgiIdlePolls != 0)
                HostSessionLog.Write($"dxgi_changes frames={dxgiFrames} desktop_changed={dxgiDesktopChanges} pointer_only={dxgiPointerOnly} unknown_change={dxgiUnknownChanges} idle_polls={dxgiIdlePolls} no_dirty={dxgiEmpty} full_dirty={dxgiFull} with_moves={dxgiMove} repeated_present_time={dxgiRepeatedTime} pointer_bytes={dxgiPointerBytes} encoded_pointer_bytes={dxgiWirePointerBytes}");
            if (dxgiFullEquivalentPixels != 0)
                HostSessionLog.Write($"dxgi_surface_copy region_frames={dxgiRegionCopies} full_frames={dxgiFullCopies} copied_pixels={dxgiCopiedPixels} full_equivalent_pixels={dxgiFullEquivalentPixels}");
            if (producerFailure is null && cleanupFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    private static ICaptureBackend CreateCapture(string backend,WindowsDisplaySelection? selection)
    {
        if (backend == "gdi"||selection?.RequiresGdi==true){if(selection?.RequiresGdi==true)Console.WriteLine("capture_compatibility reason=rotated-or-all-displays path=gdi cpu_readback=True hdr_precision=system-sdr");return new GdiCaptureBackend(selection); }
        try { return new DxgiCaptureBackend(selection?.Device, reusePointerShape: true); }
        catch (ExternalException e) when (backend == "auto" && e.HResult is unchecked((int)0x887A0004) or unchecked((int)0x887A0002))
        { HostSessionLog.Write($"capture_fallback from=dxgi to=gdi hresult=0x{e.HResult:X8}"); return new GdiCaptureBackend(selection); }
        catch (Exception e) when (backend == "auto" && e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        { HostSessionLog.Write($"capture_fallback from=dxgi to=gdi error_type={e.GetType().Name} hresult=0x{e.HResult:X8}"); return new GdiCaptureBackend(selection); }
    }

    private const int SyntheticPointerStepCount = 11;

    private static CaptureMetadata SyntheticPointerMetadata(int step)
    {
        static byte[] ColorShape(byte seed, bool transparent = false)
        {
            byte[] pixels = new byte[16 * 16 * 4];
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    int at = (y * 16 + x) * 4;
                    pixels[at] = (byte)(seed + x * 7);
                    pixels[at + 1] = (byte)(seed + y * 9);
                    pixels[at + 2] = (byte)(seed + (x + y) * 5);
                    pixels[at + 3] = transparent ? (byte)0 : (x < 10 && y < 12 ? (byte)(x == 9 ? 128 : 255) : (byte)0);
                }
            return pixels;
        }
        static byte[] MonochromeIbeam()
        {
            byte[] mask = new byte[2 * 32];
            for (int y = 0; y < 16; y++)
            {
                mask[y * 2] = 0xFF;
                mask[y * 2 + 1] = 0xFF;
            }
            for (int y = 2; y < 14; y++)
                mask[(16 + y) * 2 + 1] |= 0x80; // AND=1, XOR=1 reverse-video stem at x=8
            return mask;
        }
        static byte[] MaskedShape()
        {
            byte[] pixels = new byte[16 * 16 * 4];
            for (int i = 0; i < 16 * 16; i++)
            {
                int at = i * 4, x = i % 16, y = i / 16;
                if (x == 8 || y == 8) { pixels[at] = pixels[at + 1] = pixels[at + 2] = 255; pixels[at + 3] = 255; }
                else if (x is 7 or 9 && y == 8) { pixels[at] = 20; pixels[at + 1] = 40; pixels[at + 2] = 220; pixels[at + 3] = 0; }
                else { pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; pixels[at + 3] = 255; }
            }
            return pixels;
        }

        byte[] arrow = ColorShape(10);
        return step switch
        {
            1 => new(1, 0, [], [], 20, 30, true, 2, 16, 16, 64, 0, 0, arrow),
            2 => new(1, 0, [], [], 240, 180, true, 2, 16, 16, 64, 0, 0, arrow), // Position-only move: must not re-send
            3 => new(1, 0, [], [], 40, 50, true, 2, 16, 16, 64, 5, 0, ColorShape(35)), // Hand
            4 => new(1, 0, [], [], 60, 70, true, 1, 16, 32, 2, 8, 8, MonochromeIbeam()), // Monochrome I-Beam
            5 => new(1, 0, [], [], 80, 90, true, 4, 16, 16, 64, 8, 8, MaskedShape()), // Masked color
            6 => new(1, 0, [], [], 90, 95, true, 2, 16, 16, 64, 8, 7, ColorShape(60)), // Resize
            7 => new(1, 0, [], [], 95, 95, true, 2, 16, 16, 64, 8, 8, ColorShape(85)), // Move
            8 => new(1, 0, [], [], 100, 100, true, 2, 16, 16, 64, 7, 7, ColorShape(110)), // Forbidden / No
            9 => new(1, 0, [], [], 100, 100, false, 2, 16, 16, 64, 7, 7, ColorShape(110)), // Explicitly hidden
            10 => new(1, 0, [], [], 110, 110, true, 2, 16, 16, 64, 3, 4, ColorShape(140, transparent: true)), // All-zero alpha
            _ => new(1, 0, [], [], 120, 120, true, 2, 512, 512, 2048, 0, 0, new byte[512 * 512 * 4]) // Oversized -> Default fallback
        };
    }
}
