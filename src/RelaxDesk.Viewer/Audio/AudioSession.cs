using RelaxDesk.SharedUI;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private AudioStreamSession? _audioSession;
    private AudioPlaybackClock? _audioPlaybackClock;
    private bool _sessionSupportsMicrophone;
    internal Func<IAudioEndpoint>? AudioSinkForVerification{get;set;}
    private double _audioVolume=1;
    private bool _audioMuted;

    private void StartAudio(SessionClient connection,Stream? traffic,AccessGate gate,PipelineMetrics metrics,CancellationToken ct)
    {
        if(!gate.Allows(SessionCapabilities.SystemAudio))return;
        if(connection.AudioData is null){gate.RevokeFeature(SessionCapabilities.SystemAudio);if(connection.AudioFailure is{} reason)ViewerSessionLog.Record("audio-attach-disabled",new IOException(reason));return;}
        _audioPlaybackClock = new();
        StartAudioStream(traffic!, connection.SupportsAudioRecovery, metrics, ct, connection.DiagnosticSessionId, connection.SystemAudioOpusBitrate, connection.Latency, connection.AudioDatagrams);
    }

    private void StartAudioStream(Stream traffic, bool recoverable, PipelineMetrics metrics, CancellationToken ct, string? diagnosticSessionId, int opusBitrate, MediaLatency latency, OpusAudioDatagrams? datagrams = null)
    {
        var sound=new AudioStreamSession(traffic,false,AudioSinkForVerification??(()=>new WindowsAudio(false) { PlaybackQueueMeasured = ms => metrics.Add("audio_output_queue", ms) }),ct,message=>ViewerSessionLog.Record("audio-disabled",new IOException(message)),synchronizeVideo:true,
            frameDiagnostic: diagnosticSessionId is not null && DiagnosticLogSetting.Viewer.Detailed
                ? line => ViewerSessionLog.Record($"{line} session_id={diagnosticSessionId}") : null, opusBitrate: opusBitrate, datagrams: datagrams,
            estimatedSkewMeasured: ms => metrics.Add("audio_video_submit_skew", ms), playbackClock: _audioPlaybackClock) { PlaybackMeasured = latency.Audio };
        _audioSession=sound;sound.SetVolume(_audioVolume,_audioMuted);
        _=sound.Completion.ContinueWith<DispatcherOperation>(_=>Dispatcher.BeginInvoke(()=>
        {
            if(!ReferenceEquals(_audioSession,sound)||ct.IsCancellationRequested)return;
            if (recoverable && sound.TransportInterrupted) RefreshAudioToolbar();
            else { DisableAudio();LocalizedText.Bind<TextBlock>(status,"Text","Ui.AudioSession.Text164"); }
        }),TaskScheduler.Default);
    }

    private async Task RecoverAudio(SessionClient connection, Packet offer, AccessGate gate, TrafficAccountingCounters counters, PipelineMetrics metrics, CancellationToken ct)
    {
        Stream? replacement = null;
        try
        {
            replacement = await connection.ReattachAudio(offer, ct);
            if (replacement is null) return;
            await Dispatcher.InvokeAsync(async () =>
            {
                if (!ReferenceEquals(_sessionPermissions, gate) || ct.IsCancellationRequested || !gate.Allows(SessionCapabilities.SystemAudio)) return;
                await EndAudio();
                if (ct.IsCancellationRequested || !gate.Allows(SessionCapabilities.SystemAudio)) return;
                StartAudioStream(new TrafficAccountingStream(replacement!, sharedCounters: counters), recoverable: true, metrics, ct, connection.DiagnosticSessionId, connection.SystemAudioOpusBitrate, connection.Latency, connection.AudioDatagrams);
                replacement = null;
                RefreshAudioToolbar();
            }).Task.Unwrap();
        }
        catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException or
            System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) ViewerSessionLog.Record("audio-reattach-failed", error);
        }
        finally { replacement?.Dispose(); }
    }

    private void DisableAudio(){_sessionPermissions?.RevokeFeature(SessionCapabilities.SystemAudio);_audioSession?.Stop();RefreshAudioToolbar();}
    private void RefreshAudioToolbar()=>_sessionToolbar?.SetAudio(_audioSession is not null&&!_audioSession.Completion.IsCompleted,_audioVolume,_audioMuted,(volume,mute)=>{_audioVolume=volume;_audioMuted=mute;_audioSession?.SetVolume(volume,mute);RefreshAudioToolbar();});
    private async Task EndAudio(){var sound=_audioSession;_audioSession=null;if(sound is not null)await sound.DisposeAsync();}
}
