using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Diagnostics;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private SessionFailure? _lastPipelineFailure;
    private Action<string>? _pipelineFaultForVerification;
    private void InjectPipelineFault(string stage) { if (App.VerificationMode) _pipelineFaultForVerification?.Invoke(stage); }
    private bool PipelineAllowsReconnect => _lastPipelineFailure is null || _lastPipelineFailure.Stage is "media-read" or "control-read" or "control-write" or "file-read";

    private string? PipelineFailureText => _lastPipelineFailure?.Stage switch
    {
        "cpu-decode" or "gpu-decode" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text442"),
        "cpu-submit" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text386"),
        "gpu-renderer-init" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text283"),
        "gpu-present" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text385"),
        "media-validate" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text440"),
        "viewer-update" => Strings.Get("Ui.ViewerPipelineDiagnostics.Text390"),
        _ => null
    };
}
