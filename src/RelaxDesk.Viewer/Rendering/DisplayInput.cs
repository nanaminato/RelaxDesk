using RelaxDesk.SharedUI;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    DisplayViewerSession? displaySession;
    DispatcherTimer? displayDeadline;
    bool gpuViewportActive;
    string? rememberedDisplay, displayToRestore, displayToRemember;
    void ApplyDisplayTopology(DisplaySessionInfo state,CpuBitmapRenderer cpu)
    {
        if(displaySession?.Generation!=state.Generation)return;
        CloseDisplayWindows(clearFrame: true);
        ReleaseHeldInputs();CloseTextInput();ResetViewportPan();
        if(state.Unavailable)
        {
            ResetSyncedPointerToDefault();
            displayDeadline?.Stop();cpu.Clear();EndViewport();if(nativeView is not null)nativeView.Visibility=Visibility.Collapsed;
            displayUnavailable.Visibility=Visibility.Visible;LocalizedText.Bind(status,"Text","Ui.DisplayInput.Text188");
        }
        else
        {
            RefreshRemoteCursorDpi();
            displayUnavailable.Visibility=Visibility.Collapsed;if(gpuViewportActive&&nativeView is not null)nativeView.Visibility=Visibility.Visible;
            if(!displaySession.Ready)StartDisplayDeadline();else displayDeadline?.Stop();LocalizedText.Bind(status,"Text","Ui.DisplayInput.Text189");
            if(!outgoing.TryWrite(new("display-configured-v2",++sequence,DisplayGeneration:state.Generation)))session?.Cancel();
            if(!outgoing.TryWrite(new("keyframe-v2",++sequence)))session?.Cancel();
        }
        RefreshDisplayMenu();
    }
    void StartDisplaySession(SessionClient connection)
    {
        EndDisplaySession();displaySession=connection.DisplayState is{} state?new(state,connection.DisplayVersion==DisplayProtocol.TopologyVersion):null;
        displayToRestore = rememberedDisplay;
        if(displaySession is not null)StartDisplayDeadline();
    }
    void StartDisplayDeadline()
    {
        displayDeadline?.Stop();var current=session;
        displayDeadline=new(){Interval=TimeSpan.FromSeconds(15)};
        displayDeadline.Tick+=(_,_)=>{displayDeadline?.Stop();if(ReferenceEquals(session,current)){LocalizedText.Bind(status,"Text","Ui.DisplayInput.Text404");current?.Cancel();}};displayDeadline.Start();
    }
    void RefreshDisplayMenu()
    {
        sessionToolbar?.SetDisplays(displaySession?.Snapshot,displaySession?.CanSelect==true,SelectRemoteDisplay,
            CanOpenDisplayWindows ? ToggleDisplayWindows : null, displayWindows.Count > 0);
        bool inputReady=inputAuthorized&&viewportInputReady&&(displaySession is null||displaySession.Ready);
        sessionToolbar?.SetRemoteInputReady(inputReady);
        sessionToolbar?.SetTextInput(inputReady&&inputVersion==2?OpenTextInput:null);
        sessionToolbar?.SetSecureAttention(lockedConsoleInput && inputReady ? SendSecureAttention : null);
    }
    void SelectRemoteDisplay(string id) => SelectRemoteDisplay(id, remember: true);

    void SelectRemoteDisplay(string id, bool remember)
    {
        if(displaySession?.CanSelect!=true||session is null||session.IsCancellationRequested)return;
        var state = displaySession.Snapshot;
        if (!state.Allowed.Contains(id, StringComparer.Ordinal)) return;
        if (remember)
        {
            displayToRestore = null;
            displayToRemember = DisplayPreferenceIdentity(state, id);
        }
        if(id==state.Selected)
        {
            if (displaySession.Ready) RememberPresentedDisplay(state);
            RefreshDisplayMenu();
            return;
        }
        CloseDisplayWindows(clearFrame: true);
        ReleaseHeldInputs();CloseTextInput();ResetViewportPan();ResetSyncedPointerToDefault();long generation=displaySession.Begin(id);
        if(!outgoing.TryWrite(new("display-select-v2",++sequence,DisplayId:id,DisplayGeneration:generation))){session.Cancel();return;}
        StartDisplayDeadline();RefreshDisplayMenu();LocalizedText.Bind(status,"Text","Ui.DisplayInput.Text349");
    }
    void DisplayPresented(MediaFrame frame)
    {
        if(displaySession is not { } display || !display.Presented(frame.DisplayGeneration))return;
        if(!outgoing.TryWrite(new("display-ready-v2",++sequence,DisplayGeneration:frame.DisplayGeneration))){session?.Cancel();return;}
        displayDeadline?.Stop();RefreshDisplayMenu();
        var state = display.Snapshot;
        if (state.Generation != frame.DisplayGeneration) return;
        RememberPresentedDisplay(state);
        string? target = ResolveRememberedDisplay(state, displayToRestore);
        displayToRestore = null;
        if (target is not null && target != state.Selected) SelectRemoteDisplay(target, remember: false);
    }

    void RememberPresentedDisplay(DisplaySessionInfo state)
    {
        string? preferred = displayToRemember;
        displayToRemember = null;
        if (preferred is not null && preferred == DisplayPreferenceIdentity(state, state.Selected) &&
            DeviceDirectoryProtocol.IsHash(managedSessionFingerprint))
        {
            rememberedDisplay = preferred;
            ManagedDisplayChanged?.Invoke(managedSessionFingerprint, preferred);
        }
    }

    static string? DisplayPreferenceIdentity(DisplaySessionInfo state, string id) =>
        id == "all" ? id : state.Displays.FirstOrDefault(item => item.Id == id)?.Identity?.ToUpperInvariant();

    internal static string? ResolveRememberedDisplay(DisplaySessionInfo state, string? preferred)
    {
        if (preferred is null || state.Unavailable) return null;
        var matches = state.Allowed.Where(id => DisplayPreferenceIdentity(state, id) == preferred).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    void EndDisplaySession(){displayDeadline?.Stop();displayDeadline=null;displaySession=null;CloseDisplayWindows(clearFrame: true);displayToRestore=displayToRemember=null;displayUnavailable.Visibility=Visibility.Collapsed;sessionToolbar?.SetDisplays(null,false,null);sessionToolbar?.SetRemoteInputReady(false);sessionToolbar?.SetTextInput(null);sessionToolbar?.SetSecureAttention(null);}
}
