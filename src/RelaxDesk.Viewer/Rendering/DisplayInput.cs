using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Rendering;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private DisplayViewerSession? _displaySession;
    private DispatcherTimer? _displayDeadline;
    private bool _gpuViewportActive;
    private string? _rememberedDisplay, _displayToRestore, _displayToRemember;

    private void ApplyDisplayTopology(DisplaySessionInfo state,CpuBitmapRenderer cpu)
    {
        if(_displaySession?.Generation!=state.Generation)return;
        CloseDisplayWindows(clearFrame: true);
        ReleaseHeldInputs();CloseTextInput();ResetViewportPan();
        if(state.Unavailable)
        {
            ResetSyncedPointerToDefault();
            _displayDeadline?.Stop();cpu.Clear();EndViewport();if(_nativeView is not null)_nativeView.Visibility=Visibility.Collapsed;
            displayUnavailable.Visibility=Visibility.Visible;LocalizedText.Bind<TextBlock>(status,"Text","Ui.DisplayInput.Text188");
        }
        else
        {
            RefreshRemoteCursorDpi();
            displayUnavailable.Visibility=Visibility.Collapsed;if(_gpuViewportActive&&_nativeView is not null)_nativeView.Visibility=Visibility.Visible;
            if(!_displaySession.Ready)StartDisplayDeadline();else _displayDeadline?.Stop();LocalizedText.Bind<TextBlock>(status,"Text","Ui.DisplayInput.Text189");
            if(!_outgoing.TryWrite(new("display-configured-v2",++_sequence,DisplayGeneration:state.Generation)))_session?.Cancel();
            if(!_outgoing.TryWrite(new("keyframe-v2",++_sequence)))_session?.Cancel();
        }
        RefreshDisplayMenu();
    }

    private void StartDisplaySession(SessionClient connection)
    {
        EndDisplaySession();_displaySession=connection.DisplayState is{} state?new(state,connection.DisplayVersion==DisplayProtocol.TopologyVersion):null;
        _displayToRestore = _rememberedDisplay;
        if(_displaySession is not null)StartDisplayDeadline();
    }

    private void StartDisplayDeadline()
    {
        _displayDeadline?.Stop();var current=_session;
        _displayDeadline=new(){Interval=TimeSpan.FromSeconds(15)};
        _displayDeadline.Tick+=(_,_)=>{_displayDeadline?.Stop();if(ReferenceEquals(_session,current)){LocalizedText.Bind<TextBlock>(status,"Text","Ui.DisplayInput.Text404");current?.Cancel();}};_displayDeadline.Start();
    }

    private void RefreshDisplayMenu()
    {
        _sessionToolbar?.SetDisplays(_displaySession?.Snapshot,_displaySession?.CanSelect==true,SelectRemoteDisplay,
            CanOpenDisplayWindows ? ToggleDisplayWindows : null, _displayWindows.Count > 0, ChangeHostResolution);
        bool inputReady=_inputAuthorized&&_viewportInputReady&&(_displaySession is null||_displaySession.Ready);
        _sessionToolbar?.SetRemoteInputReady(inputReady);
        _sessionToolbar?.SetTextInput(inputReady&&_inputVersion==2?OpenTextInput:null);
        _sessionToolbar?.SetSecureAttention(_lockedConsoleInput && inputReady ? SendSecureAttention : null);
    }

    private void ChangeHostResolution(long generation, DesktopSize mode)
    {
        var session = _session;
        var display = _displaySession;
        if (session == null || session.IsCancellationRequested || display?.Ready != true ||
            display.Snapshot is not { Resolution: { } menu } state || state.Generation != generation ||
            !_inputAuthorized || !menu.Modes.Contains(mode)) return;
        var target = state.Displays.Single(d => d.Id == menu.DisplayId);
        var message = Strings.Format("Viewer.ConfirmResolution", target.Id,
            new DesktopSize(target.Bounds.Width, target.Bounds.Height), mode);
        if (!FluentDialog.Confirm(this, message, Strings.Get("Viewer.HostResolution"),
                Strings.Get("Ui.SessionToolbar.Text228"), Strings.Get("Admission.Cancel"), FluentDialogTone.Warning,
                defaultConfirm: false, cancellation: session.Token)) return;
        if (!ReferenceEquals(session, _session) || session.IsCancellationRequested || !_inputAuthorized ||
            !display.Ready || display.Generation != generation) return;
        ReleaseHeldInputs();
        if (!_outgoing.TryWrite(menu.Change(mode, generation, ++_sequence))) session.Cancel();
    }

    private void SelectRemoteDisplay(string id) => SelectRemoteDisplay(id, remember: true);

    private void SelectRemoteDisplay(string id, bool remember)
    {
        if(_displaySession?.CanSelect!=true||_session is null||_session.IsCancellationRequested)return;
        var state = _displaySession.Snapshot;
        if (!state.Allowed.Contains(id, StringComparer.Ordinal)) return;
        if (remember)
        {
            _displayToRestore = null;
            _displayToRemember = DisplayPreferenceIdentity(state, id);
        }
        if(id==state.Selected)
        {
            if (_displaySession.Ready) RememberPresentedDisplay(state);
            RefreshDisplayMenu();
            return;
        }
        CloseDisplayWindows(clearFrame: true);
        ReleaseHeldInputs();CloseTextInput();ResetViewportPan();ResetSyncedPointerToDefault();long generation=_displaySession.Begin(id);
        if(!_outgoing.TryWrite(new("display-select-v2",++_sequence,DisplayId:id,DisplayGeneration:generation))){_session.Cancel();return;}
        StartDisplayDeadline();RefreshDisplayMenu();LocalizedText.Bind<TextBlock>(status,"Text","Ui.DisplayInput.Text349");
    }

    private void DisplayPresented(MediaFrame frame)
    {
        if(_displaySession is not { } display || !display.Presented(frame.DisplayGeneration))return;
        if(!_outgoing.TryWrite(new("display-ready-v2",++_sequence,DisplayGeneration:frame.DisplayGeneration))){_session?.Cancel();return;}
        _displayDeadline?.Stop();RefreshDisplayMenu();
        var state = display.Snapshot;
        if (state.Generation != frame.DisplayGeneration) return;
        RememberPresentedDisplay(state);
        string? target = ResolveRememberedDisplay(state, _displayToRestore);
        _displayToRestore = null;
        if (target is not null && target != state.Selected) SelectRemoteDisplay(target, remember: false);
    }

    private void RememberPresentedDisplay(DisplaySessionInfo state)
    {
        string? preferred = _displayToRemember;
        _displayToRemember = null;
        if (preferred is not null && preferred == DisplayPreferenceIdentity(state, state.Selected) &&
            DeviceDirectoryProtocol.IsHash(_managedSessionFingerprint))
        {
            _rememberedDisplay = preferred;
            ManagedDisplayChanged?.Invoke(_managedSessionFingerprint, preferred);
        }
    }

    private static string? DisplayPreferenceIdentity(DisplaySessionInfo state, string id) =>
        id == "all" ? id : state.Displays.FirstOrDefault(item => item.Id == id)?.Identity?.ToUpperInvariant();

    internal static string? ResolveRememberedDisplay(DisplaySessionInfo state, string? preferred)
    {
        if (preferred is null || state.Unavailable) return null;
        var matches = state.Allowed.Where(id => DisplayPreferenceIdentity(state, id) == preferred).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void EndDisplaySession(){_displayDeadline?.Stop();_displayDeadline=null;_displaySession=null;CloseDisplayWindows(clearFrame: true);_displayToRestore=_displayToRemember=null;displayUnavailable.Visibility=Visibility.Collapsed;_sessionToolbar?.SetDisplays(null,false,null);_sessionToolbar?.SetRemoteInputReady(false);_sessionToolbar?.SetTextInput(null);_sessionToolbar?.SetSecureAttention(null);}
}
