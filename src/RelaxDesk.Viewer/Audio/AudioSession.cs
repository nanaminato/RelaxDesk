using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.IO;
using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    AudioStreamSession? audioSession;
    bool sessionSupportsMicrophone;
    internal Func<IAudioEndpoint>? AudioSinkForVerification{get;set;}
    double audioVolume=1;bool audioMuted;
    void StartAudio(SessionClient connection,Stream? traffic,AccessGate gate,PipelineMetrics metrics,CancellationToken ct)
    {
        if(!gate.Allows(SessionCapabilities.SystemAudio))return;
        if(connection.AudioData is null){gate.RevokeFeature(SessionCapabilities.SystemAudio);if(connection.AudioFailure is{} reason)ViewerSessionLog.Record("audio-attach-disabled",new IOException(reason));return;}
        StartAudioStream(traffic!, connection.SupportsAudioRecovery, metrics, ct, connection.DiagnosticSessionId);
    }
    void StartAudioStream(Stream traffic, bool recoverable, PipelineMetrics metrics, CancellationToken ct, string? diagnosticSessionId)
    {
        var sound=new AudioStreamSession(traffic,false,AudioSinkForVerification??(()=>new WindowsAudio(false) { PlaybackQueueMeasured = ms => metrics.Add("audio_output_queue", ms) }),ct,message=>ViewerSessionLog.Record("audio-disabled",new IOException(message)),synchronizeVideo:true,
            frameDiagnostic: diagnosticSessionId is not null && DiagnosticLogSetting.Viewer.Enabled
                ? line => ViewerSessionLog.Record($"{line} session_id={diagnosticSessionId}") : null);
        audioSession=sound;sound.SetVolume(audioVolume,audioMuted);
        _=sound.Completion.ContinueWith(_=>Dispatcher.BeginInvoke(()=>
        {
            if(!ReferenceEquals(audioSession,sound)||ct.IsCancellationRequested)return;
            if (recoverable && sound.TransportInterrupted) RefreshAudioToolbar();
            else { DisableAudio();LocalizedText.Bind(status,"Text","Ui.AudioSession.Text164"); }
        }),TaskScheduler.Default);
    }
    async Task RecoverAudio(SessionClient connection, Packet offer, AccessGate gate, TrafficAccountingCounters counters, PipelineMetrics metrics, CancellationToken ct)
    {
        Stream? replacement = null;
        try
        {
            replacement = await connection.ReattachAudio(offer, ct);
            await Dispatcher.InvokeAsync(async () =>
            {
                if (!ReferenceEquals(sessionPermissions, gate) || ct.IsCancellationRequested || !gate.Allows(SessionCapabilities.SystemAudio)) return;
                await EndAudio();
                if (ct.IsCancellationRequested || !gate.Allows(SessionCapabilities.SystemAudio)) return;
                StartAudioStream(new TrafficAccountingStream(replacement!, sharedCounters: counters), recoverable: true, metrics, ct, connection.DiagnosticSessionId);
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
    void DisableAudio(){sessionPermissions?.RevokeFeature(SessionCapabilities.SystemAudio);audioSession?.Stop();RefreshAudioToolbar();}
    void RefreshAudioToolbar()=>sessionToolbar?.SetAudio(audioSession is not null&&!audioSession.Completion.IsCompleted,audioVolume,audioMuted,(volume,mute)=>{audioVolume=volume;audioMuted=mute;audioSession?.SetVolume(volume,mute);RefreshAudioToolbar();});
    async Task EndAudio(){var sound=audioSession;audioSession=null;if(sound is not null)await sound.DisposeAsync();}
}
